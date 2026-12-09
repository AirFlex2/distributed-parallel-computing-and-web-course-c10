"""Координатор РПО ЛР6 (О6.1–О6.3): сервіси coordinator-a та coordinator-b.

Роль С10: «розподільник місць після закриття запису» — призначення студента у групу другого вибору.
Механізм:
  1. Отримання оренди etcd (`LEASE_TTL_S <= 5`, періодичний keepalive кожні `KEEPALIVE_INTERVAL_S`).
  2. Атомарна транзакція etcd `/v3/kv/txn` (`CREATE create_revision == 0 -> PUT lease`).
  3. Покоління = `create_revision` ключа ролі в etcd (монотонне, без випадкових чисел чи локальних лічильників).
  4. Реєстрація покоління на ресурсі (`POST /v1/internal/coordinator/register`).
  5. Призначення в єдиній транзакції ресурсу (`POST /v1/internal/coordinator/assign`) з перевіркою покоління.
  6. Керована точка зупинки перед записом (`/faults/pause_before_assign_<instance>`) для детермінованого
     досліду `docker compose pause coordinator-a` -> передача ролі B -> `unpause coordinator-a` -> 409 stale_generation.
"""

from __future__ import annotations

import json
import os
import signal
import sys
import threading
import time
import urllib.error
import urllib.request
from datetime import UTC, datetime
from pathlib import Path
from typing import Any

from etcd import Etcd, b64, unb64

INSTANCE = os.environ.get("INSTANCE", "coordinator-a")
ETCD_URL = os.environ.get("ETCD_URL", "http://etcd:2379").rstrip("/")
API_URL = os.environ.get("API_URL", "http://nginx:8000").rstrip("/")
API_TOKEN = os.environ.get("API_TOKEN", "secret-c10-token-2026")
COORD_SECRET = os.environ.get("COORDINATOR_INTERNAL_SECRET", "c10-internal-coordinator-secret")
SANDBOX_MODE = os.environ.get("COORDINATOR_SANDBOX_MODE", "false").strip().lower() in ("true", "1", "on")
ROLE_NAME = "assigner-sandbox" if SANDBOX_MODE else os.environ.get("COORDINATOR_ROLE_NAME", "assigner")
ROLE_KEY = "/roles/assigner-sandbox" if SANDBOX_MODE else os.environ.get("COORDINATOR_ROLE_KEY", "/roles/assigner")
PENDING_PATH = "/v1/internal/coordinator/sandbox/pending" if SANDBOX_MODE else "/v1/internal/coordinator/pending"
ASSIGN_PATH = "/v1/internal/coordinator/sandbox/assign" if SANDBOX_MODE else "/v1/internal/coordinator/assign"
LEASE_TTL_S = min(5, max(2, int(os.environ.get("LEASE_TTL_S", "5"))))
KEEPALIVE_INTERVAL_S = float(os.environ.get("KEEPALIVE_INTERVAL_S", "1.5"))
POLL_INTERVAL_S = float(os.environ.get("COORDINATOR_POLL_INTERVAL_S", "0.5"))
FAULTS_ENABLED = os.environ.get("FAULTS", "on").strip().lower() in ("on", "true", "1")
FAULTS_DIR = Path(os.environ.get("FAULTS_DIR", "/faults"))

stop = threading.Event()


def log(event: str, **fields: Any) -> None:
    line = {
        "time": datetime.now(UTC).isoformat(timespec="milliseconds"),
        "instance": INSTANCE,
        "event": event,
        **fields,
    }
    sys.stdout.write(json.dumps(line, ensure_ascii=False, default=str) + "\n")
    sys.stdout.flush()


def api_call(method: str, path: str, body: dict[str, Any] | None = None) -> tuple[int, dict[str, Any]]:
    data = json.dumps(body).encode("utf-8") if body is not None else None
    headers = {
        "Authorization": f"Bearer {API_TOKEN}",
        "X-Coordinator-Internal-Secret": COORD_SECRET,
    }
    if data is not None:
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(f"{API_URL}{path}", data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=5.0) as resp:
            raw = resp.read().decode("utf-8")
            return resp.status, json.loads(raw) if raw else {}
    except urllib.error.HTTPError as err:
        raw = err.read().decode("utf-8", errors="replace")
        try:
            parsed = json.loads(raw) if raw else {}
        except ValueError:
            parsed = {"detail": raw}
        return err.code, parsed


def claim_fault_file(name: str) -> bool:
    if not FAULTS_ENABLED:
        return False
    flag = FAULTS_DIR / name
    claimed = FAULTS_DIR / f".claimed_{name}_{os.getpid()}"
    try:
        os.rename(flag, claimed)
    except OSError:
        return False
    try:
        claimed.unlink()
    except OSError:
        pass
    return True


def try_acquire_role(etcd: Etcd) -> tuple[str, int] | None:
    lease_id = etcd.grant(LEASE_TTL_S)
    reply = etcd.txn(
        compare=[{"key": b64(ROLE_KEY), "target": "CREATE", "create_revision": 0, "result": "EQUAL"}],
        success=[
            {"request_put": {"key": b64(ROLE_KEY), "value": b64(INSTANCE), "lease": lease_id}},
            {"request_range": {"key": b64(ROLE_KEY)}},
        ],
        failure=[{"request_range": {"key": b64(ROLE_KEY)}}],
    )
    if not reply.get("succeeded"):
        try:
            etcd.revoke(lease_id)
        except OSError:
            pass
        return None

    responses = reply.get("responses", [])
    if len(responses) >= 2:
        kvs = responses[1].get("response_range", {}).get("kvs", [])
        if kvs and unb64(kvs[0].get("value", "")) == INSTANCE:
            return lease_id, int(kvs[0]["create_revision"])

    current = etcd.get(ROLE_KEY)
    if current and current["value"] == INSTANCE and str(current["lease"]) == str(lease_id):
        return lease_id, int(current["create_revision"])

    try:
        etcd.revoke(lease_id)
    except OSError:
        pass
    return None


