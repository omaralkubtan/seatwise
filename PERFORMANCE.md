# Performance and failure behavior

## Who still needs to submit?

[The production query](Seatwise.Api/Sql/report.sql) filters confirmed bookings by session and student ID, then uses `NOT EXISTS` against the submission primary key. The active-booking index enforces one current seat per student per session. A smaller confirmed-only index includes the booking ID so the planner can also choose a covering scan. The cursor is the last returned student ID. It is unique within this filtered set.

### Reproduce

Run from the root with a local `psql` client against a disposable PostgreSQL database. The example uses the Compose database (local password `local-demo`).

```sh
psql -X -h 127.0.0.1 -p 55433 -U seatwise -d seatwise -v ON_ERROR_STOP=1 -f bench/report.sql
```

[The SQL script](bench/report.sql) creates a separate schema inside a transaction, loads the application schema, generates data, runs ANALYZE, measures with EXPLAIN (ANALYZE, BUFFERS) and rolls back. Allow spare disk for tables, indexes and WAL. The prepared query mirrors the API with an extra OFFSET parameter for comparison.

- 100,000 students × 10 sessions = 1,000,000 bookings. Every fifth student is cancelled. Of 800,000 confirmed bookings, 600,000 have submitted.
- Each session has 20,000 missing students. The two deep queries return the same 51 IDs. The extra row tells the API whether there is another page.
- Local PostgreSQL 15.1 on Windows, single client, custom plans. One warm-up per case, then five interleaved executions. Values are server execution times in milliseconds, excluding planning, HTTP and data generation.

| Case | Five samples on final schema (ms) | Median (ms) |
| --- | --- | ---: |
| First page | 6.305, 1.422, 3.950, 3.258, 1.897 | 3.258 |
| Student ID > 80,000 | 6.061, 1.898, 3.983, 3.178, 4.961 | 3.983 |
| OFFSET 16,000 | 986.193, 866.096, 931.736, 1124.835, 1235.805 | 986.193 |

The first page used an ordered active-booking index scan. For the deep cursor PostgreSQL chose the student-history index and a nested-loop anti join, inspecting about 202 qualifying booking candidates to produce 51 missing rows. The OFFSET plan used a parallel hash anti join and fed 16,051 rows into the limit. The database did not always choose the dedicated covering index. Check actual plans and write overhead before adding more indexes.

An earlier run before adding the unpaid hold deadline index had medians of 1.819, 2.092 and 543.213 ms respectively. Machine load and cache state varied. These are examples of the work avoided by seeking, not a universal speedup. Sparse missing students, especially at the end of a session, can still require scanning many confirmations. If that dominates, measure a transactionally maintained outstanding-submissions table against its write cost.

## Concurrent work

- [Integration tests](Seatwise.Tests/ApiTests.cs) start 300 different students competing for 20 seats directly through the service. Twenty distinct students win. The database pool limits simultaneous connections. A separate HTTP test issues 12 requests for one seat and verifies one winner. A forced lock conflict returns 503 and the seat remains usable. Another test saturates registration while a valid answer succeeds.
- Run `python bench/burst.py` with Python 3.10+ and the Compose app running. The script starts 64 local clients, each making ten sequential catalog requests. It uses only loopback and performs no writes. This is a closed-loop smoke test on the demo catalog. Do not equate 640 total requests with 640 simultaneous users.
- In one earlier run with a shared 24-request limit and no queue, 409 requests succeeded and 231 were shed (429). Successful p95 was 170.2 ms. With a separate catalog budget of 12 and a FIFO queue of 64, two runs both returned 640 successes. Successful p95 was 1,258.3 ms on the first and 275.8 ms on the second. Docker Desktop, PostgreSQL 16, local client, varying machine load. The queue trades waiting time for fewer rejections. Neither configuration is a capacity target.

## Operating limits and next steps

The instance admits 12 catalog requests, 12 general requests and 12 submissions concurrently. Only catalog requests queue. The pool holds up to 40 connections. Seat locks wait up to two seconds. Clients should respect Retry-After, add jitter, check state after ambiguous failures and reuse payment IDs. A limiter protects one process. It offers no cross-instance fairness or protection against a determined abusive client.

| Failure or bottleneck | Current behavior | Next step if measured in production |
| --- | --- | --- |
| One popular session | Allocation is serialized and counts active rows. Separate sessions can progress independently. | Model individual seat rows or an atomic inventory counter with expiry reconciliation. Benchmark skew and lock waits. |
| Mass submissions | Per-booking locks, unique receipts and separate request capacity. No unbounded queue of late answers. | Measure tail latency near the deadline. Decide whether durable, server-timestamped intake before grading is required. |
| Worker interruption | Pending attempts persist. The next worker run rechecks the outcome under lock. A late capture is voided. | Partition or claim due work, alert on oldest pending age, deduplicate provider events and reconcile uncertain charges. |
| Database outage | Temporary failures may return 503. A lost commit response can be ambiguous. No optimistic success is shown. | Managed failover, backup restore drills and reconciliation before retrying writes. |
| Read-heavy traffic | Live database reads, six sessions per page. Student history and staff session choices are intended for demo volumes. | Page long histories, cache stable metadata briefly and keep final capacity checks on the primary. |
| Multiple replicas | Database constraints and locks are shared. Pools and request budgets are per process. | Cap total connections across replicas, add gateway quotas by verified user and monitor p95/p99, lock waits, pool waits, 429/503 rates and submission failures. |

Before a real launch I would replay realistic mixed reads and writes on a staging database with the expected skew, an agreed latency objective and explicit integrity checks after each run. These experiments establish local behavior only.
