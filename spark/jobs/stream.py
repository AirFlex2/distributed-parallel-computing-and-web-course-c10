"""Потокова обробка С10 у Spark Structured Streaming (РПО ЛР5 О5.1–О5.5).

Читає події успішного запису на дисципліну з Kafka (топік `enrollments`),
застосовує event-time watermark (`WATERMARK_SECONDS`, типово 60 с),
дедуплікацію `dropDuplicatesWithinWatermark(["event_id"])` у межах горизонту водяного знака,
ковзне вікно `window("event_time", "60 seconds", "10 seconds")` за `discipline_id`
та ідемнотентно записує фіналізовані вікна в PostgreSQL (`stream_enrollment_windows`).

Службова подія просування watermark (`discipline_id` IN ('tick', '__tick__')) проходить
крізь EventTimeWatermark для просування водяного знака без додавання в лічильник дисциплін.
"""

from __future__ import annotations

import json
import os
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

import psycopg
from pyspark.sql import DataFrame, SparkSession
from pyspark.sql import functions as F
from pyspark.sql.streaming import StreamingQueryListener
from pyspark.sql.types import StringType, StructField, StructType

SCHEMA = StructType(
    [
        StructField("event_id", StringType(), True),
        StructField("request_id", StringType(), True),
        StructField("student_id", StringType(), True),
        StructField("discipline_id", StringType(), True),
        StructField("group_id", StringType(), True),
        StructField("event_time", StringType(), True),
    ]
)

DATABASE_URL = os.environ["DATABASE_URL"]
KAFKA_BOOTSTRAP = os.environ.get("KAFKA_BOOTSTRAP", "broker:9092")
EVENTS_TOPIC = os.environ.get("EVENTS_TOPIC", "enrollments")
CHECKPOINT = os.environ.get("CHECKPOINT_DIR", "/data/checkpoints/stream")
WATERMARK_SECONDS = max(0, int(os.environ.get("WATERMARK_SECONDS", "60")))
STREAM_KEY = os.environ.get("STREAM_KEY", "default").strip() or "default"
STARTING_OFFSETS = os.environ.get("STARTING_OFFSETS", "earliest").strip() or "earliest"
FAULTS_ENABLED = os.environ.get("FAULTS", "on").strip().lower() in ("on", "true", "1")
FAULTS_DIR = Path(os.environ.get("FAULTS_DIR", "/faults"))


def log_json(event: str, **fields: Any) -> None:
    payload = {
        "time": datetime.now(UTC).isoformat(timespec="milliseconds"),
        "instance": f"stream-{STREAM_KEY}",
        "event": event,
        **fields,
    }
    print(json.dumps(payload, ensure_ascii=False, default=str), flush=True)


def maybe_trigger_fault(place: str, batch_id: int) -> None:
    if not FAULTS_ENABLED:
        return
    flag = FAULTS_DIR / place
    claimed = FAULTS_DIR / f".claimed_{place}_{os.getpid()}_{batch_id}"
    try:
        os.rename(flag, claimed)
    except OSError:
        return
    try:
        claimed.unlink()
    except OSError:
        pass
    log_json("fault.hit", place=place, batch_id=batch_id, stream_key=STREAM_KEY)
    os._exit(137)


class ProgressAuditListener(StreamingQueryListener):
    def onQueryStarted(self, event: Any) -> None:
        log_json("stream_query_started", id=str(event.id), name=event.name, stream_key=STREAM_KEY)

    def onQueryProgress(self, event: Any) -> None:
        p = event.progress
        state_ops = []
        for op in p.stateOperators:
            state_ops.append(
                {
                    "operator": op.operatorName,
                    "numRowsTotal": op.numRowsTotal,
                    "numRowsUpdated": op.numRowsUpdated,
                    "numRowsRemoved": op.numRowsRemoved,
                    "numRowsDroppedByWatermark": op.numRowsDroppedByWatermark,
                }
            )
        log_json(
            "stream_batch_progress",
            stream_key=STREAM_KEY,
            batch_id=p.batchId,
            num_input_rows=p.numInputRows,
            event_time_watermark=(p.eventTime or {}).get("watermark"),
            event_time_max=(p.eventTime or {}).get("max"),
            state_operators=state_ops,
        )

    def onQueryTerminated(self, event: Any) -> None:
        log_json("stream_query_terminated", id=str(event.id), exception=event.exception, stream_key=STREAM_KEY)


