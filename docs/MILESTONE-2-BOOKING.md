# Milestone 2: Booking

When this milestone is done, a customer can hold 1 to 6 seats for 5 minutes, see a countdown, and cancel. If 50 people click the same seat at once, exactly one of them gets it.

This is the heart of the project and the part interviewers will ask about, so put most of your effort here.

Before you start, [milestone 1](./MILESTONE-1-BASICS.md) must be complete, including its tests on real PostgreSQL.

## Contents

1. [Scope](#1-scope)
2. [Flow](#2-flow)
3. [Step 1: Tables](#3-step-1-tables)
4. [Step 2: Write the test first](#4-step-2-write-the-test-first)
5. [Step 3: Hold the seats](#5-step-3-hold-the-seats)
6. [Step 4: Break it on purpose](#6-step-4-break-it-on-purpose)
7. [Step 5: Repeated requests](#7-step-5-repeated-requests)
8. [Step 6: Read and cancel a booking](#8-step-6-read-and-cancel-a-booking)
9. [Step 7: Clean up old holds](#9-step-7-clean-up-old-holds)
10. [Step 8: Angular](#10-step-8-angular)
11. [API](#11-api)
12. [Tests](#12-tests)
13. [Done when](#13-done-when)
14. [Common mistakes](#14-common-mistakes)
15. [Questions to be ready for](#15-questions-to-be-ready-for)
16. [Update ARCHITECTURE.md](#16-update-architecturemd)

## 1. Scope

| In this milestone | Not yet |
|---|---|
| Hold 1 to 6 seats of one event for 5 minutes | Paying for the booking |
| Hold all requested seats or none of them | Extending the hold |
| Repeating a request without booking twice | Cancelling a paid booking |
| Cancel before paying | Tickets |
| Release old holds in a background job | |

## 2. Flow

### Holding seats

```mermaid
flowchart TD
    request["POST /events/{id}/bookings<br/>with an Idempotency-Key"] --> rules{"1 to 6 different seats,<br/>event published and<br/>not started?"}
    rules -->|"No"| bad["400, 404 or 409"]
    rules -->|"Yes"| insert["Insert the booking"]
    insert --> repeat{"Key used before?"}
    repeat -->|"Yes"| original["Roll back. 200 with<br/>the original booking"]
    repeat -->|"No"| lock["Lock the seats<br/>in ID order"]
    lock --> free{"Is every seat free?"}
    free -->|"No"| taken["Roll back.<br/>409 with the taken seats"]
    free -->|"Yes"| hold["Hold the seats, commit.<br/>201 with the booking"]
```

### Two customers, one seat

```mermaid
sequenceDiagram
    autonumber
    participant A as Customer A's request
    participant D as PostgreSQL
    participant B as Customer B's request

    A->>D: Lock seat 12
    D-->>A: Locked. The seat is free
    B->>D: Lock seat 12
    Note over D,B: B waits for A's transaction
    A->>D: Hold the seat and commit
    D-->>B: Locked. The seat is held by A
    B->>D: Roll back
    Note over B: B gets 409
```

Without the lock, B would read the seat before A commits, see that it's free, and take it too.

### How a hold ends

```mermaid
flowchart LR
    held["Booking pending,<br/>seats held"] -->|"Customer cancels"| cancelled["Booking cancelled,<br/>seats free"]
    held -->|"Time is up,<br/>cleanup runs"| expired["Booking expired,<br/>seats free"]
    held -->|"Time is up, someone<br/>else books a seat"| taken["That seat has a new<br/>owner. Cleanup expires<br/>the old booking"]
    held -->|"Customer pays<br/>(milestone 3)"| sold["Booking confirmed,<br/>seats sold"]
```

## 3. Step 1: Tables

Add two properties to `EventSeat`:

```csharp
public Guid? BookingId { get; set; }
public DateTimeOffset? HoldExpiresAt { get; set; }
```

Add two entities in `Core/Bookings`:

| Entity | Properties |
|---|---|
| `Booking` | `Id`, `UserId`, `EventId`, `IdempotencyKey`, `Status`, `Total`, `ExpiresAt`, `CreatedAt` |
| `BookingSeat` | `BookingId`, `EventSeatId`, `Price` |

The booking statuses are `pending_payment`, `confirmed`, `cancelled` and `expired`. Put them in a `BookingStatus` class, like `EventStatus`. Then add `Bookings` and `BookingSeats` to `AppDbContext`.

`event_seats.booking_id` says who owns the seat **now**. `booking_seats` records what each booking asked for, and never changes.

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Persistence/Configurations/BookingConfiguration.cs</code></summary>

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneSeat.Core.Bookings;
using OneSeat.Core.Events;
using OneSeat.Core.Users;

namespace OneSeat.Infrastructure.Persistence.Configurations;

public class BookingConfiguration : IEntityTypeConfiguration<Booking>
{
    public void Configure(EntityTypeBuilder<Booking> b)
    {
        b.Property(x => x.Total).HasPrecision(10, 2);
        b.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        b.HasIndex(x => new { x.UserId, x.IdempotencyKey }).IsUnique();
        b.HasIndex(x => x.ExpiresAt).HasFilter("status = 'pending_payment'");
        b.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Event>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class BookingSeatConfiguration : IEntityTypeConfiguration<BookingSeat>
{
    public void Configure(EntityTypeBuilder<BookingSeat> b)
    {
        b.HasKey(x => new { x.BookingId, x.EventSeatId });
        b.Property(x => x.Price).HasPrecision(10, 2);
        b.HasOne<Booking>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<EventSeat>().WithMany().HasForeignKey(x => x.EventSeatId).OnDelete(DeleteBehavior.Restrict);
    }
}
```

</details>

In `EventSeatConfiguration`, add the foreign key to `bookings` and a check that makes half-updated seats impossible:

```csharp
b.HasOne<Booking>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
```

```csharp
b.ToTable(t => t.HasCheckConstraint("ck_event_seats_state",
    """
    (status = 'available' AND booking_id IS NULL AND hold_expires_at IS NULL)
    OR (status = 'held' AND booking_id IS NOT NULL AND hold_expires_at IS NOT NULL)
    OR (status = 'sold' AND booking_id IS NOT NULL)
    """));
```

```bash
dotnet ef migrations add AddBookings --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api --output-dir Persistence/Migrations
dotnet ef database update --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api
```

**Check:** the migration has two new tables, two new columns on `event_seats`, one check constraint and a filtered index on `bookings.expires_at`.

## 4. Step 2: Write the test first

This test describes the whole milestone:

```csharp
public async Task Fifty_requests_for_one_seat_give_one_booking()
{
    var (eventId, seatIds) = await api.PublishEventAsync();
    var customer = await api.LogInAsync("customer");

    var responses = await Task.WhenAll(
        Enumerable.Range(0, 50).Select(_ => customer.BookAsync(eventId, [seatIds[0]])));

    Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
    Assert.Equal(49, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
}
```

Put it in a class called `BookingTests`, with `[Fact]` above it. The finished class is in [section 12](#12-tests), but its other tests need code from later steps.

Each request gets its own idempotency key from this helper. With the same key, they would all count as one request.

<details>
<summary>Code: <code>backend/tests/OneSeat.IntegrationTests/BookingData.cs</code></summary>

```csharp
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;

namespace OneSeat.IntegrationTests;

public static class BookingData
{
    public static Task<HttpResponseMessage> BookAsync(
        this HttpClient customer, Guid eventId, Guid[] seatIds, string? key = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/events/{eventId}/bookings")
        {
            Content = JsonContent.Create(new { seatIds })
        };
        request.Headers.Add("Idempotency-Key", key ?? Guid.NewGuid().ToString());
        return customer.SendAsync(request);
    }

    public static async Task<Guid> BookedIdAsync(this Task<HttpResponseMessage> response) =>
        (await (await response).ReadJsonAsync()).GetProperty("id").GetGuid();

    /// <summary>Moves the end of the hold into the past, so tests don't have to wait 5 minutes.</summary>
    public static Task MakeOverdueAsync(this ApiFixture api, Guid bookingId) => api.WithDbAsync(async db =>
    {
        await db.Database.ExecuteSqlAsync(
            $"UPDATE bookings SET expires_at = now() - interval '1 second' WHERE id = {bookingId}");
        await db.Database.ExecuteSqlAsync(
            $"UPDATE event_seats SET hold_expires_at = now() - interval '1 second' WHERE booking_id = {bookingId}");
    });
}
```

</details>

**Check:** the test fails now, because the endpoint doesn't exist.

## 5. Step 3: Hold the seats

### Rules before the transaction

`HoldSeats` in `Core` checks everything that needs no lock:

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Bookings/HoldSeats.cs</code></summary>

```csharp
using OneSeat.Core.Events;

namespace OneSeat.Core.Bookings;

public class HoldSeats(IEventStore events, IBookingStore bookings)
{
    public const int MaxSeats = 6;

    public async Task<HoldResult> ExecuteAsync(
        Guid eventId, Guid userId, string? idempotencyKey, Guid[] seatIds, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey) || idempotencyKey.Length > 100)
            throw new InvalidInputException("Send an Idempotency-Key header with 1 to 100 characters.");
        if (seatIds.Length is < 1 or > MaxSeats || seatIds.Distinct().Count() != seatIds.Length)
            throw new InvalidInputException($"Choose between 1 and {MaxSeats} different seats.");

        var ev = await events.FindAsync(eventId, ct);
        if (ev is null || ev.Status != EventStatus.Published)
            throw new NotFoundException("Event not found.");
        if (ev.StartsAt <= DateTimeOffset.UtcNow)
            throw new ConflictException("This event has already started.");

        return await bookings.HoldAsync(eventId, userId, idempotencyKey, seatIds, ct);
    }
}
```

</details>

`BookingStore` implements this interface. You'll write its methods in this step and the next ones.

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Bookings/IBookingStore.cs</code></summary>

```csharp
namespace OneSeat.Core.Bookings;

public record HoldResult(Guid BookingId, bool IsRepeat);

public record BookedSeat(string Section, string Row, int Number, decimal Price);

public record BookingDetails(
    Guid Id, Guid EventId, string EventTitle, DateTimeOffset StartsAt, string Status, decimal Total,
    DateTimeOffset ExpiresAt, int SecondsLeft, IReadOnlyList<BookedSeat> Seats);

public interface IBookingStore
{
    /// <summary>Holds every seat or none. Throws <see cref="SeatsTakenException"/> when a seat isn't free.</summary>
    Task<HoldResult> HoldAsync(
        Guid eventId, Guid userId, string idempotencyKey, Guid[] seatIds, CancellationToken ct);

    Task<BookingDetails?> FindAsync(Guid bookingId, Guid userId, CancellationToken ct);
    Task<List<BookingDetails>> ListByUserAsync(Guid userId, CancellationToken ct);

    /// <summary>Returns false when the booking is no longer pending.</summary>
    Task<bool> TryCancelAsync(Guid bookingId, CancellationToken ct);

    Task<List<Guid>> ListOverdueAsync(int limit, CancellationToken ct);

    /// <summary>Returns false when the booking was paid, cancelled or extended in the meantime.</summary>
    Task<bool> TryExpireAsync(Guid bookingId, CancellationToken ct);
}
```

</details>

Register `IBookingStore`, `HoldSeats` and later `ExpireBookings` in `AddOneSeat`.

### The transaction

Write `BookingStore.HoldAsync` yourself. This doc gives you the steps and the difficult parts, but not the finished method, because you need to be able to explain every line of it. The SQL for each step is in section 6.1 of [ARCHITECTURE.md](../ARCHITECTURE.md).

| # | Step | If it goes wrong |
|---|---|---|
| 1 | Begin a transaction | |
| 2 | Insert the booking with `ON CONFLICT DO NOTHING` | 0 rows inserted: roll back and return the original booking |
| 3 | Lock the requested seats in ID order | Fewer rows than requested: `400` |
| 4 | Check that every seat is free | Any seat taken: `409` with the IDs of the taken seats |
| 5 | Mark the seats held, with the booking ID and an expiry time | |
| 6 | Copy the seats and prices into `booking_seats` | |
| 7 | Set the booking's total | |
| 8 | Commit | |

EF Core has no LINQ method for `FOR UPDATE`, so write step 3 in SQL:

```csharp
private record LockedSeat(Guid Id, bool CanHold);
```

```csharp
var seats = await db.Database.SqlQuery<LockedSeat>($"""
    SELECT id, (status = 'available' OR (status = 'held' AND hold_expires_at < now())) AS can_hold
    FROM event_seats
    WHERE event_id = {eventId} AND id = ANY({seatIds})
    ORDER BY id
    FOR UPDATE
    """).ToListAsync(ct);
```

Things to know when you write the method:

- **Values are safe.** `SqlQuery` and `ExecuteSqlAsync` turn `{eventId}` into a SQL parameter. Never build SQL with `ExecuteSqlRawAsync` and string interpolation.
- **`ExecuteSqlAsync` returns the number of changed rows.** That's how step 2 recognises a repeated request.
- **Throwing is enough to roll back.** With `await using var tx = ...`, a transaction that wasn't committed is rolled back when the method ends.
- **Don't load the seats before you lock them.** EF Core keeps the first values it loaded, so you would check old data.
- **Use the database's `now()` everywhere.** Mixing it with the server's clock causes errors that are hard to find.

For a taken seat, throw an exception that carries the IDs. Add it to `Errors.cs`:

```csharp
public class SeatsTakenException(IReadOnlyList<Guid> seatIds)
    : ConflictException("One or more of these seats were just taken.")
{
    public IReadOnlyList<Guid> SeatIds { get; } = seatIds;
}
```

`AppExceptionHandler` then adds them to the `409` response as `takenSeatIds`:

<details>
<summary>Code: <code>backend/src/OneSeat.Api/AppExceptionHandler.cs</code></summary>

```csharp
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using OneSeat.Core;

namespace OneSeat.Api;

public class AppExceptionHandler(IProblemDetailsService problems) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext context, Exception exception, CancellationToken ct)
    {
        int? status = exception switch
        {
            InvalidInputException => StatusCodes.Status400BadRequest,
            NotFoundException => StatusCodes.Status404NotFound,
            ConflictException => StatusCodes.Status409Conflict,
            _ => null
        };
        if (status is null)
            return false; // Unknown errors stay a plain 500, so no internal details leak out.

        var details = new ProblemDetails { Status = status, Title = exception.Message };
        if (exception is SeatsTakenException taken)
            details.Extensions["takenSeatIds"] = taken.SeatIds;

        context.Response.StatusCode = status.Value;
        return await problems.TryWriteAsync(new ProblemDetailsContext { HttpContext = context, ProblemDetails = details });
    }
}
```

</details>

**Check:** the test from step 2 passes.

## 6. Step 4: Break it on purpose

A passing test proves nothing until you've seen it fail for the right reason.

1. Delete the line `FOR UPDATE` and run the test. It must fail. In a trial run, 8 of the 50 requests got the same seat.
2. Put the line back and run it again. It must pass.

Now delete only `ORDER BY id`. The tests will probably still pass, because PostgreSQL happens to read the rows in the same order anyway. Put it back all the same. Without it, the order isn't guaranteed, and two customers who want the same two seats could each lock one and wait for the other. PostgreSQL would then end one of the requests with a deadlock error.

**This is a good story for interviews**, so write down what you saw.

## 7. Step 5: Repeated requests

People double-click, and phones resend requests when the connection drops. The `Idempotency-Key` header makes a repeat harmless:

| Situation | Result |
|---|---|
| First request with this key | `201` and a new booking |
| Same key again | `200` and the same booking |
| Same key sent 10 times at once | One booking. The others wait for the first, then return it |
| First request failed with `409` | Nothing was saved, so the key can be used again |

This works because the booking is inserted **before** the seats are locked. Two copies of one request then meet at the unique index on `(user_id, idempotency_key)`, and the second waits there. If the seats came first, the second copy would find them taken by the first and return `409` to a customer whose booking succeeded.

**Check:** ten parallel requests with one key create one booking, and all ten responses contain the same ID.

## 8. Step 6: Read and cancel a booking

### Reading

Every query filters by the logged-in user as well as the booking ID, so someone else's booking gives `404`.

Return `secondsLeft`, calculated by the database. The countdown then doesn't depend on the clock of the customer's computer.

```csharp
private IQueryable<BookingDetails> Details(IQueryable<Booking> source) =>
    from b in source
    join e in db.Events on b.EventId equals e.Id
    select new BookingDetails(
        b.Id, b.EventId, e.Title, e.StartsAt, b.Status, b.Total, b.ExpiresAt,
        b.Status == BookingStatus.PendingPayment && b.ExpiresAt > DateTimeOffset.UtcNow
            ? (int)(b.ExpiresAt - DateTimeOffset.UtcNow).TotalSeconds
            : 0,
        (from bs in db.BookingSeats
         join es in db.EventSeats on bs.EventSeatId equals es.Id
         join s in db.Seats on es.SeatId equals s.Id
         where bs.BookingId == b.Id
         orderby s.Section, s.RowLabel, s.SeatNumber
         select new BookedSeat(s.Section, s.RowLabel, s.SeatNumber, bs.Price)).ToList());
```

### Cancelling

Cancelling and expiring do the same work, so write one private method for both:

| # | Step |
|---|---|
| 1 | Begin, then lock the booking's seats in ID order |
| 2 | Update the booking to `cancelled` or `expired`, but only `WHERE status = 'pending_payment'` |
| 3 | 0 rows changed: roll back and return `false` |
| 4 | Set its seats to `available`, with no booking and no expiry time |
| 5 | Commit |

For expiring, step 2 also needs `AND expires_at < now()`.

**Always lock the seats first, then the booking.** Every method that changes an existing booking must use this order, including the payment code in milestone 3. If one method starts with the booking and another with the seats, they can deadlock.

<details>
<summary>Code: <code>backend/src/OneSeat.Api/Controllers/BookingsController.cs</code></summary>

```csharp
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OneSeat.Api.Auth;
using OneSeat.Core;
using OneSeat.Core.Bookings;
using OneSeat.Core.Users;

namespace OneSeat.Api.Controllers;

public record CreateBookingRequest([Required] Guid[] SeatIds);

[ApiController]
[Route("api/v1")]
[Authorize(Roles = Roles.Customer)]
public class BookingsController(IBookingStore bookings, HoldSeats holdSeats) : ControllerBase
{
    [HttpPost("events/{eventId:guid}/bookings")]
    public async Task<IActionResult> Create(
        Guid eventId,
        CreateBookingRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken ct)
    {
        var result = await holdSeats.ExecuteAsync(eventId, User.UserId(), idempotencyKey, request.SeatIds, ct);
        return StatusCode(
            result.IsRepeat ? StatusCodes.Status200OK : StatusCodes.Status201Created,
            await FindMineAsync(result.BookingId, ct));
    }

    [HttpGet("bookings")]
    public async Task<IActionResult> List(CancellationToken ct) =>
        Ok(await bookings.ListByUserAsync(User.UserId(), ct));

    [HttpGet("bookings/{id:guid}")]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct) => Ok(await FindMineAsync(id, ct));

    [HttpPost("bookings/{id:guid}/cancel")]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken ct)
    {
        await FindMineAsync(id, ct);
        if (!await bookings.TryCancelAsync(id, ct))
            throw new ConflictException("Only a booking that is waiting for payment can be cancelled.");
        return Ok(await FindMineAsync(id, ct));
    }

    private async Task<BookingDetails> FindMineAsync(Guid id, CancellationToken ct) =>
        await bookings.FindAsync(id, User.UserId(), ct) ?? throw new NotFoundException("Booking not found.");
}
```

</details>

**Check:** cancelling frees the seats, and cancelling again gives `409`.

## 9. Step 7: Clean up old holds

An overdue hold already counts as free when someone books, so nothing breaks if this job is late. The job keeps the data tidy and shows customers the right status.

The seat map must use the same rule, so an overdue hold is shown as `available`. In the query from milestone 1, replace `es.Status` with:

```csharp
es.Status == SeatStatus.Held && es.HoldExpiresAt < DateTimeOffset.UtcNow ? SeatStatus.Available : es.Status
```

Inside a query, EF Core turns `DateTimeOffset.UtcNow` into the database's `now()`, so this still uses one clock.

### The worker

Milestones 3 and 4 add more jobs, so put the loop in a base class:

```csharp
namespace OneSeat.Worker.Jobs;

public abstract class RepeatingJob(IServiceScopeFactory scopes, ILogger logger, TimeSpan interval) : BackgroundService
{
    protected ILogger Logger { get; } = logger;

    protected abstract Task RunOnceAsync(IServiceProvider services, CancellationToken ct);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(interval);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await RunOnceAsync(scope.ServiceProvider, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // An exception that escapes from here would stop the whole worker.
                Logger.LogError(ex, "{Job} failed and will run again in {Interval}", GetType().Name, interval);
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
```

The `catch` matters. An exception that escapes from a `BackgroundService` stops the whole worker.

<details>
<summary>Code: <code>backend/src/OneSeat.Worker/Jobs/HoldCleanupJob.cs</code></summary>

```csharp
using OneSeat.Core.Bookings;

namespace OneSeat.Worker.Jobs;

public class HoldCleanupJob(IServiceScopeFactory scopes, ILogger<HoldCleanupJob> logger)
    : RepeatingJob(scopes, logger, TimeSpan.FromSeconds(30))
{
    protected override async Task RunOnceAsync(IServiceProvider services, CancellationToken ct)
    {
        var expired = await services.GetRequiredService<ExpireBookings>().ExecuteAsync(ct);
        if (expired > 0)
            Logger.LogInformation("Expired {Count} bookings", expired);
    }
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Bookings/ExpireBookings.cs</code></summary>

```csharp
namespace OneSeat.Core.Bookings;

public class ExpireBookings(IBookingStore bookings)
{
    public async Task<int> ExecuteAsync(CancellationToken ct)
    {
        var expired = 0;
        foreach (var id in await bookings.ListOverdueAsync(limit: 100, ct))
        {
            if (await bookings.TryExpireAsync(id, ct))
                expired++;
        }
        return expired;
    }
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Worker/Program.cs</code></summary>

```csharp
using OneSeat.Infrastructure;
using OneSeat.Worker.Jobs;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOneSeat(builder.Configuration.GetConnectionString("Default"));
builder.Services.AddHostedService<HoldCleanupJob>();

builder.Build().Run();
```

</details>

EF Core logs every query, which fills the worker's log quickly. In the worker's `appsettings.json`, add this under `LogLevel`:

```json
"Microsoft.EntityFrameworkCore": "Warning"
```

**Check:** hold a seat, then make it overdue in the database. Within 30 seconds, the booking is `expired` and the seat is `available`.

```bash
docker compose exec postgres psql -U oneseat -d oneseat -c "update bookings set expires_at = now() where status = 'pending_payment'" -c "update event_seats set hold_expires_at = now() where status = 'held'"
```

## 10. Step 8: Angular

### On the event page

1. Pass the seats to `<app-seat-map>`, and show the selected seats with their total.
2. **Book** creates a key with `crypto.randomUUID()` and calls `hold`.
3. Reload the seat map every 10 seconds, so it doesn't get old.

| Answer | What the page does |
|---|---|
| `200` or `201` | Opens `/bookings/{id}` |
| `409` with `takenSeatIds` | Removes those seats from the selection, reloads the map and says which seats are gone |
| `401` | Goes to the login page and comes back afterwards |
| No answer | Offers **Try again**, which sends the **same** key |

After any answer from the server, use a new key for the next attempt.

```ts
/** Use one key per attempt. Send the same key again only when the first request got no answer. */
hold(eventId: string, seatIds: string[], idempotencyKey: string): Observable<Booking> {
  return this.http.post<Booking>(
    `/api/v1/events/${eventId}/bookings`,
    { seatIds },
    { headers: { 'Idempotency-Key': idempotencyKey } },
  );
}

get(id: string): Observable<Booking> {
  return this.http.get<Booking>(`/api/v1/bookings/${id}`);
}

cancel(id: string): Observable<Booking> {
  return this.http.post<Booking>(`/api/v1/bookings/${id}/cancel`, null);
}
```

### On the booking page

Show the seats, the total, the countdown and a **Cancel** button. When the countdown ends, load the booking again and show that the hold has ended, with a link back to the event.

<details>
<summary>Code: <code>frontend/src/app/features/bookings/countdown.ts</code></summary>

```ts
import { Component, computed, effect, input, output, signal } from '@angular/core';

@Component({
  selector: 'app-countdown',
  template: `<span role="timer">{{ text() }}</span>`,
})
export class Countdown {
  /** The value from the API. Counting from it means a wrong clock on the user's computer doesn't matter. */
  readonly secondsLeft = input.required<number>();
  readonly finished = output<void>();

  private readonly remaining = signal(0);
  protected readonly text = computed(() => {
    const seconds = this.remaining();
    return `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
  });

  constructor() {
    effect((onCleanup) => {
      const end = Date.now() + this.secondsLeft() * 1000;
      const tick = () => {
        const left = Math.max(0, Math.ceil((end - Date.now()) / 1000));
        this.remaining.set(left);
        if (left === 0) {
          clearInterval(timer);
          this.finished.emit();
        }
      };
      const timer = setInterval(tick, 1000);
      tick();
      onCleanup(() => clearInterval(timer));
    });
  }
}
```

</details>

Also add `/bookings`, a list of the customer's own bookings. Protect all booking pages with `requireRole('customer')`.

**Check:** open the same event in two different browsers with two customers. Book a seat in one, then try the same seat in the other.

## 11. API

| Endpoint | Success | Errors |
|---|---|---|
| `POST /events/{id}/bookings` | 201 new, 200 repeated | 400 bad seats or no key, 404 event, 409 seat taken or event started |
| `GET /bookings` | 200 list, newest first | |
| `GET /bookings/{id}` | 200 | 404 |
| `POST /bookings/{id}/cancel` | 200 | 404, 409 no longer pending |

All of them are for customers only.

Request, with the header `Idempotency-Key: 6b0e6c0e-3c0a-4c55-9d0f-0f6c4b1d2a11`:

```json
{ "seatIds": ["0192f0c1-0000-7000-8000-000000000002", "0192f0c1-0000-7000-8000-000000000003"] }
```

Response:

```json
{
  "id": "0192f0c5-0000-7000-8000-000000000001",
  "eventId": "0192f0c1-0000-7000-8000-000000000001",
  "eventTitle": "Winter Concert",
  "startsAt": "2027-03-01T13:30:00+00:00",
  "status": "pending_payment",
  "total": 1800.00,
  "expiresAt": "2027-01-10T09:05:00+00:00",
  "secondsLeft": 299,
  "seats": [
    { "section": "Front", "row": "A", "number": 1, "price": 900.00 },
    { "section": "Front", "row": "A", "number": 2, "price": 900.00 }
  ]
}
```

When a seat is taken:

```json
{
  "title": "One or more of these seats were just taken.",
  "status": 409,
  "takenSeatIds": ["0192f0c1-0000-7000-8000-000000000002"]
}
```

## 12. Tests

| # | Test | Expected |
|---|---|---|
| 1 | 50 parallel requests for one seat | One `201`, 49 `409` |
| 2 | Parallel requests for the same two seats, half of them in opposite order, 20 times | One `201` each time, and never a `500` |
| 3 | The same key 10 times at once | One `201`, nine `200`, one booking ID |
| 4 | Book a seat whose hold is overdue, without running cleanup | `201`, and the seat map shows it as available |
| 5 | Ask for one taken seat and one free seat | `409` names the taken seat, and the free seat stays free |
| 6 | Cancel twice | `200`, then `409`, and the seats are free |
| 7 | Clean up a booking after someone else took one of its seats | The booking is `expired`, and the other customer keeps the seat |
| 8 | Open or cancel another customer's booking | `404` |
| 9 | Send no seats, 7 seats, a seat twice, a seat of another event, or no key | `400` |

Don't wait 5 minutes in a test. The `MakeOverdueAsync` helper moves the expiry time into the past.

These are the finished tests. They define exactly what `BookingStore` must do:

<details>
<summary>Code: <code>backend/tests/OneSeat.IntegrationTests/BookingTests.cs</code></summary>

```csharp
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OneSeat.Core.Bookings;

namespace OneSeat.IntegrationTests;

[Collection("api")]
public class BookingTests(ApiFixture api)
{
    [Fact]
    public async Task Fifty_requests_for_one_seat_give_one_booking()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var customer = await api.LogInAsync("customer");

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 50).Select(_ => customer.BookAsync(eventId, [seatIds[0]])));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(49, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task Overlapping_seats_in_opposite_order_never_deadlock()
    {
        var (eventId, s) = await api.PublishEventAsync(seats: 40);
        var customer = await api.LogInAsync("customer");

        for (var i = 0; i < 40; i += 2)
        {
            var responses = await Task.WhenAll(Enumerable.Range(0, 6).Select(n =>
                customer.BookAsync(eventId, n % 2 == 0 ? [s[i], s[i + 1]] : [s[i + 1], s[i]])));

            Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
            Assert.Equal(5, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        }
    }

    [Fact]
    public async Task The_same_key_sent_ten_times_at_once_creates_one_booking()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var customer = await api.LogInAsync("customer");

        var responses = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(_ => customer.BookAsync(eventId, [seatIds[0], seatIds[1]], key: "same-key")));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var ids = new HashSet<Guid>();
        foreach (var response in responses)
            ids.Add((await response.ReadJsonAsync()).GetProperty("id").GetGuid());
        Assert.Single(ids);
    }

    [Fact]
    public async Task An_overdue_hold_can_be_taken_before_cleanup_runs()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var first = await api.LogInAsync("customer");
        var second = await api.LogInAsync("customer");
        var firstBooking = await first.BookAsync(eventId, [seatIds[0]]).BookedIdAsync();
        await api.MakeOverdueAsync(firstBooking);

        var map = await (await second.GetAsync($"/api/v1/events/{eventId}/seats")).ReadJsonAsync();
        Assert.All(map.GetProperty("seats").EnumerateArray(), s => Assert.Equal("available", s.GetProperty("status").GetString()));

        var response = await second.BookAsync(eventId, [seatIds[0]]);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Fact]
    public async Task A_conflict_names_the_taken_seats_and_holds_nothing()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var customer = await api.LogInAsync("customer");
        await customer.BookAsync(eventId, [seatIds[0]]).BookedIdAsync();

        var response = await customer.BookAsync(eventId, [seatIds[0], seatIds[1]]);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(seatIds[0], Assert.Single(problem.GetProperty("takenSeatIds").EnumerateArray()).GetGuid());
        Assert.Equal("available", await SeatStatusAsync(seatIds[1]));
        Assert.Equal(1, await api.WithDbAsync(db => db.Bookings.CountAsync(b => b.EventId == eventId)));
    }

    [Fact]
    public async Task Cancelling_frees_the_seats_once()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var customer = await api.LogInAsync("customer");
        var id = await customer.BookAsync(eventId, [seatIds[0], seatIds[1]]).BookedIdAsync();

        var first = await customer.PostAsync($"/api/v1/bookings/{id}/cancel", null);
        var second = await customer.PostAsync($"/api/v1/bookings/{id}/cancel", null);

        Assert.Equal("cancelled", (await first.ReadJsonAsync()).GetProperty("status").GetString());
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("available", await SeatStatusAsync(seatIds[0]));
    }

    [Fact]
    public async Task Cleanup_expires_the_booking_but_leaves_seats_someone_else_took()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var first = await api.LogInAsync("customer");
        var second = await api.LogInAsync("customer");
        var overdue = await first.BookAsync(eventId, [seatIds[0], seatIds[1]]).BookedIdAsync();
        await api.MakeOverdueAsync(overdue);
        var takeover = await second.BookAsync(eventId, [seatIds[0]]).BookedIdAsync();

        using (var scope = api.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<ExpireBookings>().ExecuteAsync(CancellationToken.None);

        var booking = await (await first.GetAsync($"/api/v1/bookings/{overdue}")).ReadJsonAsync();
        Assert.Equal("expired", booking.GetProperty("status").GetString());
        Assert.Equal(2, booking.GetProperty("seats").GetArrayLength());
        Assert.Equal("held", await SeatStatusAsync(seatIds[0]));
        Assert.Equal("available", await SeatStatusAsync(seatIds[1]));
        var live = await (await second.GetAsync($"/api/v1/bookings/{takeover}")).ReadJsonAsync();
        Assert.Equal("pending_payment", live.GetProperty("status").GetString());
        Assert.InRange(live.GetProperty("secondsLeft").GetInt32(), 280, 300);
        Assert.Equal(500m, live.GetProperty("total").GetDecimal());
    }

    [Fact]
    public async Task Someone_elses_booking_looks_like_it_does_not_exist()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var id = await (await api.LogInAsync("customer")).BookAsync(eventId, [seatIds[0]]).BookedIdAsync();
        var other = await api.LogInAsync("customer");

        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/bookings/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/v1/bookings/{id}/cancel", null)).StatusCode);
        Assert.Equal(0, (await (await other.GetAsync("/api/v1/bookings")).ReadJsonAsync()).GetArrayLength());
    }

    [Fact]
    public async Task Bad_seat_lists_are_rejected()
    {
        var (eventId, s) = await api.PublishEventAsync(seats: 8);
        var (_, otherEventSeats) = await api.PublishEventAsync();
        var customer = await api.LogInAsync("customer");

        foreach (var seats in new[] { [], s[..7], [s[0], s[0]], new[] { s[0], otherEventSeats[0] } })
            Assert.Equal(HttpStatusCode.BadRequest, (await customer.BookAsync(eventId, seats)).StatusCode);

        var noKey = await customer.PostAsJsonAsync($"/api/v1/events/{eventId}/bookings", new { seatIds = s[..1] });
        Assert.Equal(HttpStatusCode.BadRequest, noKey.StatusCode);
        Assert.Equal("available", await SeatStatusAsync(s[0]));
    }

    private Task<string> SeatStatusAsync(Guid seatId) =>
        api.WithDbAsync(db => db.EventSeats.Where(s => s.Id == seatId).Select(s => s.Status).SingleAsync());
}
```

</details>

## 13. Done when

- [ ] All nine tests pass on your computer and in CI.
- [ ] You removed `FOR UPDATE`, saw test 1 fail, and put it back.
- [ ] You can draw the "two customers, one seat" diagram from memory.
- [ ] Two browsers can compete for a seat, and the loser gets a clear message.
- [ ] The countdown reaches zero, and the seats become free again.

## 14. Common mistakes

| Problem | Cause | Fix |
|---|---|---|
| Test 1 passes even without the lock | Too few requests at once, or they all use the same key | Send 50, each with its own key |
| The seat check uses old values | The seats were loaded before the lock | Make the lock query the first read of those rows |
| The lock query behaves strangely | LINQ such as `.Where()` was added after `SqlQuery`, which wraps your SQL in a subquery | Call `ToListAsync` directly |
| `ck_event_seats_state` is violated | A status starts with a capital letter, or only some columns were updated | Use the constants, and change `status`, `booking_id` and `hold_expires_at` together |
| The worker says `ConnectionStrings:Default is missing` | User secrets load only in the Development environment | Start it with `dotnet run`, which uses `launchSettings.json` |
| The worker stops after one database error | The exception escaped from the job | Catch it inside the loop |

## 15. Questions to be ready for

- **Why lock rows instead of using a version number?** With many people after the same seats, most version checks would fail and need a retry. With a lock, each request waits a few milliseconds and gets a clear answer.
- **Why not a single `UPDATE ... WHERE status = 'available'`?** For one seat, that works. For several, you don't control the order in which it locks rows, and you can't tell the customer which seats were taken.
- **Why not Redis?** The seats are in PostgreSQL. A lock somewhere else can expire or disappear while the transaction is still running.
- **Does the lock slow everyone down?** No. Only requests for the same seats wait for each other.
- **What if the API crashes in the middle?** The connection drops, PostgreSQL rolls back, and the seats stay free.
- **Why is there a cleanup job if expiry is checked during booking?** Correctness must not depend on a job running on time. The job only tidies up.

## 16. Update ARCHITECTURE.md

- Add `GET /bookings` to the API table.
- In its list of tests, note that test 2 can't prove that `ORDER BY` is needed.

Next: [Milestone 3: Payment](./MILESTONE-3-PAYMENT.md)
