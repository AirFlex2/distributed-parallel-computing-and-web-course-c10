"""Відтворюваний генератор предметних подій С10 для Kafka-топіку `enrollments` (РПО ЛР5 О5.1–О5.5).

Формує події успішного запису на дисципліну у форматі JSONL:
  {event_id, request_id, student_id, discipline_id, group_id, event_time}

Підтримує сценарії:
  - control:    контрольний малий набір із відомими точними результатами (6 ковзних вікон + границі)
  - normal:     базовий потік без дублів і запізнень
  - duplicates: повторні доставки з тими самими event_id і незмінним event_time
  - late:       керовані запізнення подій (частина приходить на 45 с пізніше в межах порівняння watermark 30s vs 60s)

Завершується службовою подією tick/__, яка реально просуває event-time watermark за межі
останнього вікна без збільшення предметних лічильників.
"""

from __future__ import annotations

import argparse
import hashlib
import json
import random
from datetime import UTC, datetime, timedelta
from pathlib import Path
from typing import Any

DISCIPLINES = [
    ("DISC-DPC", "DISC-DPC-01"),
    ("DISC-WEB", "DISC-WEB-01"),
    ("DISC-AI", "DISC-AI-02"),
    ("DISC-SEC", "DISC-SEC-03"),
]


def iso_utc(dt: datetime) -> str:
    return dt.astimezone(UTC).isoformat(timespec="milliseconds").replace("+00:00", "Z")


def seeded_rng(seed: int, purpose: str) -> random.Random:
    digest = hashlib.blake2b(f"c10-{seed}-{purpose}".encode(), digest_size=8).digest()
    return random.Random(int.from_bytes(digest, "big"))


def build_control_events(start: datetime) -> tuple[list[dict[str, Any]], dict[str, int]]:
    base = [
        # DISC-DPC о +00:05.000Z (потрапляє рівно в 6 вікон: [T-50..T+10) .. [T+00..T+60))
        {
            "event_id": "ctrl-evt-001",
            "request_id": "00000000-0000-4000-8000-000000000101",
            "student_id": "student-1",
            "discipline_id": "DISC-DPC",
            "group_id": "DISC-DPC-01",
            "event_time": iso_utc(start + timedelta(seconds=5)),
        },
        # DISC-DPC рівно на правій/лівій межі +00:10.000Z -> НЕ належить до вікон до :10, належить до [:10..:70) і т.д.
        {
            "event_id": "ctrl-evt-002",
            "request_id": "00000000-0000-4000-8000-000000000102",
            "student_id": "student-2",
            "discipline_id": "DISC-DPC",
            "group_id": "DISC-DPC-01",
            "event_time": iso_utc(start + timedelta(seconds=10)),
        },
        # DISC-WEB за 1 мс до межі +00:09.999Z -> належить [-50..+10)
        {
            "event_id": "ctrl-evt-003",
            "request_id": "00000000-0000-4000-8000-000000000103",
            "student_id": "student-3",
            "discipline_id": "DISC-WEB",
            "group_id": "DISC-WEB-01",
            "event_time": iso_utc(start + timedelta(seconds=9, milliseconds=999)),
        },
        # DISC-DPC о +00:25.000Z
        {
            "event_id": "ctrl-evt-004",
            "request_id": "00000000-0000-4000-8000-000000000104",
            "student_id": "student-lr5-1",
            "discipline_id": "DISC-DPC",
            "group_id": "DISC-DPC-01",
            "event_time": iso_utc(start + timedelta(seconds=25)),
        },
        # DISC-AI о +00:42.500Z
        {
            "event_id": "ctrl-evt-005",
            "request_id": "00000000-0000-4000-8000-000000000105",
            "student_id": "student-lr5-2",
            "discipline_id": "DISC-AI",
            "group_id": "DISC-AI-02",
            "event_time": iso_utc(start + timedelta(seconds=42, milliseconds=500)),
        },
    ]
    tick = {
        "event_id": "ctrl-tick-final",
        "request_id": "00000000-0000-4000-8000-000000000999",
        "student_id": "system-tick",
        "discipline_id": "__tick__",
        "group_id": "__tick__",
        "event_time": iso_utc(start + timedelta(seconds=300)),
    }
    return [*base, tick], {"total": len(base) + 1, "unique_domain": len(base), "duplicates": 0, "late": 0}


