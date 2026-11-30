"""Пакетний розподілений звіт Apache Spark для теми С10 (РПО ЛР4 О4.2, О4.4, О4.5).

Режими роботи:
  - baseline: пряме з'єднання історії записів із довідником дисциплін та агрегація за ключами С10;
  - salting:  детерміноване соління (salt buckets) для згладжування перекосу гарячого ключа DISC-001 (40%)
              із двоетапною агрегацією (часткова за сіллю -> фінальна за дисципліною) без подвійного обліку місткості.
"""

from __future__ import annotations

import argparse
import contextlib
import io
import json
import os
import statistics
import subprocess
import sys
import time
import urllib.request
from pathlib import Path
from typing import Any

from pyspark.sql import DataFrame, SparkSession
from pyspark.sql import functions as F


def capture_formatted_plan(df: DataFrame, label: str) -> str:
    buf = io.StringIO()
    with contextlib.redirect_stdout(buf):
        df.explain(mode="formatted")
    return f"=== {label} ===\n{buf.getvalue().strip()}\n"


def fetch_spark_ui_metrics(ui_base: str = "http://127.0.0.1:4040") -> dict[str, Any]:
    """Зчитує фактичні метрики стадій, задач та виконавців із Spark UI REST API."""
    def _get(path: str) -> Any:
        with urllib.request.urlopen(f"{ui_base}/api/v1{path}", timeout=5) as resp:
            return json.load(resp)

    try:
        apps = _get("/applications")
        if not apps:
            return {"error": "No Spark applications found on 4040"}
        app = apps[0]
        app_id = app["id"]
        stages_raw = _get(f"/applications/{app_id}/stages")
        executors_raw = _get(f"/applications/{app_id}/allexecutors")
    except Exception as exc:
        return {"error": f"Spark UI unavailable: {exc}"}

    stage_summaries = []
    for st in sorted(stages_raw, key=lambda s: (s.get("stageId", 0), s.get("attemptId", 0))):
        tasks: list[dict[str, Any]] = []
        offset = 0
        page_size = 1000
        while True:
            try:
                page = _get(
                    f"/applications/{app_id}/stages/{st['stageId']}/{st['attemptId']}/taskList?offset={offset}&length={page_size}"
                )
            except Exception:
                break
            if not page:
                break
            tasks.extend(page)
            if len(page) < page_size:
                break
            offset += len(page)

        success_tasks = [t for t in tasks if t.get("status") == "SUCCESS"]
        failed_tasks = [t for t in tasks if t.get("status") != "SUCCESS"]
        durations = sorted(t.get("duration", 0) for t in success_tasks)
        min_ms = durations[0] if durations else 0
        max_ms = durations[-1] if durations else 0
        med_ms = float(statistics.median(durations)) if durations else 0.0
        spread_ms = max_ms - min_ms
        max_med_ratio = round(max_ms / med_ms, 3) if med_ms > 0 else 0.0

        records_list = []
        for t in success_tasks:
            tm = t.get("taskMetrics") or {}
            sr = (tm.get("shuffleReadMetrics") or {}).get("recordsRead", 0)
            inp = (tm.get("inputMetrics") or {}).get("recordsRead", 0)
            records_list.append(sr + inp)

        stage_summaries.append(
            {
                "stage_id": st.get("stageId"),
                "attempt_id": st.get("attemptId"),
                "status": st.get("status"),
                "name": st.get("name"),
                "num_tasks": st.get("numTasks", len(tasks)),
                "success_tasks": len(success_tasks),
                "failed_tasks": len(failed_tasks),
                "min_duration_ms": min_ms,
                "median_duration_ms": round(med_ms, 2),
                "max_duration_ms": max_ms,
                "spread_ms": spread_ms,
                "max_median_ratio": max_med_ratio,
                "max_records_read": max(records_list) if records_list else 0,
                "median_records_read": round(float(statistics.median(records_list)), 1) if records_list else 0.0,
                "input_bytes": st.get("inputBytes", 0),
                "input_records": st.get("inputRecords", 0),
                "shuffle_read_bytes": st.get("shuffleReadBytes", 0),
                "shuffle_read_records": st.get("shuffleReadRecords", 0),
                "shuffle_write_bytes": st.get("shuffleWriteBytes", 0),
                "shuffle_write_records": st.get("shuffleWriteRecords", 0),
            }
        )

    executors_summary = [
        {
            "id": ex.get("id"),
            "host_port": ex.get("hostPort"),
            "is_active": ex.get("isActive"),
            "total_cores": ex.get("totalCores"),
            "completed_tasks": ex.get("completedTasks"),
            "failed_tasks": ex.get("failedTasks"),
            "total_duration_ms": ex.get("totalDuration"),
            "total_shuffle_read": ex.get("totalShuffleRead"),
            "total_shuffle_write": ex.get("totalShuffleWrite"),
            "remove_reason": ex.get("removeReason"),
        }
        for ex in executors_raw
    ]

    return {
        "app_id": app_id,
        "app_name": app.get("name"),
        "stages": stage_summaries,
        "executors": executors_summary,
    }