def write_batch(batch: DataFrame, batch_id: int) -> None:
    rows = batch.collect()
    domain_rows = [
        r
        for r in rows
        if r["discipline_id"] and str(r["discipline_id"]).lower() not in ("tick", "__tick__")
    ]

    if domain_rows:
        with psycopg.connect(DATABASE_URL) as conn:
            with conn.cursor() as cur:
                for r in domain_rows:
                    w = r["window"]
                    cur.execute(
                        """
                        INSERT INTO stream_enrollment_windows (
                            stream_key, discipline_id, window_start, window_end, count, batch_id, written_at
                        ) VALUES (%s, %s, %s, %s, %s, %s, NOW())
                        ON CONFLICT (stream_key, discipline_id, window_start, window_end) DO UPDATE SET
                            count = EXCLUDED.count,
                            batch_id = EXCLUDED.batch_id,
                            written_at = NOW();
                        """,
                        (STREAM_KEY, str(r["discipline_id"]), w["start"], w["end"], int(r["count"]), int(batch_id)),
                    )
            conn.commit()

        # О5.4: Керована відмова після COMMIT у PostgreSQL, але до запису офсета у checkpoint Spark
        maybe_trigger_fault("stream_after_db_commit_before_checkpoint", int(batch_id))

    log_json(
        "stream_write_batch",
        stream_key=STREAM_KEY,
        batch_id=int(batch_id),
        total_rows=len(rows),
        upserted_windows=len(domain_rows),
    )


def build_streaming_df(spark: SparkSession) -> DataFrame:
    raw = (
        spark.readStream.format("kafka")
        .option("kafka.bootstrap.servers", KAFKA_BOOTSTRAP)
        .option("subscribe", EVENTS_TOPIC)
        .option("startingOffsets", STARTING_OFFSETS)
        .option("failOnDataLoss", "false")
        .load()
    )

    events = (
        raw.select(F.from_json(F.col("value").cast("string"), SCHEMA).alias("e"))
        .select("e.*")
        .filter(
            F.col("event_id").isNotNull()
            & (F.length(F.trim(F.col("event_id"))) > 0)
            & F.col("discipline_id").isNotNull()
            & (F.length(F.trim(F.col("discipline_id"))) > 0)
            & F.col("event_time").isNotNull()
        )
        .withColumn("event_time", F.to_timestamp(F.col("event_time")))
        .filter(F.col("event_time").isNotNull())
    )

    watermarked = (
        events.withWatermark("event_time", f"{WATERMARK_SECONDS} seconds")
        .dropDuplicatesWithinWatermark(["event_id"])
    )

    return (
        watermarked.groupBy(F.window("event_time", "60 seconds", "10 seconds"), F.col("discipline_id"))
        .agg(F.count(F.lit(1)).cast("bigint").alias("count"))
    )


def main() -> None:
    spark = (
        SparkSession.builder.appName(f"c10-stream-{STREAM_KEY}")
        .config("spark.sql.session.timeZone", "UTC")
        .config("spark.sql.shuffle.partitions", os.environ.get("STREAM_SHUFFLE_PARTITIONS", "4"))
        .config("spark.sql.streaming.noDataMicroBatches.enabled", "true")
        .getOrCreate()
    )
    spark.streams.addListener(ProgressAuditListener())

    windows_df = build_streaming_df(spark)
    if os.environ.get("LOG_STREAM_PLAN", "1") == "1":
        print("=== Streaming Physical Plan ===", flush=True)
        windows_df.explain(mode="formatted")

    log_json(
        "stream_starting",
        kafka_bootstrap=KAFKA_BOOTSTRAP,
        topic=EVENTS_TOPIC,
        checkpoint=CHECKPOINT,
        watermark_seconds=WATERMARK_SECONDS,
        stream_key=STREAM_KEY,
    )

    query = (
        windows_df.writeStream.outputMode("append")
        .option("checkpointLocation", CHECKPOINT)
        .trigger(processingTime=os.environ.get("STREAM_TRIGGER_INTERVAL", "2 seconds"))
        .foreachBatch(write_batch)
        .start()
    )
    query.awaitTermination()


if __name__ == "__main__":
    main()
