"""Спостерігач ключа власника ролі в etcd (РПО ЛР6 О6.1): фіксує власника, create_revision і час без власника."""

import argparse
import base64
import contextlib
import json
import math
import time
import urllib.request
from dataclasses import dataclass
from datetime import datetime


@dataclass(frozen=True)
class Owner:
    name: str
    revision: int
    lease: str
    ttl: int | None


def post(etcd: str, path: str, body: dict) -> dict:
    data = json.dumps(body).encode()
    req = urllib.request.Request(
        f"{etcd}{path}", data=data, method="POST", headers={"Content-Type": "application/json"}
    )
    with urllib.request.urlopen(req, timeout=2) as resp:
        return json.load(resp)


def read_owner(etcd: str, key: str) -> Owner | None:
    encoded_key = base64.b64encode(key.encode()).decode()
    kvs = post(etcd, "/v3/kv/range", {"key": encoded_key}).get("kvs", [])
    if not kvs:
        return None
    kv = kvs[0]
    lease = str(kv.get("lease", "0"))
    ttl = post(etcd, "/v3/lease/timetolive", {"ID": lease}).get("TTL") if lease != "0" else None
    return Owner(base64.b64decode(kv["value"]).decode(), int(kv["create_revision"]), lease, ttl)


def stamp() -> str:
    return datetime.now().strftime("%H:%M:%S.%f")[:-3]


def watch(etcd: str, key: str, every_s: float, duration_s: float | None) -> None:
    seen = False
    last: Owner | None = None
    absent_since: float | None = None
    deadline = None if duration_s is None else (time.monotonic() + duration_s)

    while deadline is None or time.monotonic() < deadline:
        try:
            owner = read_owner(etcd, key)
        except OSError as error:
            print(f"{stamp()}  UNKNOWN: etcd unreachable: {error}", flush=True)
            seen, absent_since = False, None
            time.sleep(1.0)
            continue

        same = seen and ((owner is None and last is None) or (
            owner is not None and last is not None and (owner.name, owner.revision) == (last.name, last.revision)
        ))
        if not same:
            if owner is None:
                absent_since = time.monotonic()
                print(f"{stamp()}  NO OWNER", flush=True)
            else:
                gap = "" if absent_since is None else f"  (no owner for {time.monotonic() - absent_since:.2f} s)"
                ttl = "-" if owner.ttl is None else owner.ttl
                print(f"{stamp()}  owner {owner.name}  create_revision {owner.revision}  lease {owner.lease}  ttl {ttl}{gap}", flush=True)
                absent_since = None
            seen, last = True, owner

        time.sleep(every_s)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("key", nargs="?", default="/roles/assigner")
    parser.add_argument("--etcd", default="http://localhost:2379")
    parser.add_argument("--every", type=float, default=0.2)
    parser.add_argument("--duration", type=float, default=None)
    args = parser.parse_args()
    if not math.isfinite(args.every) or args.every <= 0:
        parser.error("--every must be positive")
    with contextlib.suppress(KeyboardInterrupt):
        watch(args.etcd, args.key, args.every, args.duration)


if __name__ == "__main__":
    main()