def build_baseline_discipline_report(facts: DataFrame, dim: DataFrame) -> DataFrame:
    joined = dim.join(facts.select("discipline_id", "enrollment_id"), on="discipline_id", how="left")
    grouped = (
        joined.groupBy("discipline_id", "code", "title", "faculty_id", "faculty_name", "capacity")
        .agg(F.count("enrollment_id").cast("long").alias("enrolled_count"))
    )
    return _finalize_discipline_metrics(grouped)


def build_salted_discipline_report(facts: DataFrame, dim: DataFrame, salt_buckets: int) -> DataFrame:
    facts_salted = (
        facts.select("discipline_id", "enrollment_id")
        .withColumn("salt", F.pmod(F.xxhash64(F.col("enrollment_id")), F.lit(salt_buckets)).cast("int"))
        .withColumn("salted_key", F.concat_ws("#", F.col("discipline_id"), F.col("salt")))
        .select("salted_key", "enrollment_id")
    )

    dim_salted = (
        dim.withColumn("salt", F.explode(F.sequence(F.lit(0), F.lit(salt_buckets - 1))))
        .withColumn("salted_key", F.concat_ws("#", F.col("discipline_id"), F.col("salt")))
    )

    joined = dim_salted.join(facts_salted, on="salted_key", how="left")

    # Етап 1: часткова агрегація всередині кожної солі (знімає перекіс на ключі DISC-001)
    partial = (
        joined.groupBy("discipline_id", "code", "title", "faculty_id", "faculty_name", "capacity", "salt")
        .agg(F.count("enrollment_id").cast("long").alias("part_enrolled"))
    )

    # Етап 2: злиття за вихідним ключем; capacity береться рівно 1 раз на дисципліну (без подвоєння)
    grouped = (
        partial.groupBy("discipline_id", "code", "title", "faculty_id", "faculty_name")
        .agg(
            F.sum("part_enrolled").cast("long").alias("enrolled_count"),
            F.first("capacity").cast("long").alias("capacity"),
        )
    )
    return _finalize_discipline_metrics(grouped)


def _finalize_discipline_metrics(grouped: DataFrame) -> DataFrame:
    return (
        grouped.withColumn("available_seats", (F.col("capacity") - F.col("enrolled_count")).cast("long"))
        .withColumn(
            "occupancy_ratio",
            F.when(F.col("capacity") > 0, F.col("enrolled_count").cast("double") / F.col("capacity").cast("double"))
            .otherwise(F.lit(0.0)),
        )
        .withColumn(
            "occupancy_percent",
            F.round(F.col("occupancy_ratio") * F.lit(100.0), 4),
        )
        .orderBy("discipline_id")
    )


def build_faculty_report(disc_df: DataFrame) -> DataFrame:
    return (
        disc_df.groupBy("faculty_id", "faculty_name")
        .agg(
            F.sum("enrolled_count").cast("long").alias("enrolled_count"),
            F.sum("capacity").cast("long").alias("capacity"),
            F.count("discipline_id").cast("long").alias("discipline_count"),
        )
        .withColumn("available_seats", (F.col("capacity") - F.col("enrolled_count")).cast("long"))
        .withColumn(
            "occupancy_ratio",
            F.when(F.col("capacity") > 0, F.col("enrolled_count").cast("double") / F.col("capacity").cast("double"))
            .otherwise(F.lit(0.0)),
        )
        .withColumn("occupancy_percent", F.round(F.col("occupancy_ratio") * F.lit(100.0), 4))
        .orderBy("faculty_id")
    )


