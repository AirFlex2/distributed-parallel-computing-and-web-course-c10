"""Незалежний еталонний розрахунок звіту С10 (РПО ЛР4 О4.3) без використання Apache Spark.

Використовує виключно pyarrow.parquet та стандартну бібліотеку Python.
Не перевикористовує код Spark-задачі spark/jobs/report.py.
"""

from __future__ import annotations

from collections import Counter
from pathlib import Path
from typing import Any

import pyarrow.parquet as pq


def compute_reference_report(dataset_dir: Path) -> dict[str, Any]:
    dim_path = dataset_dir / "disciplines"
    facts_path = dataset_dir / "enrollments_history"
    if not dim_path.exists() or not facts_path.exists():
        raise FileNotFoundError(f"Набір даних Parquet не знайдено у '{dataset_dir}'")

    dim_table = pq.read_table(dim_path)
    dim_rows = dim_table.to_pylist()

    enrolled_by_discipline: Counter[str] = Counter()
    for part_file in sorted(facts_path.glob("*.parquet")):
        col_table = pq.read_table(part_file, columns=["discipline_id"])
        for disc_id in col_table.column("discipline_id").to_pylist():
            if disc_id is not None:
                enrolled_by_discipline[str(disc_id)] += 1

    by_discipline: list[dict[str, Any]] = []
    faculty_acc: dict[str, dict[str, Any]] = {}

    for d in sorted(dim_rows, key=lambda x: str(x["discipline_id"])):
        disc_id = str(d["discipline_id"])
        cap = int(d["capacity"])
        enrolled = int(enrolled_by_discipline.get(disc_id, 0))
        available = cap - enrolled
        ratio = (enrolled / cap) if cap > 0 else 0.0
        pct = round(ratio * 100.0, 4)

        by_discipline.append(
            {
                "discipline_id": disc_id,
                "code": str(d["code"]),
                "title": str(d["title"]),
                "faculty_id": str(d["faculty_id"]),
                "faculty_name": str(d["faculty_name"]),
                "enrolled_count": enrolled,
                "capacity": cap,
                "available_seats": available,
                "occupancy_ratio": ratio,
                "occupancy_percent": pct,
            }
        )

        fac_id = str(d["faculty_id"])
        if fac_id not in faculty_acc:
            faculty_acc[fac_id] = {
                "faculty_id": fac_id,
                "faculty_name": str(d["faculty_name"]),
                "enrolled_count": 0,
                "capacity": 0,
                "discipline_count": 0,
            }
        faculty_acc[fac_id]["enrolled_count"] += enrolled
        faculty_acc[fac_id]["capacity"] += cap
        faculty_acc[fac_id]["discipline_count"] += 1

    by_faculty: list[dict[str, Any]] = []
    for fac_id in sorted(faculty_acc.keys()):
        acc = faculty_acc[fac_id]
        enrolled = int(acc["enrolled_count"])
        cap = int(acc["capacity"])
        ratio = (enrolled / cap) if cap > 0 else 0.0
        by_faculty.append(
            {
                "faculty_id": fac_id,
                "faculty_name": acc["faculty_name"],
                "enrolled_count": enrolled,
                "capacity": cap,
                "discipline_count": int(acc["discipline_count"]),
                "available_seats": cap - enrolled,
                "occupancy_ratio": ratio,
                "occupancy_percent": round(ratio * 100.0, 4),
            }
        )

    unified_rows: list[dict[str, Any]] = []
    for r in by_discipline:
        unified_rows.append(
            {
                "level": "discipline",
                "entity_id": r["discipline_id"],
                "code": r["code"],
                "title": r["title"],
                "faculty_id": r["faculty_id"],
                "faculty_name": r["faculty_name"],
                "enrolled_count": r["enrolled_count"],
                "capacity": r["capacity"],
                "available_seats": r["available_seats"],
                "occupancy_ratio": r["occupancy_ratio"],
                "occupancy_percent": r["occupancy_percent"],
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
                "enrolled_count": f["enrolled_count"],
                "capacity": f["capacity"],
                "available_seats": f["available_seats"],
                "occupancy_ratio": f["occupancy_ratio"],
                "occupancy_percent": f["occupancy_percent"],
            }
        )

    return {
        "dataset": dataset_dir.name,
        "by_discipline": by_discipline,
        "by_faculty": by_faculty,
        "rows": unified_rows,
    }
