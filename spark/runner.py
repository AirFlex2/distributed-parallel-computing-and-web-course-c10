"""Внутрішній HTTP-запускач Spark-задач та незалежного еталона (РПО ЛР4 О4.2–О4.5)."""

from __future__ import annotations

import json
import os
import re
import subprocess
import threading
import time
import urllib.parse
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

from reference_calc import compute_reference_report

MASTER = os.environ.get("SPARK_MASTER", "spark://spark-master:7077")
JOBS_DIR = Path(os.environ.get("JOBS_DIR", "/jobs"))
DATA_DIR = Path(os.environ.get("DATA_DIR", "/data"))
EXTRA_CONF = os.environ.get(
    "SPARK_SUBMIT_CONF",
    "spark.ui.port=4040,spark.executor.memory=1g,spark.executor.cores=2",
)
LOG_LINES = 200
_NAME = re.compile(r"^[A-Za-z0-9_.-]+\.py$")
_DATASET_NAME = re.compile(r"^[A-Za-z0-9_.-]+$")


class BadRequest(Exception):
    pass


def parse_request(raw: bytes) -> tuple[str, list[str], list[str]]:
    try:
        body = json.loads(raw or b"{}")
    except ValueError as exc:
        raise BadRequest(f"body is not JSON: {exc}") from None

    if not isinstance(body, dict):
        raise BadRequest("body must be a JSON object")

    script = body.get("script")
    if not isinstance(script, str) or not script:
        raise BadRequest("script must be a non-empty string")

    args = body.get("args", [])
    py_files = body.get("py_files", [])
    for name, value in (("args", args), ("py_files", py_files)):
        if not isinstance(value, list) or not all(isinstance(item, str) for item in value):
            raise BadRequest(f"{name} must be a list of strings")

    return script, args, py_files


class JobStore:
    def __init__(self, submit: list[str] | None = None) -> None:
        self._jobs: dict[str, dict[str, Any]] = {}
        self._lock = threading.Lock()
        self._submit = submit or ["spark-submit"]

    def start(self, script: str, args: list[str], py_files: list[str]) -> dict[str, Any]:
        for name in [script, *py_files]:
            if not _NAME.match(name) or not (JOBS_DIR / name).is_file():
                raise BadRequest(f"no such job file in {JOBS_DIR}: {name}")

        run = f"{time.strftime('%Y%m%d-%H%M%S')}-{uuid.uuid4().hex[:6]}"
        conf = [part for item in EXTRA_CONF.split(",") if item for part in ("--conf", item)]
        shipped = ["--py-files", ",".join(str(JOBS_DIR / name) for name in py_files)] if py_files else []
        expanded_args = [arg.replace("{run}", run) for arg in args]
        command = [
            *self._submit,
            "--master",
            MASTER,
            *conf,
            *shipped,
            str(JOBS_DIR / script),
            *expanded_args,
        ]

        job: dict[str, Any] = {
            "run": run,
            "script": script,
            "args": expanded_args,
            "state": "running",
            "started": time.time(),
            "log": [],
            "out_dir": str(DATA_DIR / "reports" / run),
        }
        with self._lock:
            if any(other["script"] == script and other["state"] == "running" for other in self._jobs.values()):
                raise RuntimeError(f"{script} is already running")
            self._jobs[run] = job

        threading.Thread(target=self._follow, args=(job, command), daemon=True).start()
        return job

    def _follow(self, job: dict[str, Any], command: list[str]) -> None:
        try:
            with subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True) as process:
                assert process.stdout is not None
                for line in process.stdout:
                    job["log"] = [*job["log"][-(LOG_LINES - 1) :], line.rstrip()]
            job["exit_code"] = process.returncode
            job["state"] = "done" if process.returncode == 0 else "failed"
        except OSError as exc:
            job["log"].append(f"cannot start: {exc}")
            job["exit_code"] = None
            job["state"] = "failed"

        job["seconds"] = round(time.time() - job["started"], 2)

    def all(self) -> list[dict[str, Any]]:
        with self._lock:
            return sorted(self._jobs.values(), key=lambda job: -job["started"])

    def get(self, run: str) -> dict[str, Any] | None:
        with self._lock:
            return self._jobs.get(run)


def public_job(job: dict[str, Any], include_summary: bool = True) -> dict[str, Any]:
    out = {k: v for k, v in job.items() if k != "log"}
    out["log"] = job["log"][-30:]
    if include_summary and job.get("state") == "done":
        summary_file = Path(job["out_dir"]) / "summary.json"
        if summary_file.is_file():
            try:
                out["summary"] = json.loads(summary_file.read_text(encoding="utf-8"))
            except Exception as exc:
                out["summary_error"] = str(exc)
    return out


store = JobStore()


class Handler(BaseHTTPRequestHandler):
    def _send(self, code: int, body: Any) -> None:
        data = json.dumps(body, ensure_ascii=False, default=str).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self) -> None:
        parsed = urllib.parse.urlparse(self.path)
        if parsed.path == "/health":
            self._send(200, {"status": "ok"})
        elif parsed.path == "/jobs":
            self._send(200, {"jobs": [public_job(job, include_summary=False) for job in store.all()]})
        elif parsed.path.startswith("/jobs/"):
            run_id = parsed.path.removeprefix("/jobs/")
            job = store.get(run_id)
            self._send(200, public_job(job, include_summary=True)) if job else self._send(404, {"error": "no such run"})
        elif parsed.path == "/reference":
            qs = urllib.parse.parse_qs(parsed.query)
            dataset = (qs.get("dataset") or ["main"])[0]
            if not _DATASET_NAME.match(dataset):
                self._send(400, {"error": "invalid dataset name"})
                return
            dataset_dir = DATA_DIR / "datasets" / dataset
            try:
                ref = compute_reference_report(dataset_dir)
                self._send(200, ref)
            except FileNotFoundError as exc:
                self._send(404, {"error": str(exc)})
            except Exception as exc:
                self._send(500, {"error": str(exc)})
        else:
            self._send(404, {"error": "not found"})

    def do_POST(self) -> None:
        if self.path != "/jobs":
            self._send(404, {"error": "not found"})
            return

        try:
            length = int(self.headers.get("Content-Length") or 0)
        except ValueError:
            self._send(400, {"error": "bad Content-Length"})
            return

        try:
            script, args, py_files = parse_request(self.rfile.read(length))
            job = store.start(script, args, py_files)
        except BadRequest as exc:
            self._send(400, {"error": str(exc)})
        except RuntimeError as exc:
            self._send(409, {"error": str(exc)})
        else:
            self._send(202, public_job(job, include_summary=False))

    def log_message(self, *_: Any) -> None:
        pass


if __name__ == "__main__":
    (DATA_DIR / "spark-events").mkdir(parents=True, exist_ok=True)
    (DATA_DIR / "reports").mkdir(parents=True, exist_ok=True)
    ThreadingHTTPServer(("0.0.0.0", 8000), Handler).serve_forever()
