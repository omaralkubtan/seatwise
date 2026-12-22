# Seatwise

A local exam registration app with an ASP.NET Core 10 API, vanilla JavaScript UI, Dapper and PostgreSQL. The API also runs the simulated payment worker. [Design proposal](DESIGN.md) · [Performance measurements](PERFORMANCE.md) · [Security and failure handling](SECURITY.md)

## Run and sign in

Prerequisites are Docker with Compose v2, a running Linux container engine and port 5080 available. From this repository's root run

```sh
docker compose up --build -d
docker compose ps
docker compose exec api dotnet Seatwise.Api.dll issue alex
```

Open [localhost:5080](http://localhost:5080). Browse as a guest or select **Sign in** and paste the 32-character code printed by the last command. If the first build is still starting, check [readiness](http://localhost:5080/health/ready) and `docker compose logs api`. Re-run the issue command once ready.

Use `jamie` for the other student or `staff` for the report. Each code works once for ten minutes. Sign out before changing accounts. A new login invalidates the previous session for that account. Sessions last four hours. Use separate browser profiles if you want to view both roles side by side.

The demo operator has terminal access and can issue any demo identity. Treat the terminal and Docker daemon as trusted. All people, exams and fees are fictional. The API binds to loopback and PostgreSQL has no published host port. Keep this exercise local. It does not process real payments.

### Three-minute walkthrough

1. Filter by subject and date. Look at a full session and page through the results. As Alex, hold a seat. Closing checkout keeps the hold in **My bookings**.
2. Before paying, run `docker compose exec api dotnet Seatwise.Api.dll simulate alex decline`. Select **Pay**. The hold remains available after the decline.
3. Run `docker compose exec api dotnet Seatwise.Api.dll simulate alex late-approve`. Retry, refresh while pending and watch it confirm automatically. A confirmed future booking can be cancelled.
4. Sign out. Issue a staff code with `docker compose exec api dotnet Seatwise.Api.dll issue staff`. Sign in and find Jamie on today's **Data Structures** report.
5. Sign out and issue a code for Jamie. Under **My bookings** choose **Take exam**, type an answer and wait for **Draft saved**. Reopen the exam to recover it. Submit once. Refresh to see the receipt. Sign in with a new staff code to see Jamie disappear from the report.

Startup adds upcoming sessions over eight UTC days and a pre-confirmed exam for the current UTC day. Restart the API on a new UTC day to add that day's example. The catalog only lists future starts. `docker compose down` stops the project while keeping data. Only for a deliberate reset of this demo, `docker compose down -v` also erases its named database volume.

### Simulated provider

The operator selects the next **new** payment for a student. The browser sends only an attempt UUID. For example, run the following command before pressing Pay.

```sh
docker compose exec api dotnet Seatwise.Api.dll simulate jamie late-decline
```

| Mode | Effect |
| --- | --- |
| `approve` | Confirm immediately. Default when no override is waiting |
| `decline` | Retain the original hold deadline |
| `late-approve`, `late-decline` | Return 202 pending immediately. A result becomes due after eight seconds |
| `offline` | Return 503 before recording a charge. A retry is safe |
| `no-response` | Keep pending through expiry, then void |

A new override replaces the previous unconsumed override. The simulator models a timeout without keeping a network socket open. Attempts that reach settlement after expiry are voided, even if the worker was down.

## Tests and measurement

```sh
docker compose run --build --rm tests
docker compose run --rm benchmark
```

The first command runs all xUnit tests. Each integration test uses a unique schema in real PostgreSQL and removes it afterwards. The second command is optional. It creates a million bookings in a scratch schema and rolls back. Allow disk space and several minutes. See [measurements and limitations](PERFORMANCE.md). With Python 3.10+ and the local API running on 5080, `python bench/burst.py` exercises a read-only burst.

### Optional host development

Use .NET 10 SDK and a separate PostgreSQL 15+ development database. The user must be able to create schemas. Supply your own connection through the environment and avoid committing credentials. Below is a PowerShell example with placeholders. Stop any other API using port 5080 first.

```powershell
$env:ConnectionStrings__Seatwise = 'Host=localhost;Database=seatwise;Username=<user>;Password=<password>'
dotnet run --project Seatwise.Api --urls http://localhost:5080
```

In a second terminal with the same environment run `dotnet run --project Seatwise.Api -- issue alex` or `dotnet test`. For database-free tests use `dotnet test --filter "Category!=Integration"`. On Linux/macOS set the environment variable with `export`. Compose runs PostgreSQL privately, so the host setup needs its own database.

## Business rules

- Seats are interchangeable within a session. Fees are fixed whole USD. Different sessions can overlap. A student may have one active seat per session and up to three unpaid holds in total. The deadline is the earlier of five minutes and the start time.
- A hold permits up to five recorded attempts. Pending seats cannot be cancelled or paid for again. Confirmed bookings are cancellable before the start. Simulated fees are non-refundable.
- Only a confirmed owner can open the one free-text question during `[start, end)`. The database clock decides. A final answer must be nonblank and at most 4,000 UTF-16 code units. A saved draft does not count as a submission. Drafts are versioned, cleared on submission and cleaned in batches after the exam closes.
- A receipt is returned only after commit. Retrieve it in booking history. The report lists confirmed students with no submission and fetches one extra row to detect a next page. A new request reflects current data.

## API quick reference

All browser calls are same-origin. For login send JSON with the issued code and header `X-Seatwise: sign-in`. Retain the HTTP-only session cookie and use the returned `contextId` as the `X-Seatwise` header for every subsequent POST. A context identifier alone cannot authenticate a request. Keys, answers and codes belong outside URLs.

| Method and route | Input or result |
| --- | --- |
| GET /api/sessions | Public. Optional `subject`, `date=YYYY-MM-DD` (UTC), `page=1`. Six per page |
| POST /api/login | `{"code":"<one-time code>"}` |
| GET /api/me · POST /api/logout | Current account and context · Revoke session |
| POST /api/sessions/{sessionId}/hold | 201 with a booking UUID |
| GET /api/bookings | Owner's history, status, eligibility and receipt |
| POST /api/bookings/{id}/pay | `{"attemptId":"<UUID>"}` |
| POST /api/bookings/{id}/cancel | 204 on release |
| GET /api/bookings/{id}/question | Open question, private draft and revision |
| POST /api/bookings/{id}/draft | `{"answer":"...","revision":0}` then use the returned revision |
| POST /api/bookings/{id}/submit | `{"answer":"..."}` returns 201 with a receipt |
| GET /api/staff/sessions | Session options for the report |
| GET /api/staff/sessions/{sessionId}/missing | Optional `after=0&size=10`, maximum 100. Pass `next` as `after` |
| GET /health/live · GET /health/ready | Process response · Database read check |

Reuse the same `attemptId` when a payment response is uncertain. Each student can use a given ID for one booking only. A replay returns the current outcome. Use a fresh ID after a decline. If the outcome is uncertain, check history before starting a new operation.

Hold, draft and submission accept an optional `Idempotency-Key` UUID header. A matching hold or submission replay returns the original booking ID or receipt. For an open exam, replaying the latest draft save with the same key, text and input revision returns the saved revision. Reusing the latest key with different input or sending an outdated revision returns 409. The UI retries an interrupted draft save once. It never automatically retries a payment or final submission.

Expected responses include 400 for invalid input, 401 for a missing or expired session, 403 for a wrong role or request context, 404 for an unknown or unowned resource, 409 for conflicting state, 429 for saturation and 503 for temporary unavailability. Respect Retry-After.

API problem responses include a stable `code` and a request `traceId`. For example, `session_full` and `draft_conflict` both return 409. A `provider_offline` response means the simulator recorded no charge. A `database_busy` response can leave the outcome uncertain. See [recovery tests](Seatwise.Tests/RecoveryTests.cs) for examples.

## Code map

- [Program](Seatwise.Api/Program.cs) configures services, policies and middleware. [Endpoints](Seatwise.Api/Endpoints.cs) maps HTTP requests to operations. [ApiErrors](Seatwise.Api/ApiErrors.cs) defines problem codes.
- [Access](Seatwise.Api/Access.cs), [Security](Seatwise.Api/Security.cs) and [Operator](Seatwise.Api/Operator.cs) cover enrollment, sessions and request checks.
- [Rules](Seatwise.Api/Rules.cs) contains business decisions you can test without PostgreSQL. [BookingService](Seatwise.Api/BookingService.cs) owns holds, cancellations and payment initiation. [ExamService](Seatwise.Api/ExamService.cs) owns drafts and submission.
- [PaymentSettlement](Seatwise.Api/PaymentSettlement.cs) applies immediate and delayed results using the same settlement logic. [Workers](Seatwise.Api/Workers.cs) schedules payment processing and expired draft cleanup independently.
- [Queries](Seatwise.Api/Queries.cs) and [SQL](Seatwise.Api/Sql) contain the read models, schema, seed and staff report.
- [UI](Seatwise.Api/wwwroot) is served by the API. [Tests](Seatwise.Tests) exercise business rules, HTTP behavior and PostgreSQL concurrency.
