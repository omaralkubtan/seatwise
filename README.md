# Seatwise

A small exam registration app built with ASP.NET Core 10, Dapper, PostgreSQL and browser-native JavaScript. The same process serves the UI, JSON API and simulated payment worker.

## Run locally

Install Docker with Compose v2 and start the engine. Ports 5080 and 55433 must be free. From the repository root run

```sh
docker compose up --build -d
```

Open [localhost:5080](http://localhost:5080). The first build downloads the images and NuGet packages. Check startup with `docker compose logs api`. Stop with `docker compose down`. Bookings survive restarts in a named volume. To intentionally erase this demo's data and start fresh, use `docker compose down -v` before starting it again.

**Local demonstration only.** The profile selector sets an untrusted demo header. Anyone using the API can select either student or the staff profile. All data, fees and credentials are fictitious. Keep both services on loopback.

### A three-minute walkthrough

1. As Alex, filter the catalog, inspect the remaining counts and try **Hold seat**. Close the payment dialog to keep the hold and return via **My bookings**.
2. Select **Decline**. Retry the same hold with **Timeout, then approve**. Refresh the browser while pending. The simulated result becomes due after eight seconds and the page polls every two seconds. A confirmed future booking can be cancelled.
3. Switch profiles in the upper right to Robin (staff). Choose today's **Data Structures** exam and find Alex among the students awaiting submission. Use the arrows to change pages.
4. Switch back to Alex. Under **My bookings**, open the pre-confirmed Data Structures exam and submit an answer. Refresh to retrieve the same receipt. Check the report again. Alex is gone and Jamie is still eligible for the demo.

Startup adds sample sessions for the next eight UTC days and a pre-confirmed exam for the current UTC day. Restart the API on a new UTC day to seed that day's live example. The catalog contains upcoming sessions only.

## Tests

With Docker running, execute the entire suite from the repository root. No host SDK is needed.

```sh
docker compose run --build --rm tests
```

The test image uses the same source as the API. xUnit unit tests target the time boundaries and state rules. WebApplicationFactory integration tests use real PostgreSQL in a random schema per test and drop that schema afterwards. They cover concurrent holds, duplicated payments, delayed settlement, ownership, a complete submission flow, reporting and overload behavior.

### Optional host development

Use the .NET 10 SDK and PostgreSQL 15+ with an empty development database whose user can create schemas. To use only the Compose database, start `docker compose up -d db`. Stop the containerized API before binding the same port locally. In PowerShell run

```powershell
$env:ConnectionStrings__Seatwise = 'Host=127.0.0.1;Port=55433;Database=seatwise;Username=seatwise;Password=local-demo'
dotnet run --project Seatwise.Api --urls http://localhost:5080
```

On macOS/Linux use `export ConnectionStrings__Seatwise='...'` with the same value. In a separate terminal, use `dotnet test` for all tests (defaults to the Compose database) or `dotnet test --filter "Category!=Integration"` for database-free tests. Set the same environment variable for a different test database.

## Rules and trade-offs

- Each session has interchangeable seats and a fixed fee in whole USD. A student can hold one active seat per session. Different sessions can overlap. Holds expire at the earlier of five minutes and the start time. A declined attempt can be retried before that original deadline.
- The mock simulates an immediate decision or a provider timeout. A timeout persists the attempt and returns HTTP 202 immediately. It does not keep a network call open. A worker checks due attempts once per second. Processing after expiry voids the attempt, even if the worker was down. Pending seats cannot be cancelled or paid for again. Confirmed seats are cancellable before the start and simulated fees are non-refundable.
- An exam has one free-text question, available to confirmed owners during `[start, end)`. Answers must be nonblank and at most 4,000 UTF-16 code units. A submission is immutable. Its receipt remains in booking history. The database clock after lock acquisition decides acceptance.
- A session row lock serializes changes to seat allocation. Under READ COMMITTED, a fresh count after acquiring that lock sees committed changes. All capacity writers must follow this protocol. Expired seats stop counting on reads even before the next hold cleans up stale rows. A partial unique index guards against duplicate active bookings.
- Submission locks only its booking, so classmates can submit concurrently. The primary key of `submissions` is the booking ID. Duplicate submissions return 409. Fetch history if the response was lost.
- The staff report uses an ordered student ID cursor and fetches one extra row to detect a next page. It reflects current data on each request. Refresh from page one to see earlier changes.

## API quick reference

Send `X-Demo-User: alex`, `jamie` or `staff`. The catalog is public. POST bodies use JSON. IDs in braces are path parameters.

| Method and route | Input or result |
| --- | --- |
| GET /api/sessions | Optional `subject`, `date=YYYY-MM-DD` (UTC), `page=1`. Six per page |
| POST /api/sessions/{sessionId}/hold | Returns 201 with a booking UUID |
| GET /api/bookings | Current student's history, effective status, available question and receipt |
| POST /api/bookings/{id}/pay | `{"attemptId":"<new UUID>","scenario":"approve"}` |
| POST /api/bookings/{id}/cancel | Returns 204 on release |
| POST /api/bookings/{id}/submit | `{"answer":"..."}` returns 201 with a receipt |
| GET /api/staff/sessions | Session options for the report |
| GET /api/staff/sessions/{sessionId}/missing | Optional `after=0&size=10`, maximum 100. Pass `next` as `after` |

Payment scenarios are `approve`, `decline`, `late-approve` and `late-decline`. Reuse the attempt UUID for a transport retry. The first stored outcome wins. Use a fresh UUID for a new attempt after a decline. A new attempt cannot pay a pending or confirmed booking. Recheck history after any ambiguous timeout.

Expected errors include 400 for invalid input, 403 for a wrong role, 404 for an unknown or unowned booking, 409 for a conflicting transition, 429 for concurrency saturation and 503 for temporary database contention. Respect `Retry-After` on overload.

## Where to start reading

| File | Responsibility |
| --- | --- |
| [Program.cs](Seatwise.Api/Program.cs) | HTTP routes, demo identity, request budgets and error mapping |
| [Rules.cs](Seatwise.Api/Rules.cs) | Business rules and deterministic provider scenarios |
| [BookingService.cs](Seatwise.Api/BookingService.cs) | Transactions, payment worker and submission |
| [Queries.cs](Seatwise.Api/Queries.cs) and [SQL](Seatwise.Api/Sql) | Read models, schema, seed and staff report |
| [wwwroot](Seatwise.Api/wwwroot) | View rendering, browser interactions and styling |
| [Performance notes](PERFORMANCE.md) | Reproducible query and concurrency experiments, limits and scaling |
| [Design proposal](DESIGN.md) | Configurable booking products for other domains |

For deployment beyond this exercise, replace demo identities with verified authentication and server-side authorization. Use managed secrets, TLS, versioned migrations, separate seed data, tested backups and monitoring. Real payments require verified provider events, reconciliation and a refund policy. The simulator makes no external calls.