def main() -> None:
    parser = argparse.ArgumentParser(description="С10 Spark Batch Occupancy Report (baseline / salting)")
    parser.add_argument("--facts", required=True)
    parser.add_argument("--dim", required=True)
    parser.add_argument("--out", required=True)
    parser.add_argument("--mode", choices=("baseline", "salting"), default="baseline")
    parser.add_argument("--partitions", type=int, default=16)
    parser.add_argument("--salt-buckets", type=int, default=8)
    args = parser.parse_args()

    out_dir = Path(args.out)
    out_dir.mkdir(parents=True, exist_ok=True)

    # Фіксовані умови порівняння О4.4: відключаємо AQE і broadcast join, щоб вимірювати чистий вплив shuffle/salting
    spark = (
        SparkSession.builder.appName(f"c10-occupancy-report-{args.mode}")
        .config("spark.sql.adaptive.enabled", "false")
        .config("spark.sql.adaptive.skewJoin.enabled", "false")
        .config("spark.sql.autoBroadcastJoinThreshold", "-1")
        .config("spark.sql.shuffle.partitions", str(args.partitions))
        .getOrCreate()
    )

    started = time.perf_counter()
    try:
        facts = spark.read.parquet(args.facts)
        dim = spark.read.parquet(args.dim)

        if args.mode == "salting":
            disc_df = build_salted_discipline_report(facts, dim, max(2, args.salt_buckets))
        else:
            disc_df = build_baseline_discipline_report(facts, dim)

        plan_disc = capture_formatted_plan(disc_df, f"Discipline Report ({args.mode})")

        # Кешуємо невеликий результат агрегації по дисциплінах (~24 рядки) лише щоб не виконувати JOIN вдруге для факультетів
        disc_cached = disc_df.cache()
        fac_df = build_faculty_report(disc_cached)
        plan_fac = capture_formatted_plan(fac_df, f"Faculty Report ({args.mode})")

        full_plan = plan_disc + "\n" + plan_fac
        (out_dir / "_plan.txt").write_text(full_plan, encoding="utf-8")

        disc_cached.write.mode("overwrite").parquet(str(out_dir / "by_discipline"))
        fac_df.write.mode("overwrite").parquet(str(out_dir / "by_faculty"))

        # Зчитуємо вже записані малі підсумкові Parquet-файли (~24 і ~5 рядків) без повторного прогону JOIN
        by_discipline = [row.asDict() for row in spark.read.parquet(str(out_dir / "by_discipline")).orderBy("discipline_id").collect()]
        by_faculty = [row.asDict() for row in spark.read.parquet(str(out_dir / "by_faculty")).orderBy("faculty_id").collect()]
        elapsed_ms = round((time.perf_counter() - started) * 1000.0, 2)

        unified_rows = []
        for r in by_discipline:
            unified_rows.append(
                {
                    "level": "discipline",
                    "entity_id": r["discipline_id"],
                    "code": r["code"],
                    "title": r["title"],
                    "faculty_id": r["faculty_id"],
                    "faculty_name": r["faculty_name"],
                    "enrolled_count": int(r["enrolled_count"]),
                    "capacity": int(r["capacity"]),
                    "available_seats": int(r["available_seats"]),
                    "occupancy_ratio": float(r["occupancy_ratio"]),
                    "occupancy_percent": float(r["occupancy_percent"]),
                }
            )
        for f in by_faculty:
            unified_rows.append(
                {
                    "level": "faculty",
                    "entity_id": f["faculty_id"],
                    "code": None,
                    "title": f["faculty_name"],
                    "faculty_id": f["faculty_id"],
                    "faculty_name": f["faculty_name"],
                    "enrolled_count": int(f["enrolled_count"]),
                    "capacity": int(f["capacity"]),
                    "available_seats": int(f["available_seats"]),
                    "occupancy_ratio": float(f["occupancy_ratio"]),
                    "occupancy_percent": float(f["occupancy_percent"]),
                }
            )

        ui_url = os.environ.get("SPARK_UI_URL", "http://127.0.0.1:4040")
        ui_metrics = fetch_spark_ui_metrics(ui_url)

        spark_stages_output = ""
        stages_script = Path("/tools/spark_stages.py")
        if not stages_script.is_file():
            candidate = Path(__file__).resolve().parents[2] / "tools" / "spark_stages.py"
            if candidate.is_file():
                stages_script = candidate
        if stages_script.is_file():
            try:
                proc = subprocess.run(
                    [sys.executable, str(stages_script), ui_url, "--app", spark.sparkContext.applicationId],
                    capture_output=True,
                    text=True,
                    timeout=20,
                    check=False,
                )
                spark_stages_output = proc.stdout.strip()
                if spark_stages_output:
                    (out_dir / "_spark_stages.txt").write_text(spark_stages_output + "\n", encoding="utf-8")
            except Exception:
                spark_stages_output = ""

        summary = {
            "mode": args.mode,
            "partitions": args.partitions,
            "salt_buckets": args.salt_buckets if args.mode == "salting" else 1,
            "duration_ms": elapsed_ms,
            "spark_app_id": spark.sparkContext.applicationId,
            "by_discipline": by_discipline,
            "by_faculty": by_faculty,
            "rows": unified_rows,
            "plan": full_plan,
            "stage_metrics": ui_metrics,
            "spark_stages_output": spark_stages_output,
        }
        (out_dir / "summary.json").write_text(
            json.dumps(summary, indent=2, ensure_ascii=False), encoding="utf-8"
        )
        print(f"Spark report written to {out_dir} in {elapsed_ms} ms (app_id={spark.sparkContext.applicationId})")
    finally:
        spark.stop()


if __name__ == "__main__":
    main()
