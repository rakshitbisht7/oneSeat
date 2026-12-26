# OneSeat — C# & .NET 10 Coding Instructions

Follow these conventions when writing or reviewing C# code across `OneSeat.Core`, `OneSeat.Infrastructure`, `OneSeat.Api`, `OneSeat.Worker`, and the test projects.

## 1. General Style & Modern C#

- Target **.NET 10** with nullable reference types enabled (`<Nullable>enable</Nullable>`) and implicit usings enabled.
- Use **file-scoped namespaces**: `namespace OneSeat.Core.Bookings;`.
- Prefer **primary constructors** for services, controllers, and handlers that only store injected dependencies.
- Use **`record`** types for DTOs, requests, responses, and domain events.
- Use **`sealed`** on concrete classes not designed for inheritance (services, controllers, jobs, entities where appropriate).
- Pass **`CancellationToken cancellationToken = default`** through all async repository, service, and controller methods.
- Always use `async`/`await`; never block with `.Result` or `.Wait()`.

## 2. Naming & Organization

- Organize by **feature/domain slice** (`Users/`, `Venues/`, `Events/`, `Bookings/`, `Payments/`, `Tickets/`, `Messaging/`), matching `ARCHITECTURE.md`.
- Suffix async methods with `Async` (except controller actions if following ASP.NET Core conventions).
- Prefix interfaces with `I` (`IPaymentGateway`, `IEventPublisher`, `IBookingRepository`).
- One primary public type per file; file name matches type name.

## 3. Domain Modeling (`OneSeat.Core`)

- **IDs:** Use `Guid` generated in the application (e.g., `Guid.CreateVersion7()` or `Guid.NewGuid()`).
- **Money:** Always use `decimal`. Never use `float` or `double`. Convert to `long` paise only at the Razorpay adapter boundary (`checked((long)(amount * 100m))`).
- **Time:** Always use `DateTimeOffset` in UTC (`TimeProvider` / `DateTimeOffset.UtcNow`). Inject `TimeProvider` into time-sensitive rules (hold expiry, event start checks) so unit tests are deterministic.
- **State invariants:** Encapsulate state transitions inside domain methods (e.g., `Publish()`, `Cancel()`, `Expire()`, `Confirm()`) rather than exposing public property setters for `Status`.
- **Zero external dependencies:** Do not import `Microsoft.EntityFrameworkCore`, `Microsoft.AspNetCore.*`, `Npgsql`, `Confluent.Kafka`, or `MailKit` inside `OneSeat.Core`.

## 4. Persistence & Concurrency (`OneSeat.Infrastructure`)

- Use PostgreSQL snake_case naming for tables and columns (`event_seats`, `hold_expires_at`, `idempotency_key`).
- Enforce database constraints via Fluent API in `IEntityTypeConfiguration<T>` classes:
  - Unique indexes on `users(email)`, `seats(venue_id, section, row_label, seat_number)`, `event_seats(event_id, seat_id)`, `bookings(user_id, idempotency_key)`, `payments(booking_id)`, `payments(order_id)`, `payments(payment_id)`, and `tickets(event_seat_id)`.
  - Check constraint on `event_seats` validating `status` against `booking_id` and `hold_expires_at`.
  - Filtered indexes on `bookings(expires_at)`, `payments(status)`, and `outbox_messages(created_at)` for background jobs.
- For seat-locking transactions, execute explicit SQL with `ORDER BY id FOR UPDATE` inside a database transaction (`BeginTransactionAsync`). Keep transactions as short as possible.
- Never call external HTTP APIs (Razorpay) inside a database transaction.

## 5. API Layer (`OneSeat.Api`)

- Prefix all controllers with `[Route("api/v1/[controller]")]` or explicit `/api/v1/...` routes.
- Keep controllers thin: validate request models, extract the authenticated `userId` from JWT claims, call a `Core` use case, and map the result to HTTP status codes (`200`, `201`, `400`, `401`, `404`, `409`).
- Return errors using standard RFC 7807 **`ProblemDetails`**.
- Return **`404 NotFound`** (not `403`) when a customer requests another user's booking to prevent ID enumeration.
- For `POST /api/v1/webhooks/razorpay`, read the **raw request body** and verify `X-Razorpay-Signature` with `HMACSHA256` and `CryptographicOperations.FixedTimeEquals`.

## 6. Background Jobs (`OneSeat.Worker`)

- Every job (`HoldCleanupJob`, `RefundJob`, `ReconciliationJob`, `OutboxJob`) and Kafka consumer must be **idempotent** and safe to re-run after a crash.
- Resolve scoped services (`AppDbContext`, repositories) inside a fresh `IServiceScope` per iteration using `IServiceScopeFactory`.
- Log structured messages with `ILogger<T>` (including `BookingId`, `EventId`, `PaymentId` when relevant); never log secrets, JWTs, or raw passwords.

## 7. Testing (`OneSeat.UnitTests` & `OneSeat.IntegrationTests`)

- Use **xUnit** with clear test names (`Method_Scenario_ExpectedResult`).
- Unit tests must run fast with no Docker, network, or database; use fake implementations (e.g., `FakePaymentGateway`) and a controllable `TimeProvider`.
- Integration tests must run against real PostgreSQL via **Testcontainers.PostgreSql** and `WebApplicationFactory`.
- For concurrency tests, launch parallel requests with `Task.WhenAll` and assert both HTTP status counts and final database state.