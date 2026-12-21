"""Small local HTTP smoke test. No external traffic or writes."""
from collections import Counter
from concurrent.futures import ThreadPoolExecutor
from http.client import HTTPConnection
from time import perf_counter
from threading import Barrier

workers = 64
start = Barrier(workers)


def browse(_):
    client = HTTPConnection("127.0.0.1", 5080, timeout=15)
    try:
        start.wait(timeout=20)
        samples = []
        for _ in range(10):
            before = perf_counter()
            client.request("GET", "/api/sessions?page=1")
            response = client.getresponse()
            response.read()
            samples.append((response.status, (perf_counter() - before) * 1000))
        return samples
    finally:
        client.close()


if __name__ == "__main__":
    with ThreadPoolExecutor(max_workers=workers) as pool:
        results = [sample for batch in pool.map(browse, range(workers)) for sample in batch]
    counts = Counter(status for status, _ in results)
    print("HTTP responses:", dict(counts))
    ok = sorted(ms for status, ms in results if status == 200)
    if not ok or set(counts) - {200, 429}:
        raise SystemExit("Unexpected result")
    print(f"Successful requests only: p50={ok[(len(ok)-1)//2]:.1f} ms, p95={ok[int(len(ok)*.95)]:.1f} ms")
