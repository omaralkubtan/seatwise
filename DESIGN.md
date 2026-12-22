# Configuring a booking product

I would ship a shared reservation engine and a small set of versioned domain templates. An operator chooses a template, edits a guided form, previews a complete customer journey and publishes a revision. The engine owns availability, holds, confirmation, cancellation and authorization. A template defines how a resource is allocated and which screens and follow-up actions apply.

| Template | Inventory and constraints | Customer journey |
| --- | --- | --- |
| Exams | Interchangeable seats per session, one booking per student | Filter subjects, pay, submit during the window, retrieve receipt |
| Cinema | Named seats per showing, entire selection held atomically | Choose movie and time, pick adjacent seats on a map, receive tickets |
| Restaurant | Tables by party size, allowed combinations, meal duration and cleanup buffer | Enter party size first, see viable times, optionally pay a deposit |
| Clinic | Qualified practitioner, room, variable visit duration and buffers | Choose service, see matching clinicians and private appointment times |

The differences affect correctness. A room cannot host overlapping appointments, even when two services use different calendars. A table for six may be unsuitable for two guests. Each template would therefore use a tested allocation strategy with its own database constraints. A cinema would reserve every selected seat in a consistent order in one transaction. Exam submission would be an exam-specific capability.

## What the operator controls

A template can expose opening hours, blackout dates, time zone, permitted durations, capacity, hold length, cancellation deadlines, approved payment options, language, accessible branding and a limited field builder. The builder supports typed fields with required flags, length limits and predefined choices. Forms have a live preview and a simulated booking. Publishing validates resource conflicts and shows which future slots will change.

Operators cannot upload executable scripts, SQL or arbitrary HTML, weaken access controls, or override concurrency and payment invariants. Sensitive fields require explicit product support and role-based visibility. A clinic would need a separate privacy and compliance review before launch. New allocation models require reviewed code. These limits let non-technical operators make reversible changes without breaking existing reservations.

## Example onboarding for a restaurant

1. The owner selects **Restaurant**, enters the venue time zone and chooses dinner service from 18:00 to 23:00, Tuesday through Sunday.
2. They add four two-person tables and two four-person tables on a simple floor plan. They mark only tables A and B as combinable for four guests.
3. They choose 90 minutes per meal, 15 minutes for cleanup and 15-minute start intervals. A preview shows the latest valid seating at 21:15. A 21:30 booking would run past closing.
4. They enable a deposit for parties of four, choose a 24-hour cancellation cutoff and add a high-chair checkbox. Customers see party size, suitable times and the deposit before confirmation.
5. The owner tests a party of four with A already occupied and checks that A+B is unavailable. They confirm a sample booking, inspect the staff calendar and publish.

The configuration editor would require a verified operator role scoped to one business. Each revision would record its author and require server-side validation. Customers could never select a payment outcome, edit availability policies or choose a staff role. Preview would run against synthetic data with no live credentials.

Each booking retains the policy revision and quoted price accepted at checkout. Publishing cannot shorten an existing hold or silently move a confirmed guest. The operator can review an audit log and roll back future availability to a previous revision.

## How the restaurant settings would be stored

The form would publish a policy row keyed by business and revision. Typed columns hold durations and deposit amounts. Validated JSONB describes optional fields such as the high-chair checkbox. Resources keep stable IDs across revisions.

For example, booking 501 at restaurant 7 references revision 3 and seats four guests at 18:00. It creates two active allocation rows in one transaction.

| Business | Booking | Table | Occupied on May 1, local time |
| --- | --- | --- | --- |
| 7 | 501 | A | 18:00–19:45 |
| 7 | 501 | B | 18:00–19:45 |

Both intervals include cleanup. A PostgreSQL exclusion constraint on business, resource and overlapping time ranges would block B alone at 19:30 and allow it at 19:45. Cancelling or expiring a hold releases its allocations while preserving booking history.
