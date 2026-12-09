"""Надсилання JSONL-файлу подій у Kafka топік із фіксованим ключем повідомлення (РПО ЛР5 О5.1–О5.5).

Використовує або локальний пакет confluent_kafka (якщо встановлено), або штатний
kafka-console-producer.sh всередині контейнера брокера Docker Compose без потреби
встановлювати зовнішні бібліотеки на хості Windows.
"""

from __future__ import annotations

import argparse
import json
import subprocess
import sys
import time
from pathlib import Path


def send_via_docker_broker(
    lines: list[tuple[str, str]],
    topic: str,
    container: str,
    bootstrap: str,
    pace_ms: float,
) -> int:
    if pace_ms <= 0:
        stdin_payload = "\n".join(f"{k}\t{v}" for k, v in lines) + "\n"
        cmd = [
            "docker",
            "exec",
            "-i",
            container,
            "/opt/kafka/bin/kafka-console-producer.sh",
            "--bootstrap-server",
            bootstrap,
            "--topic",
            topic,
            "--property",
            "parse.key=true",
            "--property",
            "key.separator=\t",
        ]
        res = subprocess.run(cmd, input=stdin_payload, text=True, encoding="utf-8", check=False)
        print(f"Sent {len(lines)} lines to topic '{topic}' via {container} (exit={res.returncode})")
        return res.returncode

    cmd = [
        "docker",
        "exec",
        "-i",
        container,
        "/opt/kafka/bin/kafka-console-producer.sh",
        "--bootstrap-server",
        bootstrap,
        "--topic",
        topic,
        "--property",
        "parse.key=true",
        "--property",
        "key.separator=\t",
    ]
    proc = subprocess.Popen(cmd, stdin=subprocess.PIPE, text=True, encoding="utf-8")
    assert proc.stdin is not None
    sent = 0
    for k, v in lines:
        proc.stdin.write(f"{k}\t{v}\n")
        proc.stdin.flush()
        sent += 1
        time.sleep(pace_ms / 1000.0)
    proc.stdin.close()
    rc = proc.wait(timeout=30)
    print(f"Sent {sent} paced lines ({pace_ms} ms) to topic '{topic}' via {container} (exit={rc})")
    return rc


def main() -> int:
    parser = argparse.ArgumentParser(description="Replay JSONL events into Kafka topic in exact order")
    parser.add_argument("file", type=Path)
    parser.add_argument("topic", default="enrollments", nargs="?")
    parser.add_argument("--key", default="discipline_id", help="JSON field for Kafka message key")
    parser.add_argument("--fixed-key", default=None, help="Force a single partition key (e.g. single-key for strict total order)")
    parser.add_argument("--container", default="dpc-c10-broker")
    parser.add_argument("--bootstrap", default="broker:9092")
    parser.add_argument("--pace-ms", type=float, default=0.0)
    args = parser.parse_args()

    pairs: list[tuple[str, str]] = []
    for num, raw in enumerate(args.file.read_text(encoding="utf-8").splitlines(), 1):
        raw = raw.strip()
        if not raw:
            continue
        obj = json.loads(raw)
        key_val = args.fixed_key if args.fixed_key is not None else obj.get(args.key)
        if not key_val:
            raise ValueError(f"Line {num}: missing key field '{args.key}'")
        pairs.append((str(key_val), raw))

    if not pairs:
        print("No events in input file", file=sys.stderr)
        return 1

    return send_via_docker_broker(pairs, args.topic, args.container, args.bootstrap, args.pace_ms)


if __name__ == "__main__":
    raise SystemExit(main())