def wait_until_role_released(etcd: Etcd) -> None:
    try:
        for evt in etcd.watch(ROLE_KEY, timeout_s=min(10.0, float(LEASE_TTL_S) + 2.0)):
            if stop.is_set():
                return
            if evt["type"] == "DELETE":
                log("coordinator.watch_role_deleted", role_key=ROLE_KEY)
                return
    except OSError:
        pass

    current = None
    try:
        current = etcd.get(ROLE_KEY)
    except OSError:
        pass
    if current is None:
        return
    stop.wait(timeout=0.25)


def run_as_leader(etcd: Etcd, lease_id: str, generation: int) -> None:
    log("coordinator.role_acquired", role=ROLE_NAME, lease_id=lease_id, generation=generation, ttl_s=LEASE_TTL_S)

    status, reg_resp = api_call(
        "POST",
        "/v1/internal/coordinator/register",
        {"role": ROLE_NAME, "owner": INSTANCE, "generation": generation},
    )
    if status != 200:
        log("coordinator.register_failed", status=status, generation=generation, response=reg_resp)
        try:
            etcd.revoke(lease_id)
        except OSError:
            pass
        return

    log("coordinator.generation_registered", generation=generation, response=reg_resp)

    lease_lost = threading.Event()
    prepared_hold_done = False

    def keepalive_worker() -> None:
        while not stop.is_set() and not lease_lost.is_set():
            try:
                remaining_ttl = etcd.keepalive(lease_id)
                if remaining_ttl <= 0:
                    log("coordinator.lease_expired", lease_id=lease_id, generation=generation)
                    lease_lost.set()
                    return
                log("coordinator.lease_renewed", lease_id=lease_id, generation=generation, ttl=remaining_ttl)
            except OSError as exc:
                log("coordinator.lease_keepalive_error", lease_id=lease_id, generation=generation, error=str(exc))
                lease_lost.set()
                return
            stop.wait(timeout=KEEPALIVE_INTERVAL_S)

    ka_thread = threading.Thread(target=keepalive_worker, daemon=True)
    ka_thread.start()

    try:
        while not stop.is_set() and not lease_lost.is_set():
            attempt_gen = generation
            try:
                p_status, p_body = api_call("GET", PENDING_PATH)
            except OSError as exc:
                log("coordinator.pending_poll_error", error=str(exc))
                stop.wait(timeout=POLL_INTERVAL_S)
                continue

            if p_status == 200:
                items = p_body.get("items") or []
                for item in items:
                    if stop.is_set() or lease_lost.is_set():
                        break

                    # Документована керована точка паузи (О6.3) між читанням покоління та записом на ресурс:
                    # дає час виконати `docker compose pause coordinator-a` і дочекатися переходу ролі на B.
                    if not prepared_hold_done and (
                        claim_fault_file(f"pause_before_assign_{INSTANCE}")
                        or claim_fault_file("pause_before_assign")
                    ):
                        prepared_hold_done = True
                        log(
                            "coordinator.prepared_assign_paused",
                            generation=attempt_gen,
                            intent_id=item["intent_id"],
                            student_id=item["student_id"],
                            target_group_id=item["target_group_id"],
                        )
                        time.sleep(float(os.environ.get("COORDINATOR_PAUSE_WINDOW_S", "8.0")))

                    a_status, a_body = api_call(
                        "POST",
                        ASSIGN_PATH,
                        {
                            "role": ROLE_NAME,
                            "owner": INSTANCE,
                            "generation": attempt_gen,
                            "intent_id": item["intent_id"],
                            "request_id": item["request_id"],
                            "student_id": item["student_id"],
                            "target_group_id": item["target_group_id"],
                        },
                    )
                    log(
                        "coordinator.assign_result",
                        status=a_status,
                        generation=attempt_gen,
                        intent_id=item["intent_id"],
                        response=a_body,
                    )
                    if a_status == 409 and a_body.get("error_code") in (
                        "stale_generation",
                        "wrong_owner",
                        "unregistered_generation",
                    ):
                        lease_lost.set()
                        break

            stop.wait(timeout=POLL_INTERVAL_S)
    finally:
        lease_lost.set()
        ka_thread.join(timeout=2.0)
        try:
            etcd.revoke(lease_id)
            log("coordinator.lease_revoked", lease_id=lease_id, generation=generation)
        except OSError:
            pass


def main() -> None:
    signal.signal(signal.SIGTERM, lambda *_: stop.set())
    signal.signal(signal.SIGINT, lambda *_: stop.set())
    etcd = Etcd(ETCD_URL, timeout_s=2.0)

    while not stop.is_set():
        try:
            etcd.get("/health-probe")
            break
        except OSError:
            time.sleep(1.0)

    log("coordinator.started", etcd_url=ETCD_URL, api_url=API_URL, role_key=ROLE_KEY, lease_ttl_s=LEASE_TTL_S)

    while not stop.is_set():
        try:
            acquired = try_acquire_role(etcd)
            if acquired is not None:
                lease_id, generation = acquired
                run_as_leader(etcd, lease_id, generation)
            else:
                wait_until_role_released(etcd)
        except OSError as exc:
            log("coordinator.etcd_error", error=str(exc))
            stop.wait(timeout=1.0)
        except Exception as exc:
            log("coordinator.loop_error", error=str(exc))
            stop.wait(timeout=1.0)

    log("coordinator.stopped")


if __name__ == "__main__":
    main()
