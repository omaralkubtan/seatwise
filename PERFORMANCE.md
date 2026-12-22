# Performance and failure behavior

## Who still needs to submit?

[The production query](Seatwise.Api/Sql/report.sql) filters confirmed bookings by session and student ID, then uses `NOT EXISTS` against the submission primary key. The active-booking index enforces one current seat per student per session. A smaller confirmed-only index includes the booking ID so the planner can also choose a covering scan. The cursor is the last returned student ID. It is unique within this filtered set.

### Reproduce

Run `docker compose run --rm benchmark` from the repository root with Docker running. Alternatively use `psql -X -v ON_ERROR_STOP=1 -f bench/report.sql` against your own disposable development database. The default Compose database has no published host port.

[The SQL script](bench/report.sql) creates a separate schema inside a transaction, loads the application schema, generates data, runs ANALYZE, measures with EXPLAIN (ANALYZE, BUFFERS) and rolls back. Allow spare disk for tables, indexes and WAL. The prepared query mirrors the API with an extra OFFSET parameter for comparison.

- 100,000 students × 10 sessions = 1,000,000 bookings. Every fifth student is cancelled. Of 800,000 confirmed bookings, 600,000 have submitted.
- Each session has 20,000 missing students. The two deep queries return the same 51 IDs. The extra row tells the API whether there is another page.
- PostgreSQL 16.16 in Docker Desktop on Windows, single client, custom plans. One warm-up per case, then five interleaved executions. Values are server execution times in milliseconds, excluding planning, HTTP and data generation.

| Case | Five samples on final schema (ms) | Median (ms) |
| --- | --- | ---: |
| First page | 5.033, 2.815, 4.745, 29.668, 2.616 | 4.745 |
| Student ID > 80,000 | 4.579, 2.199, 13.118, 2.077, 7.533 | 4.579 |
| OFFSET 16,000 | 1239.731, 992.446, 1474.009, 1089.861, 928.562 | 1089.861 |

The first page used an ordered active-booking index scan. For the deep cursor PostgreSQL chose the student-history index, discarded 2,313 rows by filter and passed 202 candidates to a nested-loop anti join to obtain 51 results. The OFFSET plan used a parallel hash right anti join and fed 16,051 rows into the limit. The database did not always choose the dedicated covering index. Inspect real plans and write overhead before adding more indexes.

The measured query returns only IDs and names. The database ran alongside other local builds and tests. Cache state, statistics and contention affect the timings. These samples illustrate the work avoided by seeking. They do not predict production throughput. When missing students are sparse the cursor may still scan many confirmations. If that dominates, measure a transactionally maintained outstanding-submissions table against its write cost.

## Concurrent work

- [Integration tests](Seatwise.Tests/ApiTests.cs) start 300 different students competing for 20 seats directly through the service. Two service instances share a PostgreSQL database and use separate local admission gates. Twenty distinct students win. The test compares their IDs with every persisted booking in that session. Other requests can encounter a business conflict (409) or bounded admission timeout (503). Neither may consume a seat. The database pool limits simultaneous connections. A separate HTTP test issues 12 requests for one seat and verifies one winner. A forced lock conflict returns 503 and the seat remains usable. Another test saturates registration while a valid answer succeeds.
- Run `python bench/burst.py` with Python 3.10+ and the Compose app running. The script starts 64 local clients, each making ten sequential catalog requests. It uses only loopback and performs no writes. This is a closed-loop smoke test on the demo catalog. Do not equate 640 total requests with 640 simultaneous users.
- In one earlier run with a shared 24-request limit and no queue, 409 requests succeeded and 231 were shed (429). Successful p95 was 170.2 ms. With a separate catalog budget of 12 and a FIFO queue of 64, two runs both returned 640 successes. Successful p95 was 618.3 ms on the first and 257.7 ms on the second in the latest run. Docker Desktop, PostgreSQL 16, local client, varying machine load. The queue trades waiting time for fewer rejections. Neither configuration is a capacity target.

## Operating limits and next steps

During development, a simultaneous bulk load and a 300-call race exposed pool exhaustion and lock timeouts. Seat changes now wait on one of 256 local semaphores before opening the transaction. The gate is selected by session ID. Unrelated IDs can share a gate. A two-second wait bounds the delay, and database locks still protect writes across processes. A test that treated every timeout as a sold-out conflict was corrected to check the persisted winners explicitly.

In an isolated Compose project, restarting PostgreSQL caused the payment worker to back off for two and then four seconds. Readiness recovered. A separate API restart with one pending simulated approval resulted in exactly one approved payment and one confirmed booking. These checks cover controlled restarts. They do not simulate disk loss or a regional outage.

The instance admits 12 catalog requests, 12 general requests and 12 submissions concurrently. Only catalog requests queue. The pool holds up to 40 connections. Authenticated requests also perform a session lookup. Login traffic has an independent per-IP rate budget. These budgets do not reserve database connections exclusively. Seat locks wait up to two seconds. Clients should respect Retry-After, add jitter, check state after ambiguous failures and reuse payment IDs. A limiter protects one process. It offers no cross-instance fairness or protection against a determined abusive client.

| Failure or bottleneck | Current behavior | Next step if measured in production |
| --- | --- | --- |
| One popular session | Allocation is serialized and counts active rows. Separate sessions can progress independently. | Model individual seat rows or an atomic inventory counter with expiry reconciliation. Benchmark skew and lock waits. |
| Mass submissions | Per-booking locks, unique receipts and separate request capacity. No unbounded queue of late answers. | Measure tail latency near the deadline. Decide whether durable, server-timestamped intake before grading is required. |
| Worker interruption | Pending attempts persist. The worker rechecks the deadline under lock. A partial index on the later of the due time and retry time keeps deferred settlements behind ready work. A late approval is voided. | Monitor skipped locks, repeated failures and oldest pending age. Deduplicate provider events and reconcile uncertain charges. |
| Database outage | Temporary failures may return 503. A lost commit response can be ambiguous. No optimistic success is shown. | Managed failover, backup restore drills and reconciliation before retrying writes. |
| Read-heavy traffic | Live database reads, six sessions per page. Student history and staff session choices are intended for demo volumes. | Page long histories, cache stable metadata briefly and keep final capacity checks on the primary. |
| Multiple replicas | Database constraints and locks are shared. Pools and request budgets are per process. | Cap total connections across replicas, add gateway quotas by verified user and monitor p95/p99, lock waits, pool waits, 429/503 rates and submission failures. |

Before a real launch I would replay realistic mixed reads and writes on a staging database with the expected skew, an agreed latency objective and explicit integrity checks after each run. These experiments establish local behavior only.
