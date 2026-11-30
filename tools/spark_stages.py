#!/usr/bin/env python3
"""Метрики стадій і задач Spark-застосунку (РПО ЛР4 О4.4–О4.5)."""

from __future__ import annotations

import argparse
import json
import statistics
import urllib.request
from typing import Any

PAGE = 1000
HEADER = (
    f"{'stage':>5}  {'att':>3}  {'tasks':>5}  {'min_ms':>7}  {'med_ms':>7}  {'max_ms':>7}  "
    f"{'max/med':>7}  {'max_rec':>9}  {'med_rec':>9}  name"
)


def get(base: str, path: str) -> Any:
    with urllib.request.urlopen(f"{base}/api/v1{path}", timeout=10) as response:
        return json.load(response)


def successful_tasks(base: str, app: str, stage: dict) -> list[dict]:
    path = f"/applications/{app}/stages/{stage['stageId']}/{stage['attemptId']}/taskList"
    tasks: list[dict] = []
    offset = 0
    while True:
        page = get(base, f"{path}?offset={offset}&length={PAGE}")
        tasks.extend(task for task in page if task.get("status") == "SUCCESS")
        if len(page) < PAGE:
            return tasks
        offset += len(page)


def records_read(task: dict) -> int:
    metrics = task.get("taskMetrics", {})
    shuffle = metrics.get("shuffleReadMetrics", {}).get("recordsRead", 0)
    source = metrics.get("inputMetrics", {}).get("recordsRead", 0)
    return shuffle + source


def ratio(values: list[float]) -> float:
    middle = statistics.median(values)
    return max(values) / middle if middle else float("inf")


def main() -> None:
    parser = argparse.ArgumentParser(description="Збір метрик стадій Spark через UI/History API")
    parser.add_argument("ui", help="http://localhost:4040 або History Server")
    parser.add_argument("--app", help="Application ID")
    parser.add_argument("--stage", type=int, help="Лише вказана стадія")
    parser.add_argument("--tasks", action="store_true", help="Вивести тривалості всіх задач")
    args = parser.parse_args()

    app = args.app
    if app is None:
        apps = get(args.ui, "/applications")
        if not apps:
            raise SystemExit("На цьому Spark UI не знайдено застосунків")
        app = apps[0]["id"]

    stages = [s for s in get(args.ui, f"/applications/{app}/stages") if s["status"] == "COMPLETE"]
    if args.stage is not None:
        stages = [s for s in stages if s["stageId"] == args.stage]
    if not stages:
        raise SystemExit("Завершених стадій не знайдено")

    print(f"application {app}")
    print(HEADER)
    for stage in sorted(stages, key=lambda s: (s["stageId"], s["attemptId"])):
        tasks = successful_tasks(args.ui, app, stage)
        if not tasks:
            continue
        durations = [t["duration"] for t in tasks]
        records = [records_read(t) for t in tasks]
        print(
            f"{stage['stageId']:>5}  {stage['attemptId']:>3}  {len(tasks):>5}  "
            f"{min(durations):>7}  {statistics.median(durations):>7.0f}  {max(durations):>7}  "
            f"{ratio(durations):>7.2f}  {max(records):>9}  {statistics.median(records):>9.0f}  {stage['name'][:40]}"
        )
        if args.tasks:
            print("       durations_ms:", " ".join(map(str, sorted(durations, reverse=True))))


if __name__ == "__main__":
    main()
