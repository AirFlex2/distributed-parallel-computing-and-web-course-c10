"""Тонкий клієнт etcd v3 HTTP JSON gateway (лише стандартна бібліотека Python)."""

from __future__ import annotations

import base64
import json
import urllib.request
from collections.abc import Iterator
from typing import Any


def b64(text: str) -> str:
    return base64.b64encode(text.encode("utf-8")).decode("ascii")


def unb64(data: str) -> str:
    if not data:
        return ""
    return base64.b64decode(data).decode("utf-8")


class Etcd:
    def __init__(self, url: str, timeout_s: float = 2.0) -> None:
        self.url = url.rstrip("/")
        self.timeout_s = timeout_s

    def call(self, path: str, body: dict[str, Any], timeout_s: float | None = None) -> dict[str, Any]:
        req = urllib.request.Request(
            self.url + path,
            data=json.dumps(body).encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=timeout_s or self.timeout_s) as reply:
            return json.loads(reply.read() or b"{}")

    def grant(self, ttl_s: int) -> str:
        return str(self.call("/v3/lease/grant", {"TTL": ttl_s})["ID"])

    def keepalive(self, lease_id: str) -> int:
        res = self.call("/v3/lease/keepalive", {"ID": lease_id}).get("result", {})
        return int(res.get("TTL", 0))

    def revoke(self, lease_id: str) -> None:
        self.call("/v3/lease/revoke", {"ID": lease_id})

    def txn(self, compare: list[dict], success: list[dict], failure: list[dict] | None = None) -> dict[str, Any]:
        return self.call("/v3/kv/txn", {"compare": compare, "success": success, "failure": failure or []})

    def get(self, key: str) -> dict[str, Any] | None:
        kvs = self.call("/v3/kv/range", {"key": b64(key)}).get("kvs", [])
        if not kvs:
            return None
        kv = kvs[0]
        return {
            "value": unb64(kv.get("value", "")),
            "create_revision": int(kv["create_revision"]),
            "mod_revision": int(kv["mod_revision"]),
            "lease": str(kv.get("lease", "0")),
        }

    def watch(self, key: str, timeout_s: float = 15.0) -> Iterator[dict[str, Any]]:
        req = urllib.request.Request(
            self.url + "/v3/watch",
            data=json.dumps({"create_request": {"key": b64(key)}}).encode("utf-8"),
            headers={"Content-Type": "application/json"},
            method="POST",
        )
        with urllib.request.urlopen(req, timeout=timeout_s) as stream:
            for line in stream:
                for event in json.loads(line).get("result", {}).get("events", []):
                    kv = event.get("kv", {})
                    yield {
                        "type": event.get("type", "PUT"),
                        "value": unb64(kv.get("value", "")),
                        "create_revision": int(kv.get("create_revision", 0)),
                    }