def build_scenario_events(
    scenario: str,
    seed: int,
    count: int,
    start: datetime,
    prefix: str,
) -> tuple[list[dict[str, Any]], dict[str, int]]:
    if scenario == "control":
        return build_control_events(start)

    rng = seeded_rng(seed, "events")
    base_events: list[dict[str, Any]] = []

    if scenario == "late":
        # Детермінований набір для порівняння watermark 30s vs 60s (О5.3):
        # 1) Надсилаємо перші події з часом T+0s..T+50s
        # 2) Просуваємо event_time маркером T+95s (для WM=30s водяний знак стає T+65s, для WM=60s — T+35s)
        # 3) Надсилаємо 4 пізні події із часом T+40s, T+45s, T+15s, T+50s:
        #    при WM=30s (watermark=T+65s) події з T+15..T+50 (вікна end <= T+110, але event_time < T+65s!) відкидаються,
        #    а при WM=60s (watermark=T+35s) події T+40s, T+45s, T+50s (> watermark=T+35s) успішно враховуються!
        timeline_specs = [
            (0, "DISC-DPC", "DISC-DPC-01"),
            (10, "DISC-DPC", "DISC-DPC-01"),
            (20, "DISC-WEB", "DISC-WEB-01"),
            (30, "DISC-DPC", "DISC-DPC-01"),
            (50, "DISC-AI", "DISC-AI-02"),
            (95, "DISC-DPC", "DISC-DPC-01"),  # штовхає event_time вперед до +95s (WM=30 -> 65s, WM=60 -> 35s)
        ]
        late_specs = [
            (15, "DISC-SEC", "DISC-SEC-03"),  # < 35s і < 65s -> відкинеться і при 30s, і при 60s
            (40, "DISC-DPC", "DISC-DPC-01"),  # > 35s (прийнято при 60s), але < 65s (відкинуто при 30s)
            (45, "DISC-WEB", "DISC-WEB-01"),  # > 35s (прийнято при 60s), але < 65s (відкинуто при 30s)
            (52, "DISC-AI", "DISC-AI-02"),    # > 35s (прийнято при 60s), але < 65s (відкинуто при 30s)
        ]
        all_specs = timeline_specs + late_specs
        out: list[dict[str, Any]] = []
        for idx, (offset_s, disc, grp) in enumerate(all_specs, 1):
            ev_id = f"{prefix}-late-{idx:04d}"
            req_id = f"10000000-0000-4000-8000-{idx:012d}"
            out.append(
                {
                    "event_id": ev_id,
                    "request_id": req_id,
                    "student_id": f"student-lr5-{(idx % 5) + 1}",
                    "discipline_id": disc,
                    "group_id": grp,
                    "event_time": iso_utc(start + timedelta(seconds=offset_s)),
                }
            )
        tick = {
            "event_id": f"{prefix}-tick-final",
            "request_id": "10000000-0000-4000-8000-999999999999",
            "student_id": "system-tick",
            "discipline_id": "__tick__",
            "group_id": "__tick__",
            "event_time": iso_utc(start + timedelta(seconds=400)),
        }
        out.append(tick)
        return out, {"total": len(out), "unique_domain": len(all_specs), "duplicates": 0, "late": len(late_specs)}

    for idx in range(1, count + 1):
        disc, grp = DISCIPLINES[rng.randrange(len(DISCIPLINES))]
        offset_ms = rng.randint(0, 110_000)
        ev_time = start + timedelta(milliseconds=offset_ms)
        ev_id = f"{prefix}-{seed}-{idx:05d}"
        req_id = str(hashlib.md5(ev_id.encode()).hexdigest())
        req_uuid = f"{req_id[:8]}-{req_id[8:12]}-4{req_id[13:16]}-8{req_id[17:20]}-{req_id[20:32]}"
        base_events.append(
            {
                "event_id": ev_id,
                "request_id": req_uuid,
                "student_id": f"student-lr5-{(idx % 5) + 1}",
                "discipline_id": disc,
                "group_id": grp,
                "event_time": iso_utc(ev_time),
            }
        )

    base_events.sort(key=lambda e: e["event_time"])
    out_events = list(base_events)
    dup_count = 0

    if scenario == "duplicates":
        dup_rng = seeded_rng(seed, "duplicates")
        for ev in base_events:
            if dup_rng.random() < 0.35 or dup_count == 0:
                out_events.append(dict(ev))  # точний дубль event_id і незмінний event_time
                dup_count += 1

    tick = {
        "event_id": f"{prefix}-tick-{seed}",
        "request_id": "20000000-0000-4000-8000-999999999999",
        "student_id": "system-tick",
        "discipline_id": "__tick__",
        "group_id": "__tick__",
        "event_time": iso_utc(start + timedelta(seconds=360)),
    }
    out_events.append(tick)
    return out_events, {
        "total": len(out_events),
        "unique_domain": len(base_events),
        "duplicates": dup_count,
        "late": 0,
    }


def main() -> int:
    parser = argparse.ArgumentParser(description="С10 Event Generator for Kafka `enrollments`")
    parser.add_argument("--scenario", choices=("control", "normal", "duplicates", "late"), default="control")
    parser.add_argument("--seed", type=int, default=7)
    parser.add_argument("--count", type=int, default=20)
    parser.add_argument("--prefix", default="c10")
    parser.add_argument("--start", default="2026-10-12T08:00:00+00:00")
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()

    start_dt = datetime.fromisoformat(args.start)
    events, stats = build_scenario_events(args.scenario, args.seed, args.count, start_dt, args.prefix)
    args.out.parent.mkdir(parents=True, exist_ok=True)
    with args.out.open("w", encoding="utf-8", newline="\n") as fh:
        for ev in events:
            fh.write(json.dumps(ev, ensure_ascii=False) + "\n")

    print(
        f"{args.out}: scenario={args.scenario} total_lines={stats['total']} "
        f"unique_domain={stats['unique_domain']} duplicates={stats['duplicates']} late={stats['late']}"
    )
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
