"""Measure GET /v1/campaigns in a new, isolated Compose project. Python 3.10+."""
import argparse
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
from http.client import HTTPConnection
import json
import math
from pathlib import Path
import random
import statistics
import subprocess
import threading
import time
from uuid import uuid4

ROOT = Path(__file__).resolve().parents[1]
CATEGORIES = 12_000
OFFERS = 15
INDEX = (ROOT / "src/Promotions/Migrations/004_campaign_lookup.sql").read_text()
COMPOSE = ["docker", "compose", "-p", "promo-bench-" + uuid4().hex[:12],
           "-f", "compose.yaml", "-f", "bench/override.yaml"]


def docker(*args, stdin=None):
    return subprocess.run(COMPOSE + list(args), cwd=ROOT, input=stdin, text=True,
                          capture_output=True, check=True).stdout.strip()


def sql(statement):
    return docker("exec", "-T", "db", "psql", "-XAt", "-v", "ON_ERROR_STOP=1",
                  "-U", "promotions", "-d", "promotions", stdin=statement)


def measure(port, clients, seconds):
    gate = threading.Barrier(clients + 1)
    deadline = 0

    def worker(number):
        rng = random.Random(4900 + number)
        conn = HTTPConnection("127.0.0.1", port, timeout=5)
        durations = []
        errors = 0
        gate.wait()
        try:
            while time.perf_counter() < deadline:
                category = f"00000000-0000-0000-0000-{rng.randrange(1, CATEGORIES + 1):012x}"
                start = time.perf_counter()
                try:
                    conn.request("GET", "/v1/campaigns?categoryId=" + category)
                    response = conn.getresponse()
                    rows = json.loads(response.read())
                    if response.status != 200 or rows != [{"categoryId": category, "percent": OFFERS}]:
                        errors += 1
                except (OSError, ValueError, RuntimeError) as error:
                    if not errors:
                        print("Request failed:", error, flush=True)
                    errors += 1
                    conn.close()
                durations.append((time.perf_counter() - start) * 1000)
        finally:
            conn.close()
        return durations, errors

    with ThreadPoolExecutor(max_workers=clients) as pool:
        futures = [pool.submit(worker, n) for n in range(clients)]
        start = time.perf_counter()
        deadline = start + seconds
        gate.wait()
        values = [future.result() for future in futures]
        elapsed = time.perf_counter() - start
    durations = sorted(ms for items, _ in values for ms in items)
    count = len(durations)
    errors = sum(n for _, n in values)
    return {"requests": count, "elapsed_s": round(elapsed, 3), "rps": round(count / elapsed, 2),
            "p95_ms": round(durations[math.ceil(0.95 * count) - 1], 2), "errors": errors,
            "error_pct": round(100 * errors / count, 4)}


def run(args):
    docker("up", "-d", "--no-build", "api")
    port = int(docker("port", "api", "8080").rsplit(":", 1)[1])
    for _ in range(60):
        try:
            conn = HTTPConnection("127.0.0.1", port, timeout=1)
            conn.request("GET", "/health/ready")
            if conn.getresponse().status == 200:
                break
        except OSError:
            time.sleep(1)
        finally:
            conn.close()
    else:
        raise RuntimeError("API did not become ready")
    sql(f"""INSERT INTO promotions.campaigns(category_id, percent, starts_at, ends_at)
        SELECT ('00000000-0000-0000-0000-' || lpad(to_hex(category),12,'0'))::uuid,
               offer, '2020-01-01Z', '2100-01-01Z'
        FROM generate_series(1,{OFFERS}) offer CROSS JOIN generate_series(1,{CATEGORIES}) category;
        VACUUM ANALYZE promotions.campaigns;""")
    runs = {"baseline": [], "indexed": []}
    plans = {}
    for pair in range(args.pairs):
        for state in (("baseline", "indexed") if pair % 2 == 0 else ("indexed", "baseline")):
            sql("DROP INDEX IF EXISTS promotions.campaigns_by_category;")
            if state == "indexed":
                sql(INDEX)
            plans[state] = sql("""EXPLAIN (ANALYZE, BUFFERS) SELECT category_id, max(percent)
                FROM promotions.campaigns WHERE starts_at <= now() AND ends_at > now()
                AND category_id = ANY(ARRAY['00000000-0000-0000-0000-000000000001']::uuid[])
                GROUP BY category_id ORDER BY category_id;""").splitlines()
            measure(port, args.clients, 2)
            result = measure(port, args.clients, args.seconds)
            print(state, result, flush=True)
            runs[state].append(result)
    summary = {k: {m: statistics.median(r[m] for r in results) for m in ("rps", "p95_ms", "error_pct")}
               for k, results in runs.items()}
    return {"utc": datetime.now(timezone.utc).isoformat(), "clients": args.clients, "seconds": args.seconds,
            "rows": CATEGORIES * OFFERS, "warmup_seconds": 2, "runs": runs, "median": summary, "plans": plans}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--clients", type=int, default=12)
    parser.add_argument("--seconds", type=int, default=6)
    parser.add_argument("--pairs", type=int, default=3)
    parser.add_argument("--output", type=Path, default=ROOT / "work/benchmark.json")
    args = parser.parse_args()
    if min(args.clients, args.seconds, args.pairs) < 1:
        parser.error("clients, seconds and pairs must be positive")
    try:
        try:
            report = run(args)
        except subprocess.CalledProcessError as exc:
            raise RuntimeError(exc.stderr) from exc
        args.output.parent.mkdir(parents=True, exist_ok=True)
        args.output.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")
    finally:
        docker("down", "-v", "--remove-orphans")
