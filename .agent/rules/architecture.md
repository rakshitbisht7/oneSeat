# OneSeat — Project Instructions

OneSeat is a numbered-seat event ticketing system built to prove one core guarantee: **a seat is never sold twice**, even under heavy concurrent demand.

## 1. Core Guarantees

Every change must uphold these four guarantees:

| # | Guarantee | Enforcement Mechanism |
|---|---|---|
| G1 | A seat is never sold twice for the same event | PostgreSQL row locks (`FOR UPDATE`), one `event_seats` row per seat, and a unique index on `tickets(event_seat_id)` |
| G2 | Every captured payment ends in tickets or a full refund | Razorpay webhook, refund background job, and reconciliation job |
| G3 | Repeating a booking request or webhook has no extra effect | `(user_id, idempotency_key)` uniqueness and saved `webhook_events.provider_event_id` |
| G4 | An expired hold never blocks another customer | Expiry checked at request time (`hold_expires_at < now()`), not only by the cleanup job |

## 2. Architecture & Dependency Rules

Strict one-way dependencies:

```text
OneSeat.Api    ──► OneSeat.Infrastructure ──► OneSeat.Core
OneSeat.Worker ──► OneSeat.Infrastructure ──► OneSeat.Core
```

| Project | Owns | Must NOT Contain |
|---|---|---|
| `OneSeat.Core` | Entities, enums, state rules, use cases, interfaces (`IPaymentGateway`, `IEventPublisher`, repositories) | SQL, EF Core, HTTP, ASP.NET, Razorpay, or Kafka types |
| `OneSeat.Infrastructure` | EF Core `AppDbContext`, migrations, SQL locks, Razorpay/Kafka/email clients | Business decisions (e.g., who gets a refund) |
| `OneSeat.Api` | Thin controllers, input validation, JWT auth, problem details, webhook signature check | Booking rules or SQL |
| `OneSeat.Worker` | Background job schedules/loops and Kafka consumers calling `Core` use cases | Duplicated business rules |
| `frontend` (Angular 22) | UI screens, countdown timer, Razorpay Checkout window | Decisions about seat availability, prices, or payment success |

## 3. Critical Concurrency & Transaction Rules

1. **Deterministic lock order:** Always lock `event_seats` **in ascending ID order (`ORDER BY id FOR UPDATE`)** first, then lock the `bookings` row. Never violate this order.
2. **Insert booking first on hold:** Use `INSERT INTO bookings ... ON CONFLICT (user_id, idempotency_key) DO NOTHING` before locking seats so duplicate requests serialize instead of competing.
3. **No external I/O inside DB transactions:** Never call Razorpay, Kafka, or SMTP inside an open PostgreSQL transaction.
4. **Trust the webhook, not the browser:** Only the `payment.captured` webhook (or reconciliation job) confirms a booking.
5. **Transactional Outbox (Milestone 4):** Save `BookingConfirmed` in `outbox_messages` within the same transaction as confirming the booking. Consumers must record handled IDs in `processed_messages`.

## 4. Data & Security Standards

- **IDs:** Application-generated UUIDs.
- **Money:** `decimal` / PostgreSQL `numeric` — never `float` or `double`. Razorpay amounts are converted to integer paise (₹500 = `50000`).
- **Timestamps:** Always UTC (`DateTimeOffset` / `timestamptz`).
- **Ownership:** Filter every booking query by the authenticated user ID; return `404` (not `403`) for someone else's booking.
- **Webhook verification:** Validate `X-Razorpay-Signature` (HMAC-SHA256) against the raw request body using `CryptographicOperations.FixedTimeEquals`. Respond within 5 seconds.
- **Secrets:** Never commit `.env` or `appsettings.Development.json`. Use User Secrets locally and environment variables in production.

## 5. Milestones & Scope (v1)

- **Milestone 1 (Basics):** Accounts, venues, events, publishing, seat map
- **Milestone 2 (Booking):** Holds (1–6 seats, 5 min), idempotency keys, cancel, hold cleanup job
- **Milestone 3 (Payment):** Razorpay test mode (resets hold to 10 min once), webhook, QR tickets, automatic full refunds
- **Milestone 4 (Async):** Transactional outbox, Kafka, ticket emails (Mailpit locally), reconciliation job (3+ days)
- **Milestone 5 (Proof):** k6 load test, Dockerfiles, README, proof query returning 0 duplicate confirmed seats

Out of scope for v1: real money, cancelling confirmed bookings, editing published events, unnumbered seating, door scanning, resale/transfers, discount codes, refresh tokens, microservices, Kubernetes.

## 6. Testing Standards

- **Unit tests (`OneSeat.UnitTests`):** xUnit — domain rules, state transitions, totals, expiry checks.
- **Integration tests (`OneSeat.IntegrationTests`):** xUnit + `WebApplicationFactory` + **Testcontainers.PostgreSql**. Never use EF Core InMemory (it lacks row locks).
- **Guarantee tests required:**
  1. 50 parallel requests for 1 seat → 1 × `201`, 49 × `409`
  2. Parallel requests for the same 2 seats in opposite order → no deadlock
  3. Same `Idempotency-Key` sent in parallel → 1 booking
  4. Duplicate webhook → 1 set of tickets
  5. Expired hold with cleanup disabled → next customer can hold it
  6. Late payment after seats are lost → `refund_pending`
  7. Invalid webhook signature → `400`, nothing persisted
  8. Accessing another customer's booking → `404`