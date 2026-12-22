# Trust boundaries and recovery

Seatwise is a local exercise with synthetic data. The browser, its clock and every submitted identifier are untrusted. The operator, private Compose network and database are trusted. A person with shell or Docker access can issue any demo account, read data or change the simulated provider. Do not deploy this demo on a shared network or put real student records in it.

## Access and privacy

- The operator issues 128-bit random, ten-minute codes. Only their digests are stored. Login consumes a code and creates a session in one transaction. Each account has at most one current session. A new login replaces it. Logout deletes its digest. Database time enforces the four-hour expiry.
- A 256-bit opaque session value lives in an HttpOnly, SameSite=Strict, host-only session cookie scoped to /api. Secure is set for HTTPS. Plain HTTP is for this loopback demo. Cookies do not isolate different ports on the same host, so avoid untrusted services on the demo host. No login code, session token, question or answer goes in a URL or browser storage.
- The API requires authentication by default and checks role and booking ownership on the server. Public endpoints are login, catalog and health checks. The browser sends a session-specific context header for writes. Login uses a fixed custom header. Cross-origin forms cannot add these headers. There is no CORS grant. Present Origin and Fetch Metadata headers must match the request. The session context also detects stale tabs after identity changes.
- The API sends question text and draft only on an explicit owner request during the open exam before submission. The staff report exposes student IDs and names. Final answers have no read endpoint. Booking IDs in API paths and pagination cursors are identifiers, never proof of authority.
- Responses use no-store, a same-origin content security policy, frame and object restrictions, nosniff and no-referrer. Rendered dynamic text is escaped or assigned through text/value properties. SQL values use bound parameters. Unknown JSON members and duplicate properties are rejected. Kestrel limits request bodies to 32 KiB.
- The UI cannot hide authorized content from its recipient. Developer tools can inspect the browser's own requests and responses, including an entered code and the open question. HttpOnly limits JavaScript access to a cookie. It does not conceal it from the owner of the device. Blocking shortcuts, copy or right-click offers no integrity guarantee. This exercise cannot prevent screenshots, collusion, shared devices or outside assistance.

## Integrity and restart behavior

| Event | Decision and recovery |
| --- | --- |
| Concurrent seat requests | A bounded local wait protects the pool. PostgreSQL locks the session row before counting. Under READ COMMITTED the next statement sees previous commits. All allocation writers must follow this protocol. A student row lock also protects the three-hold budget across sessions. |
| Duplicate active booking | A partial unique index rejects duplicates. Reads calculate effective expiry. The next hold clears stale entries before counting. No cleanup worker is required to free capacity. |
| Checkout retried | Price comes from the session. The server checks ownership, then looks up the attempt by authenticated student and client UUID. A different booking for the same key returns 409. Other students have independent keys. The server assigns a separate settlement ID. Partial unique indexes allow at most one outstanding attempt and one approval per booking. Only the operator controls the simulator. |
| Provider unavailable | Offline returns 503 before an attempt. A timeout persists a pending attempt. No response means the hold expires. A late approval processed at or after the deadline is voided. No real funds move. |
| Worker restart or contention | Each due payment is resolved in a short transaction with booking and payment row locks. SKIP LOCKED lets other work proceed. Settlement never grants an unreserved seat. At most 100 are processed per tick. Infrastructure failures back off to a 30-second ceiling. |
| Settlement data or constraint error | For PostgreSQL error classes 22 and 23 during settlement, a savepoint rolls back both writes. The worker keeps the row locks, records a failure count and schedules a retry with randomized exponential delay capped at 60 seconds. Other due payments can proceed. Persistent failures need operator review. The hold deadline still applies. |
| Concurrent exam writes | Submission and draft writes lock only the owned booking. Eligibility uses database time after the lock. A draft revision conflict returns 409. A unique submission key protects the final record. The receipt and draft removal commit together. |
| Interrupted browser | After a pause of about 1.8 seconds the UI attempts a server draft save. On interruption or temporary overload it retries once with the same key, revision and text. Only the latest draft key is retained. Reopen to check the stored draft if the save remains uncertain. Unsaved edits can be lost. Check history after a lost final response. A matching request key and answer can retrieve the same receipt. |
| Database unavailable | No private request can be authorized without the database. Transient errors return 503 when possible. A lost commit response has an unknown outcome. Reconcile before retrying. Compose retries failed process exits up to five times. A named volume survives restarts but is not a backup. |

## Resource limits

- Each process has separate concurrency limits for catalog, general requests and final submissions. Only catalog traffic queues. Login allows 12 attempts per IP per minute. Authenticated accounts have a 30-write budget per minute and a separate 12-write budget for submissions. Logout is exempt from those account budgets.
- Connection acquisition is bounded at five seconds, commands at eight seconds, local seat admission and database row-lock waits at two seconds each. These are individual budgets. A whole request can take longer. Honor Retry-After and check history before retrying.
- The API container runs as a non-root user with dropped capabilities, no privilege escalation, read-only root and temporary writable storage. PostgreSQL has no published host port. Compose credentials are deliberately local defaults. The demo database role can create schema and seed data.

## Before a real deployment

Use verified institutional identity, MFA for staff, least-privilege database roles and separate migration credentials. Deploy behind HTTPS with managed secrets and trusted proxy configuration. Apply per-tenant authorization, gateway quotas, audit trails without tokens or answers, retention policies and encrypted backups with restore drills. Monitor both health endpoints, queue age, draft failures, lock waits and rejected requests. Validate provider signatures, amount, currency and event identity. Use durable dispatch, reconciliation, idempotent captures and explicit refunds for uncertain real-world payment outcomes.

A real assessment also needs a policy for exam integrity and outages. Keep real question banks out of source control. Consider randomized forms, supervised assessment where appropriate, accessibility accommodations and a documented appeal process.

The design follows the OWASP guidance on [authorization](https://cheatsheetseries.owasp.org/cheatsheets/Authorization_Cheat_Sheet.html), [session management](https://cheatsheetseries.owasp.org/cheatsheets/Session_Management_Cheat_Sheet.html) and [cross-site request forgery prevention](https://cheatsheetseries.owasp.org/cheatsheets/Cross-Site_Request_Forgery_Prevention_Cheat_Sheet.html).
