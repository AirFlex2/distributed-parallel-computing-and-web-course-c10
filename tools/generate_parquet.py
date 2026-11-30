#!/usr/bin/env python3
"""Відтворюваний генератор Parquet-даних для РПО ЛР4 (О4.1), тема С10.

Генерує дві таблиці Parquet:
  1. disciplines/disciplines.parquet   (1 рядок на дисципліну: faculty_id, faculty_name, capacity)
  2. enrollments_history/part-*.parquet (enrollment_id, student_id, discipline_id, group_id, created UTC Z)

Підтримує параметри --rows, --seed, --hot-share, --out, --parts та --preset (control | main).
Повторна генерація з тими самими параметрами дає ідентичні логічні дані.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import random
import uuid
from datetime import datetime, timedelta, timezone
from pathlib import Path

import pyarrow as pa
import pyarrow.parquet as pq

DISCIPLINE_CATALOG = [
    ("DISC-001", "CS-401", "Розподілені та паралельні обчислення", "FAC-FICT", "ФІОТ", 4),
    ("DISC-002", "CS-402", "Обмін даними у Web-застосунках", "FAC-FICT", "ФІОТ", 3),
    ("DISC-003", "CS-403", "Високонавантажені бази даних", "FAC-FICT", "ФІОТ", 3),
    ("DISC-004", "CS-404", "Хмарні технології та контейнеризація", "FAC-FICT", "ФІОТ", 2),
    ("DISC-005", "CS-405", "Інженерія програмних систем", "FAC-FICT", "ФІОТ", 2),
    ("DISC-006", "AM-301", "Чисельні методи оптимізації", "FAC-FAM", "ФПМ", 3),
    ("DISC-007", "AM-302", "Ймовірнісні моделі та стохастика", "FAC-FAM", "ФПМ", 2),
    ("DISC-008", "AM-303", "Криптографічні алгоритми", "FAC-FAM", "ФПМ", 2),
    ("DISC-009", "AM-304", "Теорія прийняття рішень", "FAC-FAM", "ФПМ", 1),
    ("DISC-010", "IP-310", "Системний аналіз ризиків", "FAC-IPSA", "ІПСА", 3),
    ("DISC-011", "IP-311", "Методи штучного інтелекту", "FAC-IPSA", "ІПСА", 3),
    ("DISC-012", "IP-312", "Глибинне навчання", "FAC-IPSA", "ІПСА", 2),
    ("DISC-013", "IP-313", "Прогнозування часових рядів", "FAC-IPSA", "ІПСА", 2),
    ("DISC-014", "EL-201", "Цифрова обробка сигналів", "FAC-FEL", "ФЕЛ", 2),
    ("DISC-015", "EL-202", "Вбудовані мікроконтролерні системи", "FAC-FEL", "ФЕЛ", 2),
    ("DISC-016", "EL-203", "Апаратні прискорювачі ПЛІС", "FAC-FEL", "ФЕЛ", 1),
    ("DISC-017", "EL-204", "Мережева телеметрія IoT", "FAC-FEL", "ФЕЛ", 2),
    ("DISC-018", "EC-101", "Аналітика корпоративних фінансів", "FAC-FMM", "ФММ", 2),
    ("DISC-019", "EC-102", "Економетричне моделювання", "FAC-FMM", "ФММ", 2),
    ("DISC-020", "EC-103", "Управління інноваційними проєктами", "FAC-FMM", "ФММ", 1),
    ("DISC-021", "CS-406", "Безпека веб-сервісів та API", "FAC-FICT", "ФІОТ", 2),
    ("DISC-022", "AM-305", "Теорія графів у мережах", "FAC-FAM", "ФПМ", 2),
    ("DISC-023", "IP-314", "Великі дані та аналітика потоків", "FAC-IPSA", "ІПСА", 2),
    # Граничний випадок С10 (О4.3): дисципліна без жодного запису
    ("DISC-024", "EC-199", "Семінар цифрової трансформації", "FAC-FMM", "ФММ", 1),
]

CONTROL_CATALOG = [
    ("DISC-001", "CS-401", "Розподілені та паралельні обчислення", "FAC-FICT", "ФІОТ", 2, 20),
    ("DISC-002", "CS-402", "Обмін даними у Web-застосунках", "FAC-FICT", "ФІОТ", 1, 10),
    ("DISC-003", "AM-301", "Чисельні методи оптимізації", "FAC-FAM", "ФПМ", 1, 15),
    ("DISC-004", "AM-302", "Криптографічні алгоритми", "FAC-FAM", "ФПМ", 2, 30),
    ("DISC-005", "AM-399", "Факультатив без записів", "FAC-FAM", "ФПМ", 1, 25),
]


def deterministic_uuid(seed: int, index: int) -> str:
    digest = hashlib.blake2b(f"{seed}:enroll:{index}".encode(), digest_size=16).digest()
    return str(uuid.UUID(bytes=digest))


def build_control_dataset(out: Path, seed: int, hot_share: float) -> dict:
    total_rows = 20
    hot_rows = round(total_rows * hot_share)  # 8 при hot_share=0.40
    # Решта 12 рядків розподіляються між DISC-002 (5), DISC-003 (4), DISC-004 (3); DISC-005 = 0 записів
    assignments = (
        ["DISC-001"] * hot_rows
        + ["DISC-002"] * 5
        + ["DISC-003"] * 4
        + ["DISC-004"] * 3
    )
    if len(assignments) < total_rows:
        assignments.extend(["DISC-002"] * (total_rows - len(assignments)))
    assignments = assignments[:total_rows]

    rng = random.Random(seed)
    rng.shuffle(assignments)

    dim_table = pa.table(
        {
            "discipline_id": pa.array([row[0] for row in CONTROL_CATALOG], type=pa.string()),
            "code": pa.array([row[1] for row in CONTROL_CATALOG], type=pa.string()),
            "title": pa.array([row[2] for row in CONTROL_CATALOG], type=pa.string()),
            "faculty_id": pa.array([row[3] for row in CONTROL_CATALOG], type=pa.string()),
            "faculty_name": pa.array([row[4] for row in CONTROL_CATALOG], type=pa.string()),
            "group_count": pa.array([row[5] for row in CONTROL_CATALOG], type=pa.int32()),
            "capacity": pa.array([row[6] for row in CONTROL_CATALOG], type=pa.int64()),
        }
    )

    dim_dir = out / "disciplines"
    facts_dir = out / "enrollments_history"
    dim_dir.mkdir(parents=True, exist_ok=True)
    facts_dir.mkdir(parents=True, exist_ok=True)
    for old in facts_dir.glob("part-*.parquet"):
        old.unlink()

    pq.write_table(dim_table, dim_dir / "disciplines.parquet")

    base_ts = datetime(2026, 9, 1, 7, 0, 0, tzinfo=timezone.utc)
    enrollment_ids = []
    student_ids = []
    discipline_ids = []
    group_ids = []
    created_vals = []

    for idx, disc_id in enumerate(assignments):
        enrollment_ids.append(deterministic_uuid(seed, idx))
        student_ids.append(f"stud-ctrl-{1000 + idx:05d}")
        discipline_ids.append(disc_id)
        group_ids.append(f"{disc_id}-G1")
        created_vals.append((base_ts + timedelta(seconds=idx * 17)).strftime("%Y-%m-%dT%H:%M:%SZ"))

    facts_table = pa.table(
        {
            "enrollment_id": pa.array(enrollment_ids, type=pa.string()),
            "student_id": pa.array(student_ids, type=pa.string()),
            "discipline_id": pa.array(discipline_ids, type=pa.string()),
            "group_id": pa.array(group_ids, type=pa.string()),
            "created": pa.array(created_vals, type=pa.string()),
        }
    )
    pq.write_table(facts_table, facts_dir / "part-00000.parquet")

    return _collect_stats(out, seed, total_rows, assignments.count("DISC-001"), hot_share, "control")


def build_main_dataset(out: Path, rows: int, seed: int, hot_share: float, parts: int) -> dict:
    dim_dir = out / "disciplines"
    facts_dir = out / "enrollments_history"
    dim_dir.mkdir(parents=True, exist_ok=True)
    facts_dir.mkdir(parents=True, exist_ok=True)
    for old in facts_dir.glob("part-*.parquet"):
        old.unlink()

    hot_id = "DISC-001"
    zero_id = "DISC-024"
    other_discs = [d[0] for d in DISCIPLINE_CATALOG if d[0] not in (hot_id, zero_id)]
    # Нерівномірні ваги для інших 22 дисциплін та різна кількість груп і місткості
    other_weights = [((i % 5) + 1) for i in range(len(other_discs))]
    weight_sum = sum(other_weights)

    hot_target = round(rows * hot_share)
    remaining = rows - hot_target
    counts = {hot_id: hot_target, zero_id: 0}
    assigned_non_hot = 0
    for i, disc_id in enumerate(other_discs):
        if i == len(other_discs) - 1:
            cnt = remaining - assigned_non_hot
        else:
            cnt = (remaining * other_weights[i]) // weight_sum
            assigned_non_hot += cnt
        counts[disc_id] = cnt

    # Гарантуємо узгоджену місткість >= кількості записів для кожної дисципліни (і не однакову на факультеті)
    capacities = []
    for disc_id, code, title, fac_id, fac_name, grp_cnt in DISCIPLINE_CATALOG:
        c = counts[disc_id]
        slack = max(15, int(c * 0.20) + grp_cnt * 7) if c > 0 else 45
        capacities.append(c + slack)

    dim_table = pa.table(
        {
            "discipline_id": pa.array([row[0] for row in DISCIPLINE_CATALOG], type=pa.string()),
            "code": pa.array([row[1] for row in DISCIPLINE_CATALOG], type=pa.string()),
            "title": pa.array([row[2] for row in DISCIPLINE_CATALOG], type=pa.string()),
            "faculty_id": pa.array([row[3] for row in DISCIPLINE_CATALOG], type=pa.string()),
            "faculty_name": pa.array([row[4] for row in DISCIPLINE_CATALOG], type=pa.string()),
            "group_count": pa.array([row[5] for row in DISCIPLINE_CATALOG], type=pa.int32()),
            "capacity": pa.array(capacities, type=pa.int64()),
        }
    )
    pq.write_table(dim_table, dim_dir / "disciplines.parquet")

    # Розподіляємо рівні частки по всіх part-файлах без накопичення масивів на весь датасет у пам'яті одразу
    group_counts_map = {row[0]: row[5] for row in DISCIPLINE_CATALOG}
    student_pool = max(25000, rows // 3)
    base_ts = datetime(2026, 9, 1, 7, 0, 0, tzinfo=timezone.utc)
    part_count = max(1, parts)
    base_per_part = rows // part_count
    extra = rows % part_count

    # Складаємо детерміновану розгортку квот по партіях
    remaining_counts = dict(counts)
    global_idx = 0
    hot_written = 0

    for part_idx in range(part_count):
        part_rows = base_per_part + (1 if part_idx < extra else 0)
        if part_rows == 0:
            continue

        parts_left = part_count - part_idx
        part_discs: list[str] = []
        if parts_left == 1:
            for d_id, cnt in remaining_counts.items():
                part_discs.extend([d_id] * cnt)
                remaining_counts[d_id] = 0
        else:
            allocated = 0
            for d_id in [hot_id, *other_discs]:
                take = remaining_counts[d_id] // parts_left
                if take > 0:
                    part_discs.extend([d_id] * take)
                    remaining_counts[d_id] -= take
                    allocated += take
            while allocated < part_rows:
                for d_id in [hot_id, *other_discs]:
                    if remaining_counts[d_id] > 0 and allocated < part_rows:
                        part_discs.append(d_id)
                        remaining_counts[d_id] -= 1
                        allocated += 1

        part_rng = random.Random(f"{seed}:part:{part_idx}")
        part_rng.shuffle(part_discs)

        enrollment_ids = []
        student_ids = []
        discipline_ids = []
        group_ids = []
        created_vals = []

        for d_id in part_discs:
            if d_id == hot_id:
                hot_written += 1
            enrollment_ids.append(deterministic_uuid(seed, global_idx))
            student_num = 1 + ((global_idx * 7919 + part_rng.randint(0, 997)) % student_pool)
            student_ids.append(f"stud-hist-{student_num:07d}")
            discipline_ids.append(d_id)
            grp_num = 1 + (global_idx % group_counts_map[d_id])
            group_ids.append(f"{d_id}-G{grp_num}")
            created_vals.append((base_ts + timedelta(seconds=(global_idx % 864000))).strftime("%Y-%m-%dT%H:%M:%SZ"))
            global_idx += 1

        table = pa.table(
            {
                "enrollment_id": pa.array(enrollment_ids, type=pa.string()),
                "student_id": pa.array(student_ids, type=pa.string()),
                "discipline_id": pa.array(discipline_ids, type=pa.string()),
                "group_id": pa.array(group_ids, type=pa.string()),
                "created": pa.array(created_vals, type=pa.string()),
            }
        )
        pq.write_table(table, facts_dir / f"part-{part_idx:05d}.parquet", compression="snappy")

    return _collect_stats(out, seed, rows, hot_written, hot_share, "main")


def _collect_stats(
    out: Path, seed: int, rows: int, hot_rows: int, target_hot_share: float, preset: str
) -> dict:
    dim_bytes = sum(p.stat().st_size for p in (out / "disciplines").rglob("*.parquet"))
    facts_bytes = sum(p.stat().st_size for p in (out / "enrollments_history").rglob("*.parquet"))
    measured_hot_share = round(hot_rows / rows, 6) if rows > 0 else 0.0
    manifest = {
        "preset": preset,
        "seed": seed,
        "rows": rows,
        "hot_key": "DISC-001",
        "hot_rows": hot_rows,
        "target_hot_share": target_hot_share,
        "measured_hot_share": measured_hot_share,
        "zero_enrollment_discipline": "DISC-005" if preset == "control" else "DISC-024",
        "disciplines_bytes": dim_bytes,
        "enrollments_history_bytes": facts_bytes,
        "total_bytes": dim_bytes + facts_bytes,
        "pyarrow_version": pa.__version__,
    }
    (out / "manifest.json").write_text(json.dumps(manifest, indent=2, ensure_ascii=False), encoding="utf-8")
    return manifest


def main() -> None:
    parser = argparse.ArgumentParser(description="Генератор Parquet-даних для С10 (РПО ЛР4 О4.1)")
    parser.add_argument("--preset", choices=("control", "main"), default="main")
    parser.add_argument("--rows", type=int, default=150000)
    parser.add_argument("--seed", type=int, default=42)
    parser.add_argument("--hot-share", type=float, default=0.40)
    parser.add_argument("--parts", type=int, default=8)
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()

    if args.rows <= 0 or not (0.0 <= args.hot_share <= 0.95):
        parser.error("Некоректні параметри --rows або --hot-share")

    if args.preset == "control":
        manifest = build_control_dataset(args.out, args.seed, args.hot_share)
    else:
        manifest = build_main_dataset(args.out, args.rows, args.seed, args.hot_share, args.parts)

    print(json.dumps(manifest, ensure_ascii=False))


if __name__ == "__main__":
    main()
