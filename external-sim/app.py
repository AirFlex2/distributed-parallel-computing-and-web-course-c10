"""Симулятор зовнішньої системи деканату (Web ЛР4, О4.3 — С10).

Адаптовано з викладацького каркасу a-kovt/web-interactions-course (tools/external-sim/app.py)
для предметної області С10: зовнішня фіксація запису у відомості деканату за POST /registrations.
"""

import asyncio
import hashlib
import json
import os
import random
import time
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from fastapi import FastAPI, Request
from fastapi.responses import JSONResponse

NAME = os.environ.get("SIM_NAME", "decanate")
ROUTE = os.environ.get("SIM_ROUTE", "/registrations")
DELAY = os.environ.get("SIM_DELAY_MS", "1000-5000")
REJECT = float(os.environ.get("SIM_REJECT_SHARE", "0.10"))
ERROR = float(os.environ.get("SIM_ERROR_SHARE", "0.05"))
REASONS = [reason for reason in os.environ.get("SIM_REJECT_REASONS", "Академічна заборгованість").split("|") if reason]
SEED = os.environ.get("SIM_SEED", "42")
STATE_FILE = os.environ.get("SIM_STATE_FILE", "/data/state.jsonl")

app = FastAPI(title=f"{NAME} simulator", docs_url=None, redoc_url=None)

results: dict[str, dict[str, Any]] = {}
effects: dict[str, list[str]] = {}
attempts: dict[str, int] = {}
locks: dict[str, asyncio.Lock] = {}
down_until = 0.0
in_progress = 0


def log(event: str, **fields: Any) -> None:
    line = {
        "time": datetime.now(timezone.utc).isoformat(timespec="milliseconds"),
        "sim": NAME,
        "event": event,
        **fields,
    }
    print(json.dumps(line, ensure_ascii=False), flush=True)


def _remember(key: str, result: dict[str, Any]) -> None:
    results[key] = result
    if result["status"] == "accepted":
        effects.setdefault(key, []).append(result["effect_id"])


def _load() -> None:
    if not STATE_FILE or not Path(STATE_FILE).exists():
        return
    with Path(STATE_FILE).open(encoding="utf-8") as lines:
        for line in lines:
            text = line.strip()
            if not text:
                continue
            row = json.loads(text)
            _remember(row["key"], row["result"])


def _save(key: str, result: dict[str, Any]) -> None:
    if not STATE_FILE:
        return
    Path(STATE_FILE).parent.mkdir(parents=True, exist_ok=True)
    with Path(STATE_FILE).open("a", encoding="utf-8") as lines:
        lines.write(json.dumps({"key": key, "result": result}, ensure_ascii=False) + "\n")


_load()


def _draw(key: str, attempt: int) -> float:
    if not SEED:
        return random.random()
    digest = hashlib.sha256(f"{SEED}/{key}/{attempt}".encode()).digest()
    return int.from_bytes(digest[:8], "big") / 2**64


def _delay_s(key: str, attempt: int) -> float:
    if "-" not in DELAY:
        return max(0.0, int(DELAY) / 1000.0)
    low, high = (int(bound) for bound in DELAY.split("-", 1))
    return max(0.0, (low + (high - low) * _draw(f"{key}/delay", attempt)) / 1000.0)


def _final_result(key: str, attempt: int, draw: float) -> dict[str, Any]:
    if draw < ERROR + REJECT:
        reason = REASONS[int(_draw(f"{key}/reason", attempt) * len(REASONS))] if REASONS else "Академічна заборгованість"
        return {"status": "rejected", "reason": reason, "key": key, "provider": NAME}

    effect_id = f"{NAME[:3]}-{uuid.uuid4().hex[:10]}"
    return {
        "status": "accepted",
        "effect_id": effect_id,
        "roster_record_id": effect_id,
        "key": key,
        "provider": NAME,
        "done_at": datetime.now(timezone.utc).isoformat(),
    }


def _unavailable(key: str, retry_after_s: int) -> JSONResponse:
    return JSONResponse(
        {"status": "unavailable", "key": key},
        status_code=503,
        headers={"Retry-After": str(retry_after_s)},
    )


@app.post(ROUTE, response_model=None)
async def operate(request: Request) -> dict[str, Any] | JSONResponse:
    key = request.headers.get("idempotency-key")
    if not key:
        return JSONResponse({"error": "Idempotency-Key header is required"}, status_code=400)

    try:
        body = await request.json()
    except ValueError:
        body = None

    global in_progress
    in_progress += 1
    try:
        async with locks.setdefault(key, asyncio.Lock()):
            if time.time() < down_until:
                return _unavailable(key, retry_after_s=2)

            if key in results:
                log("repeat", key=key, status=results[key]["status"])
                return results[key]

            attempts[key] = attempts.get(key, 0) + 1
            attempt = attempts[key]
            await asyncio.sleep(_delay_s(key, attempt))

            draw = _draw(key, attempt)
            if draw < ERROR:
                log("temporary_error", key=key, attempt=attempt)
                return _unavailable(key, retry_after_s=1)

            result = _final_result(key, attempt, draw)
            _save(key, result)
            _remember(key, result)
            log("final", key=key, attempt=attempt, status=result["status"], request=body)
            return result
    finally:
        in_progress -= 1


@app.get("/effects")
async def list_effects(request: Request) -> dict[str, Any]:
    chosen = request.query_params.getlist("key") or list(effects)
    by_key = {
        key: {
            "effects": len(effects.get(key, [])),
            "ids": effects.get(key, []),
            "result": results.get(key, {}).get("status"),
            "reason": results.get(key, {}).get("reason"),
        }
        for key in chosen
    }
    return {
        "effects": by_key,
        "total_effects": sum(len(ids) for ids in effects.values()),
        "keys_with_duplicates": [key for key, ids in effects.items() if len(ids) > 1],
    }


@app.post("/admin/unavailable")
async def unavailable(seconds: float = 10) -> dict[str, float]:
    global down_until
    down_until = time.time() + seconds
    log("down", seconds=seconds)
    return {"unavailable_for_s": seconds}


@app.post("/admin/reset", response_model=None)
async def reset() -> dict[str, bool] | JSONResponse:
    global down_until
    if in_progress:
        return JSONResponse({"error": "operations are active; retry reset after they finish"}, status_code=409)

    if STATE_FILE and Path(STATE_FILE).exists():
        Path(STATE_FILE).write_text("", encoding="utf-8")
    for memory in (results, effects, attempts, locks):
        memory.clear()
    down_until = 0.0

    log("reset")
    return {"reset": True}


@app.get("/health")
async def health() -> dict[str, Any]:
    return {
        "status": "ok",
        "sim": NAME,
        "route": ROUTE,
        "keys": len(results),
        "total_effects": sum(len(ids) for ids in effects.values()),
    }
