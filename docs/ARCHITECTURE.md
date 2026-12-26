# SeatLock architecture

SeatLock sells numbered seats for events. Organisers publish events. Customers hold seats, pay and receive QR tickets.

The main requirement is also the hardest: **a seat must never be sold twice**, even when many people want it at the same moment.

To create the repository and run it, see [SETUP.md](./SETUP.md).

## Contents

1. [Guarantees](#1-guarantees)
2. [Scope](#2-scope)
3. [System overview](#3-system-overview)
4. [Project structure](#4-project-structure)
5. [Booking flow from start to finish](#5-booking-flow-from-start-to-finish)
6. [Key flows in detail](#6-key-flows-in-detail)
7. [States](#7-states)
8. [Data model](#8-data-model)
9. [API](#9-api)
10. [Security](#10-security)
11. [When something fails](#11-when-something-fails)
12. [Decisions and trade-offs](#12-decisions-and-trade-offs)
13. [Testing](#13-testing)

## 1. Guarantees

Every design choice below supports one of these.

| # | Guarantee | What enforces it |
|---|---|---|
| G1 | A seat is never sold twice for the same event | Row locks, one database row per seat, and a unique index on tickets |
| G2 | Every captured payment ends in tickets or a full refund | Webhook, refund job and reconciliation job |
| G3 | Repeating a booking request or a webhook has no extra effect | Idempotency keys and saved webhook event IDs |
| G4 | An expired hold never blocks another customer | Expiry is checked when seats are requested, not only by a job |

## 2. Scope

### In scope for version 1

- **Accounts:** register and log in as a customer or an organiser
- **Venues:** numbered seats, grouped into sections and rows
- **Events:** create a draft, then publish it with one price per section
- **Seat map:** see which seats are free
- **Booking:** hold 1 to 6 seats for 5 minutes, and cancel before paying
- **Payment:** pay in INR through Razorpay test mode. Starting payment resets the hold to 10 minutes, once only
- **Refunds:** automatic and in full when a payment arrives too late
- **Tickets:** QR codes in the app and by email

### Out of scope for version 1

- Real money
- Cancelling or refunding a confirmed booking
- Changing or cancelling a published event
- Events without numbered seats
- Scanning tickets at the door
- Resale, ticket transfers, discount codes and other currencies
- Password reset, social login and refresh tokens
- Mobile apps, microservices and Kubernetes

### Who can do what

| Action | Visitor | Customer | Organiser |
|---|---|---|---|
| Browse published events and seat maps | Yes | Yes | Yes |
| Hold seats, pay and see tickets | No | Own bookings only | No |
| Create venues and events | No | No | Yes |
| Publish an event | No | No | Own events only |

### What each milestone adds

| Milestone | Adds | Guarantees met |
|---|---|---|
| 1. Basics | Accounts, venues, events, publishing, seat map | |
| 2. Booking | Holds, repeat-request handling, cancelling, hold cleanup | G1, G4, and G3 for bookings |
| 3. Payment | Razorpay, webhook, tickets, refunds, first deployment | G3 for webhooks, and G2 when the webhook arrives |
| 4. Async | Outbox, Kafka, ticket emails, reconciliation | G2 in full |
| 5. Proof | Load test, Dockerfiles, README | Evidence for G1 |

## 3. System overview

```mermaid
flowchart LR
    user(["Customer or organiser"])
    web["Angular app"]
    api["SeatLock.Api"]
    worker["SeatLock.Worker"]
    razorpay{{"Razorpay test mode"}}
    db[("PostgreSQL")]
    kafka[["Kafka"]]
    mail{{"Email server"}}

    user --> web
    web -->|"JSON over HTTPS"| api
    web -->|"Checkout window"| razorpay
    api <-->|"Orders and webhook"| razorpay
    api -->|"Read and write"| db
    worker -->|"Refunds"| razorpay
    worker -->|"Jobs and outbox"| db
    worker <-->|"Booking events"| kafka
    worker -->|"QR tickets"| mail
```

- **Angular app:** shows the screens. It never decides whether a seat is free or a payment worked.
- **API:** handles every browser request and the Razorpay webhook.
- **PostgreSQL:** the single source of truth for seats, bookings and payments.
- **Worker:** runs background jobs, such as hold cleanup, refunds and looking for missed payments. Customers can still hold and pay for seats if it stops.
- **Kafka:** carries booking events to consumers, from milestone 4.
- **Razorpay:** takes the payment, then calls the webhook to say the money was captured.

## 4. Project structure

```text
seatlock/
├── SeatLock.slnx
├── global.json                       .NET SDK version
├── dotnet-tools.json                 dotnet-ef version
├── compose.yaml                      PostgreSQL, Kafka and Mailpit for local use
├── .env                              local password, never committed
├── .github/workflows/ci.yml          build, lint and test on every pull request
├── docs/
│   ├── ARCHITECTURE.md
│   └── SETUP.md
├── backend/
│   ├── src/
│   │   ├── SeatLock.Core/            rules and use cases
│   │   │   ├── Users/
│   │   │   ├── Venues/
│   │   │   ├── Events/               create and publish
│   │   │   ├── Bookings/             hold, cancel, expire
│   │   │   ├── Payments/             start, confirm, refund, IPaymentGateway
│   │   │   ├── Tickets/
│   │   │   └── Messaging/            event types, IEventPublisher
│   │   ├── SeatLock.Infrastructure/  code that talks to other systems
│   │   │   ├── Persistence/          DbContext, migrations, SQL locks
│   │   │   ├── Payments/             RazorpayGateway, FakePaymentGateway
│   │   │   ├── Messaging/            Kafka publisher and consumer
│   │   │   └── Email/                ticket email with QR code
│   │   ├── SeatLock.Api/             HTTP only
│   │   │   ├── Controllers/
│   │   │   ├── Auth/                 login tokens, password hashing
│   │   │   ├── Webhooks/             Razorpay signature check
│   │   │   └── Program.cs
│   │   └── SeatLock.Worker/          background jobs only
│   │       ├── Jobs/                 hold cleanup, refunds, reconciliation, outbox
│   │       ├── Consumers/            ticket email
│   │       └── Program.cs
│   └── tests/
│       ├── SeatLock.UnitTests/       rules and state changes
│       └── SeatLock.IntegrationTests/  API and SQL on real PostgreSQL
├── frontend/
│   └── src/app/
│       ├── core/                     auth service, HTTP interceptor, route guards
│       ├── shared/                   reusable UI parts
│       └── features/
│           ├── auth/                 login, register
│           ├── events/               event list, seat map
│           ├── bookings/             countdown, payment, tickets
│           └── organiser/            venues, events, publishing
└── load-tests/                       k6 scripts
```

### Which project can use which

An arrow means "can use". `Core` uses nothing else, so its rules can be tested without a database or a network.

```mermaid
flowchart LR
    api["SeatLock.Api"] --> infra["SeatLock.Infrastructure"]
    worker["SeatLock.Worker"] --> infra
    infra --> core["SeatLock.Core"]
```

### What each project owns

| Project | Owns | Must not contain |
|---|---|---|
| `SeatLock.Core` | Entities, state rules, use cases, and interfaces for storage, payments and messages | SQL, HTTP, or Razorpay and Kafka types |
| `SeatLock.Infrastructure` | EF Core, SQL locks, migrations, and the Razorpay, Kafka and email clients | Business decisions, such as who gets a refund |
| `SeatLock.Api` | Routes, input checks, login, status codes and the webhook signature check | Booking rules or SQL |
| `SeatLock.Worker` | Schedules and loops that call use cases in `Core` | Its own copy of a rule |
| `frontend` | Screens, the countdown and the Razorpay Checkout window | Decisions about seats, prices or payment success |

## 5. Booking flow from start to finish

```mermaid
flowchart TD
    pick["Customer picks 1 to 6 seats"] --> free{"Are all seats free?"}
    free -->|"No"| conflict["Return 409 and<br/>refresh the seat map"]
    conflict --> pick
    free -->|"Yes"| hold["Hold the seats for 5 minutes"]
    hold --> next{"What happens next?"}
    next -->|"Customer cancels"| release["Release the seats"]
    next -->|"Time runs out"| release
    next -->|"Customer pays"| checkout["Reset the hold to<br/>10 minutes, then open<br/>Razorpay Checkout"]
    checkout --> captured{"Payment captured?"}
    captured -->|"No, time runs out"| release
    captured -->|"Yes"| webhook["Razorpay calls the webhook"]
    webhook --> owns{"Does the booking<br/>still own its seats?"}
    owns -->|"Yes"| sold["Mark the seats sold<br/>and create tickets"]
    sold --> email["Email the QR tickets"]
    owns -->|"No"| refund["Refund the full amount"]
```

## 6. Key flows in detail

**Lock order rule:** lock the seats in ID order first, then the booking. Every flow that changes an existing booking follows this rule, because two flows that lock in different orders can deadlock.

### 6.1 Hold seats

```mermaid
sequenceDiagram
    autonumber
    participant W as Angular app
    participant A as API
    participant D as PostgreSQL

    W->>A: POST /events/{id}/bookings with Idempotency-Key
    A->>D: Begin, then insert the booking unless the key exists
    alt Key already used
        A->>D: Roll back
        A-->>W: 200 with the original booking
    else New request
        A->>D: Lock the seats in ID order
        alt A seat is taken
            A->>D: Roll back
            A-->>W: 409 Conflict
        else All seats are free
            A->>D: Hold the seats, save prices and total, commit
            A-->>W: 201 with the booking and its expiry time
        end
    end
```

Before this transaction, the API checks that the event is published and hasn't started.

```sql
BEGIN;

-- 0 rows inserted means a repeat request: ROLLBACK and return the original booking.
INSERT INTO bookings (id, user_id, event_id, idempotency_key, status, total, expires_at)
VALUES (@bookingId, @userId, @eventId, @key, 'pending_payment', 0, now() + interval '5 minutes')
ON CONFLICT (user_id, idempotency_key) DO NOTHING;

-- ORDER BY makes every request lock seats in the same order.
SELECT id, price,
       (status = 'available' OR (status = 'held' AND hold_expires_at < now())) AS can_hold
FROM event_seats
WHERE event_id = @eventId AND id = ANY(@seatIds)
ORDER BY id
FOR UPDATE;

-- Seat missing: ROLLBACK and return 400. can_hold is false: ROLLBACK and return 409.

UPDATE event_seats
SET status = 'held', booking_id = @bookingId, hold_expires_at = now() + interval '5 minutes'
WHERE id = ANY(@seatIds);

INSERT INTO booking_seats (booking_id, event_seat_id, price)
SELECT @bookingId, id, price FROM event_seats WHERE id = ANY(@seatIds);

UPDATE bookings
SET total = (SELECT sum(price) FROM booking_seats WHERE booking_id = @bookingId)
WHERE id = @bookingId;

COMMIT;
```

- **The booking is inserted first** so that two copies of the same request wait for each other instead of competing for the seats. This doesn't break the lock order rule, because no other transaction can lock a row it can't see yet.
- **Expired holds count as free here**, so sales never depend on the cleanup job running on time.

### 6.2 Pay and confirm

```mermaid
sequenceDiagram
    autonumber
    participant W as Angular app
    participant A as API
    participant D as PostgreSQL
    participant R as Razorpay
    participant K as Worker

    W->>A: POST /bookings/{id}/payment
    A->>D: Check that the booking is pending and its hold is live
    A->>R: Create an order for the booking total
    R-->>A: Order ID
    A->>D: Lock, check again, save the payment, reset the hold once
    A-->>W: Order ID, public key and seconds left
    W->>R: Open Checkout and pay
    R->>A: payment.captured webhook
    A->>A: Check the signature on the raw body
    A->>D: Begin, save the event ID, lock the seats, then the booking
    alt Booking still owns its seats
        A->>D: Seats sold, booking confirmed, tickets created, commit
    else Seats are gone
        A->>D: Payment marked refund_pending, commit
    end
    A-->>R: 200
    loop Until the status changes
        W->>A: GET /bookings/{id}
    end
    opt Payment is refund_pending
        K->>R: Refund the full amount
        K->>D: Payment marked refunded
    end
```

What the webhook does depends on the booking when it arrives:

| Booking when the webhook arrives | Result |
|---|---|
| Pending, owns all its seats, and the amount matches | Seats are sold, the booking is confirmed and tickets are created |
| Already confirmed by this same payment | Nothing changes |
| Anything else, such as expired, cancelled or seats taken | Payment becomes `refund_pending`. If the booking was still pending, it becomes `expired` and any seats it still owns are released |

If the timer has passed but nobody took the seats and cleanup hasn't run, the booking still owns them, so the payment succeeds.

Rules for this flow:

- **Never call Razorpay inside a database transaction.** A slow network call would keep seats locked.
- **One payment row per booking.** If a customer clicks Pay twice, both requests return the same order.
- **Set the Checkout `timeout` to the seconds left on the hold.** It isn't exact, because browsers can pause timers in background tabs. The refund path covers late payments.
- **Don't trust the browser's success message.** Only the webhook or the reconciliation job confirms a booking.
- **Answer the webhook within 5 seconds.** Otherwise Razorpay treats it as failed and sends it again, for up to 24 hours.

### 6.3 Email the tickets

This flow is added in milestone 4.

```mermaid
sequenceDiagram
    autonumber
    participant A as API
    participant D as PostgreSQL
    participant O as Outbox job (Worker)
    participant K as Kafka
    participant E as Email consumer (Worker)
    participant M as Email server

    A->>D: Confirm the booking and save BookingConfirmed together
    O->>D: Read unsent messages
    O->>K: Publish with the booking ID as key
    O->>D: Mark the messages sent
    K->>E: BookingConfirmed
    E->>D: Was this message handled before?
    alt No
        E->>M: Send the QR tickets
        E->>D: Save the message ID
    else Yes
        E->>E: Skip it
    end
```

Saving the message in the same transaction as the booking means the two can't disagree. If Kafka is down, the message waits in the outbox.

### 6.4 Background jobs

| Job | Added in | What it does | Why it's safe to run again |
|---|---|---|---|
| Hold cleanup | Milestone 2 | Expires pending bookings whose time has passed and releases their seats | Checks the status again after locking |
| Refunds | Milestone 3 | Sends `refund_pending` payments to Razorpay | Sends the payment row's ID as `X-Refund-Idempotency`, so Razorpay refunds once |
| Reconciliation | Milestone 4 | Asks Razorpay about orders that have no webhook yet | Uses the same confirm step as the webhook |
| Outbox | Milestone 4 | Publishes saved messages to Kafka | Consumers skip messages they already handled |

Reconciliation keeps checking an order for at least 3 days, because a bank can confirm a payment that late.

## 7. States

### Seat

```mermaid
stateDiagram-v2
    direction LR
    [*] --> available: event published
    available --> held: customer holds it
    held --> available: cancelled or expired
    held --> held: expired hold taken over
    held --> sold: payment confirmed
    sold --> [*]
```

### Booking

```mermaid
stateDiagram-v2
    direction LR
    [*] --> pending_payment: seats held
    pending_payment --> confirmed: payment confirmed
    pending_payment --> cancelled: customer cancels
    pending_payment --> expired: time runs out
    confirmed --> [*]
    cancelled --> [*]
    expired --> [*]
```

### Payment

```mermaid
stateDiagram-v2
    direction LR
    [*] --> created: order created
    created --> captured: booking confirmed
    created --> refund_pending: seats are gone
    refund_pending --> refunded: Razorpay accepts the refund
    captured --> [*]
    refunded --> [*]
```

A failed card or UPI attempt doesn't change the payment state. The customer can try again on the same order until the hold ends.

## 8. Data model

IDs are UUIDs created by the app. Money is `numeric`, never a floating-point type. Times are stored in UTC. `created_at` columns are left out of the diagram.

```mermaid
erDiagram
    users ||--o{ venues : owns
    users ||--o{ events : organises
    users ||--o{ bookings : makes
    venues ||--o{ seats : has
    venues ||--o{ events : hosts
    events ||--o{ event_seats : sells
    seats ||--o{ event_seats : "sold as"
    events ||--o{ bookings : receives
    bookings |o--o{ event_seats : "currently owns"
    bookings ||--|{ booking_seats : lists
    event_seats ||--o{ booking_seats : "listed in"
    bookings ||--o| payments : "paid by"
    bookings ||--o{ tickets : produces
    event_seats ||--o| tickets : "admits with"

    users {
        uuid id PK
        text email UK
        text password_hash
        text role
    }
    venues {
        uuid id PK
        uuid organiser_id FK
        text name
        text city
    }
    seats {
        uuid id PK
        uuid venue_id FK
        text section
        text row_label
        int seat_number
    }
    events {
        uuid id PK
        uuid venue_id FK
        uuid organiser_id FK
        text title
        timestamptz starts_at
        text status
    }
    event_seats {
        uuid id PK
        uuid event_id FK
        uuid seat_id FK
        numeric price
        text status
        uuid booking_id FK
        timestamptz hold_expires_at
    }
    bookings {
        uuid id PK
        uuid user_id FK
        uuid event_id FK
        text idempotency_key
        text status
        numeric total
        timestamptz expires_at
    }
    booking_seats {
        uuid booking_id PK,FK
        uuid event_seat_id PK,FK
        numeric price
    }
    payments {
        uuid id PK
        uuid booking_id FK
        text order_id UK
        text payment_id UK
        text refund_id
        numeric amount
        text status
    }
    tickets {
        uuid id PK
        uuid booking_id FK
        uuid event_seat_id FK
        text code UK
    }
    webhook_events {
        text provider_event_id PK
        text type
    }
    outbox_messages {
        uuid id PK
        text type
        jsonb payload
        timestamptz processed_at
    }
    processed_messages {
        text consumer PK
        uuid message_id PK
    }
```

`event_seats.booking_id` is the booking that owns the seat now. `booking_seats` is the permanent record of what each booking asked for, so it stays the same after a hold expires.

### Rules the database enforces

| Table | Rule | What it prevents |
|---|---|---|
| `seats` | Unique `(venue_id, section, row_label, seat_number)` | The same seat entered twice |
| `event_seats` | Unique `(event_id, seat_id)` | Two sellable copies of one seat |
| `event_seats` | Check: `available` has no booking, `held` has a booking and an expiry time, `sold` has a booking | Half-updated seats |
| `bookings` | Unique `(user_id, idempotency_key)` | Two bookings from one double-click |
| `payments` | Unique `booking_id`, `order_id` and `payment_id` | Two payments for one booking |
| `tickets` | Unique `event_seat_id` | A second ticket for the same seat, as the last line of defence |
| `webhook_events` | Primary key `provider_event_id` | Handling one webhook twice |
| `processed_messages` | Primary key `(consumer, message_id)` | Handling one message twice |

Add these indexes for the background jobs:

- `bookings (expires_at)` where `status = 'pending_payment'`
- `payments (status)` where `status IN ('created', 'refund_pending')`
- `outbox_messages (created_at)` where `processed_at IS NULL`

## 9. API

All paths start with `/api/v1`. Errors use the standard problem details format.

| Method and path | Who | Success | Main errors |
|---|---|---|---|
| `POST /auth/register` | Anyone | 201 | 409 email already used |
| `POST /auth/login` | Anyone | 200 with a token | 401 wrong email or password |
| `POST /venues` | Organiser | 201 | 400 |
| `POST /events` | Organiser | 201 as a draft | 400, 404 venue not found |
| `POST /events/{id}/publish` | Event owner | 200 | 404, 409 already published |
| `GET /events` | Anyone | 200 | |
| `GET /events/{id}/seats` | Anyone | 200 | 404 |
| `POST /events/{id}/bookings` | Customer | 201, or 200 for a repeat | 400, 404, 409 seat taken |
| `GET /bookings/{id}` | Booking owner | 200 | 404 |
| `POST /bookings/{id}/cancel` | Booking owner | 200 | 404, 409 no longer pending |
| `POST /bookings/{id}/payment` | Booking owner | 200 with order details | 404, 409 hold expired |
| `GET /bookings/{id}/tickets` | Booking owner | 200 | 404 |
| `POST /webhooks/razorpay` | Razorpay | 200 | 400 bad signature |

- Publishing takes one price per section and creates one `event_seats` row per seat.
- The seat map shows expired holds as available, using the same rule as the hold flow.
- Razorpay amounts are in paise, so ₹500 is sent as `50000`.

## 10. Security

- **Passwords:** hashed with ASP.NET Core's `PasswordHasher`.
- **Login:** a JWT that lasts 60 minutes. Version 1 has no refresh tokens, so users log in again after that.
- **Ownership:** every booking query also filters by the logged-in user. Someone else's booking returns `404`, so nobody can discover which IDs exist.
- **Prices:** always read from the database, never from the browser.
- **Webhook:** check `X-Razorpay-Signature` (HMAC-SHA256) against the raw body, using `CryptographicOperations.FixedTimeEquals`.
- **Ticket codes:** at least 128 random bits, so they can't be guessed.
- **Rate limits:** on login and registration, added before the first deployment.
- **Secrets:** user secrets on your computer, environment variables when deployed.

## 11. When something fails

| What goes wrong | What happens |
|---|---|
| Two customers choose the same seat | The first lock wins. The other customer gets `409` |
| A customer double-clicks Book | Both requests return the same booking |
| The API crashes while holding seats | The transaction rolls back and the seats stay free |
| The worker stops | Customers can still book. Refunds and emails wait until it restarts |
| Razorpay sends a webhook twice | The event ID is already saved, so the second one does nothing |
| A webhook never arrives | Reconciliation finds the payment (from milestone 4) |
| Payment arrives after the seats are gone | It is refunded in full |
| A webhook is for an unknown order | It is logged and answered with `200` |
| Kafka is down | Messages wait in the outbox |
| The worker crashes after sending an email but before saving that it did | The customer may get the same email twice. Version 1 accepts this |
| Razorpay accepts a refund, but it fails later | Version 1 doesn't detect this. Check the Razorpay dashboard |

## 12. Decisions and trade-offs

| Decision | Why | Trade-off |
|---|---|---|
| Lock rows in PostgreSQL, not Redis | The seat check and the update happen in one transaction, with one source of truth | Requests for the same seat wait in line, so transactions must be short |
| Lock first (pessimistic) instead of checking versions afterwards (optimistic) | Many people want the same seats, so optimistic locking would cause many failed retries | Lock order must be the same everywhere |
| One `event_seats` row per seat | A seat can have only one owner at a time | Publishing a large event creates many rows |
| One API and one worker, not microservices | One database transaction can cover seats, bookings and payments | Both parts share a database and are released together |
| Outbox instead of publishing straight to Kafka | A crash can't leave a booking without its message | Messages can be sent twice, so consumers must skip repeats |
| Kafka for booking events | It's for practising event-driven design, and more consumers can be added later | At this size, the worker could send the email without it |
| Webhook confirms the booking, not the browser | Customers can close the tab, and browser data can be faked | The page has to wait and check for the result |
| `IPaymentGateway` with a fake version | Tests run without a network, and the provider can be changed | One more interface to maintain |

## 13. Testing

| Level | What it covers | Tools |
|---|---|---|
| Unit | State changes, totals and expiry rules | xUnit |
| Integration | Endpoints, SQL locks, database rules and webhooks | xUnit, `WebApplicationFactory`, Testcontainers |
| Frontend | Seat selection, countdown and error messages | Vitest |
| Load | Many customers competing for a few seats | k6 |

Integration tests must use real PostgreSQL. EF Core's in-memory provider has no row locks, so it would hide the exact bugs these tests look for.

### Tests that prove the guarantees

| # | Test | Expected result | Proves |
|---|---|---|---|
| 1 | 50 parallel requests for one seat | One `201` and 49 `409` | G1 |
| 2 | Parallel requests for the same two seats, listed in opposite order | One succeeds, with no deadlock | G1 |
| 3 | The same idempotency key sent in parallel | One booking | G3 |
| 4 | The same webhook sent twice | One set of tickets | G3 |
| 5 | A seat with an expired hold, with cleanup turned off | The next customer can hold it | G4 |
| 6 | Payment arrives after the seats are gone | Payment is `refund_pending` | G2 |
| 7 | A webhook with a wrong signature | `400`, and nothing is saved | Security |
| 8 | Another customer's booking ID | `404` | Security |

After test 1 passes, remove `FOR UPDATE` and run it again. It should now fail. If it still passes, it isn't testing the lock.

### Check after a load test

This query must return no rows:

```sql
SELECT bs.event_seat_id
FROM booking_seats bs
JOIN bookings b ON b.id = bs.booking_id
WHERE b.status = 'confirmed'
GROUP BY bs.event_seat_id
HAVING count(*) > 1;
```
