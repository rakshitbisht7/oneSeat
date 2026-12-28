# Milestone 3: Payment

When this milestone is done, customers can pay with Razorpay in test mode and get tickets with QR codes. A payment that arrives too late is refunded automatically, and the app runs on a public HTTPS address.

**The project is ready for your resume after this milestone.** Milestones 4 and 5 make it stronger.

Before you start, all tests of [milestone 2](./MILESTONE-2-BOOKING.md) must pass.

## Contents

1. [Scope](#1-scope)
2. [Flow](#2-flow)
3. [Step 1: Tables](#3-step-1-tables)
4. [Step 2: A payment gateway with a fake version](#4-step-2-a-payment-gateway-with-a-fake-version)
5. [Step 3: Start a payment](#5-step-3-start-a-payment)
6. [Step 4: The webhook](#6-step-4-the-webhook)
7. [Step 5: Tickets](#7-step-5-tickets)
8. [Step 6: Refunds](#8-step-6-refunds)
9. [Step 7: Integration tests](#9-step-7-integration-tests)
10. [Step 8: Try it by hand](#10-step-8-try-it-by-hand)
11. [Step 9: Angular](#11-step-9-angular)
12. [Step 10: Razorpay test mode](#12-step-10-razorpay-test-mode)
13. [Step 11: Limit login attempts](#13-step-11-limit-login-attempts)
14. [Step 12: Deploy](#14-step-12-deploy)
15. [API](#15-api)
16. [Done when](#16-done-when)
17. [Common mistakes](#17-common-mistakes)
18. [Questions to be ready for](#18-questions-to-be-ready-for)
19. [Update ARCHITECTURE.md](#19-update-architecturemd)

## 1. Scope

| In this milestone | Not yet |
|---|---|
| Pay in INR through Razorpay test mode | Real money |
| Extend the hold to 10 minutes, once, when payment starts | |
| Confirm bookings from Razorpay's webhook | Find payments whose webhook never arrives |
| One QR ticket per seat, shown in the app | Tickets by email |
| Refund payments that arrive too late | Refund a confirmed booking |
| First deployment with HTTPS | Kafka, load test |

## 2. Flow

### Paying

```mermaid
sequenceDiagram
    autonumber
    participant W as Angular app
    participant A as API
    participant D as PostgreSQL
    participant R as Razorpay

    W->>A: POST /bookings/{id}/payment
    A->>R: Create an order
    R-->>A: Order ID
    A->>D: Save the payment, extend the hold to 10 minutes
    A-->>W: Order ID, public key, seconds left
    W->>R: Customer pays in the Checkout window
    R-->>W: "Success" (only a hint)
    R->>A: Signed webhook: payment.captured
    A->>D: Confirm the booking, or mark the payment for refund
    A-->>R: 200
    loop Every 2 seconds
        W->>A: GET /bookings/{id}
    end
    A-->>W: confirmed
```

### What the webhook decides

```mermaid
flowchart TD
    hook["Webhook arrives"] --> signature{"Signature valid?"}
    signature -->|"No"| bad["400, save nothing"]
    signature -->|"Yes"| event{"Event ID<br/>seen before?"}
    event -->|"Yes"| ok["200, do nothing"]
    event -->|"No"| order{"Order known?"}
    order -->|"No"| unknown["200, log an error"]
    order -->|"Yes"| lock["Lock the seats,<br/>then the booking"]
    lock --> created{"Payment still<br/>in created?"}
    created -->|"No"| ok
    created -->|"Yes"| owns{"Booking pending, owns all<br/>its seats, amount correct?"}
    owns -->|"Yes"| confirm["Seats sold,<br/>booking confirmed,<br/>tickets created"]
    owns -->|"No"| refund["Payment refund_pending,<br/>remaining seats freed"]
```

The API answers `200` in every case except a bad signature. Any other answer tells Razorpay to send the event again.

## 3. Step 1: Tables

| Entity | Folder in Core | Properties besides `Id` |
|---|---|---|
| `Payment` | `Payments/` | `BookingId`, `OrderId`, `PaymentId`, `RefundId`, `Amount`, `Status`, `CreatedAt` |
| `WebhookEvent` | `Payments/` | `ProviderEventId` (the primary key), `Type`, `CreatedAt` |
| `Ticket` | `Tickets/` | `BookingId`, `EventSeatId`, `Code` |

The payment statuses are `created`, `captured`, `refund_pending` and `refunded`. `PaymentId` and `RefundId` are empty until Razorpay sends them.

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Payments/Payment.cs</code></summary>

```csharp
namespace OneSeat.Core.Payments;

public class Payment
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid BookingId { get; set; }
    public required string OrderId { get; set; }
    public string? PaymentId { get; set; }
    public string? RefundId { get; set; }
    public decimal Amount { get; set; }
    public string Status { get; set; } = PaymentStatus.Created;
    public DateTimeOffset CreatedAt { get; set; }
}

public static class PaymentStatus
{
    public const string Created = "created";
    public const string Captured = "captured";
    public const string RefundPending = "refund_pending";
    public const string Refunded = "refunded";
}
```

</details>

Add `Payments`, `WebhookEvents` and `Tickets` to `AppDbContext`.

A ticket code must be impossible to guess, so use 128 random bits:

```csharp
public string Code { get; set; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
```

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Persistence/Configurations/PaymentConfiguration.cs</code></summary>

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneSeat.Core.Bookings;
using OneSeat.Core.Events;
using OneSeat.Core.Payments;
using OneSeat.Core.Tickets;

namespace OneSeat.Infrastructure.Persistence.Configurations;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> b)
    {
        b.Property(x => x.Amount).HasPrecision(10, 2);
        b.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        b.HasIndex(x => x.BookingId).IsUnique();
        b.HasIndex(x => x.OrderId).IsUnique();
        b.HasIndex(x => x.PaymentId).IsUnique();
        b.HasIndex(x => x.Status).HasFilter("status IN ('created', 'refund_pending')");
        b.HasOne<Booking>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
    }
}

public class WebhookEventConfiguration : IEntityTypeConfiguration<WebhookEvent>
{
    public void Configure(EntityTypeBuilder<WebhookEvent> b)
    {
        b.HasKey(x => x.ProviderEventId);
        b.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
    }
}

public class TicketConfiguration : IEntityTypeConfiguration<Ticket>
{
    public void Configure(EntityTypeBuilder<Ticket> b)
    {
        b.HasIndex(x => x.EventSeatId).IsUnique();
        b.HasIndex(x => x.Code).IsUnique();
        b.HasOne<Booking>().WithMany().HasForeignKey(x => x.BookingId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<EventSeat>().WithMany().HasForeignKey(x => x.EventSeatId).OnDelete(DeleteBehavior.Restrict);
    }
}
```

</details>

```bash
dotnet ef migrations add AddPayments --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api --output-dir Persistence/Migrations
dotnet ef database update --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api
```

**Check:** `payments` has three unique indexes, and `tickets.event_seat_id` is unique. That index is the last line of defence against selling a seat twice.

## 4. Step 2: A payment gateway with a fake version

`Core` describes what it needs. `Infrastructure` has two versions: a fake one for tests and local work, and the real one. Create both now. You'll switch to the real one in [step 10](#12-step-10-razorpay-test-mode).

```bash
dotnet add backend/src/OneSeat.Infrastructure package Microsoft.Extensions.Http --version "10.*"
```

```csharp
namespace OneSeat.Core.Payments;

public interface IPaymentGateway
{
    /// <summary>The public key ID that Checkout needs in the browser. This is not the secret.</summary>
    string KeyId { get; }

    Task<string> CreateOrderAsync(string receipt, decimal amount, CancellationToken ct);

    /// <summary>Refunds the whole payment. Repeating the call with the same key never refunds twice.</summary>
    Task<string> RefundAsync(string paymentId, string idempotencyKey, CancellationToken ct);
}
```

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Payments/FakePaymentGateway.cs</code></summary>

```csharp
using OneSeat.Core.Payments;

namespace OneSeat.Infrastructure.Payments;

public class FakePaymentGateway : IPaymentGateway
{
    public string KeyId => "fake";

    public Task<string> CreateOrderAsync(string receipt, decimal amount, CancellationToken ct) =>
        Task.FromResult($"order_fake_{receipt}");

    public Task<string> RefundAsync(string paymentId, string idempotencyKey, CancellationToken ct) =>
        Task.FromResult($"rfnd_fake_{idempotencyKey}");
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Payments/RazorpayGateway.cs</code></summary>

```csharp
using System.Net.Http.Json;
using System.Text.Json;
using OneSeat.Core;
using OneSeat.Core.Payments;

namespace OneSeat.Infrastructure.Payments;

public record RazorpayKeys(string KeyId, string KeySecret);

public class RazorpayGateway(HttpClient http, RazorpayKeys keys) : IPaymentGateway
{
    public string KeyId => keys.KeyId;

    public async Task<string> CreateOrderAsync(string receipt, decimal amount, CancellationToken ct)
    {
        var order = new { amount = Money.ToPaise(amount), currency = "INR", receipt };
        using var response = await http.PostAsJsonAsync("orders", order, ct);
        return (await ReadAsync(response, ct)).GetProperty("id").GetString()!;
    }

    public async Task<string> RefundAsync(string paymentId, string idempotencyKey, CancellationToken ct)
    {
        // Leaving out the amount refunds everything that was captured, even if it differs from our total.
        using var request = new HttpRequestMessage(HttpMethod.Post, $"payments/{paymentId}/refund")
        {
            Content = JsonContent.Create(new { speed = "normal" })
        };
        request.Headers.Add("X-Refund-Idempotency", idempotencyKey);
        using var response = await http.SendAsync(request, ct);
        return (await ReadAsync(response, ct)).GetProperty("id").GetString()!;
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"Razorpay answered {(int)response.StatusCode}: {body}", null, response.StatusCode);
        return JsonDocument.Parse(body).RootElement;
    }
}
```

</details>

Razorpay counts in paise, so ₹500.50 is sent as `50050`:

```csharp
namespace OneSeat.Core;

public static class Money
{
    public static long ToPaise(decimal rupees) => decimal.ToInt64(rupees * 100);

    public static decimal FromPaise(long paise) => paise / 100m;
}
```

A setting chooses the version. Add this method to `DependencyInjection.cs`, and call `builder.Services.AddPayments(builder.Configuration)` in both the API and the worker:

```csharp
public static IServiceCollection AddPayments(this IServiceCollection services, IConfiguration config)
{
    if (config["Payments:Provider"] == "Fake")
        return services.AddSingleton<IPaymentGateway, FakePaymentGateway>();

    var keys = new RazorpayKeys(Required("Razorpay:KeyId"), Required("Razorpay:KeySecret"));
    services.AddSingleton(keys);
    services.AddHttpClient<IPaymentGateway, RazorpayGateway>(http =>
    {
        http.BaseAddress = new Uri("https://api.razorpay.com/v1/");
        http.Timeout = TimeSpan.FromSeconds(10);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($"{keys.KeyId}:{keys.KeySecret}")));
    });
    return services;

    string Required(string name) => config[name] is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"{name} is missing.");
}
```

For now, use the fake. The API and the worker share these settings:

```bash
dotnet user-secrets set "Payments:Provider" "Fake" --project backend/src/OneSeat.Api
dotnet user-secrets set "Razorpay:WebhookSecret" "YOUR_WEBHOOK_SECRET" --project backend/src/OneSeat.Api
```

Make up a long random webhook secret. You'll enter the same value at Razorpay later.

## 5. Step 3: Start a payment

| # | Step | If it goes wrong |
|---|---|---|
| 1 | Load the booking. If it already has an order, return that order | Not pending, or no time left: `409` |
| 2 | Create an order at Razorpay, **outside** any transaction | |
| 3 | Begin, lock the seats in ID order, then the booking | |
| 4 | Check again: pending, time left, and it still owns all its seats | Return `false` |
| 5 | Insert the payment with `ON CONFLICT (booking_id) DO NOTHING` | |
| 6 | If a row was inserted, set both expiry times to 10 minutes from now | |
| 7 | Commit | |
| 8 | Load the booking again and return its order | |

Steps 1, 2 and 8 are the use case:

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Payments/StartPayment.cs</code></summary>

```csharp
using OneSeat.Core.Bookings;

namespace OneSeat.Core.Payments;

public record PaymentDetails(string OrderId, string KeyId, long Amount, string Currency, int SecondsLeft);

public class StartPayment(IPaymentStore payments, IPaymentGateway gateway)
{
    public async Task<PaymentDetails> ExecuteAsync(Guid bookingId, Guid userId, CancellationToken ct)
    {
        var booking = await FindOpenAsync(bookingId, userId, ct);
        if (booking.OrderId is null)
        {
            // Razorpay needs a unique receipt for every order, so use the new payment's ID, not the booking's.
            var payment = new Payment { BookingId = bookingId, OrderId = "", Amount = booking.Total };
            payment.OrderId = await gateway.CreateOrderAsync(receipt: payment.Id.ToString(), booking.Total, ct);
            await payments.TryStartAsync(payment, ct);

            // Read again: a second click may have saved its order first, and the hold is longer now.
            booking = await FindOpenAsync(bookingId, userId, ct);
        }

        return new PaymentDetails(
            booking.OrderId ?? throw HoldEnded(), gateway.KeyId, Money.ToPaise(booking.Total), "INR", booking.SecondsLeft);
    }

    private async Task<PayableBooking> FindOpenAsync(Guid bookingId, Guid userId, CancellationToken ct)
    {
        var booking = await payments.FindPayableAsync(bookingId, userId, ct)
            ?? throw new NotFoundException("Booking not found.");
        return booking is { Status: BookingStatus.PendingPayment, SecondsLeft: > 0 } ? booking : throw HoldEnded();
    }

    private static ConflictException HoldEnded() => new("This booking can no longer be paid for.");
}
```

</details>

This is the store interface for the whole milestone:

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Payments/IPaymentStore.cs</code></summary>

```csharp
namespace OneSeat.Core.Payments;

public record CapturedPayment(string OrderId, string PaymentId, decimal Amount);

public record PayableBooking(string Status, decimal Total, int SecondsLeft, string? OrderId);

public interface IPaymentStore
{
    Task<PayableBooking?> FindPayableAsync(Guid bookingId, Guid userId, CancellationToken ct);

    /// <summary>
    /// Saves the payment and extends the hold to 10 minutes, unless this booking already has a payment.
    /// Returns false when the hold has ended.
    /// </summary>
    Task<bool> TryStartAsync(Payment payment, CancellationToken ct);

    Task<PaymentOutcome> ConfirmAsync(CapturedPayment captured, string? webhookEventId, CancellationToken ct);

    Task<List<Payment>> ListRefundsDueAsync(int limit, CancellationToken ct);
    Task MarkRefundedAsync(Guid id, string refundId, CancellationToken ct);
}
```

</details>

It uses this list of outcomes, which step 4 explains. Put it in `PaymentRules.cs`:

```csharp
public enum PaymentOutcome
{
    Confirmed,
    RefundNeeded,
    AlreadyHandled,
    SecondPayment,
    UnknownOrder,
    DuplicateEvent
}
```

Register `IPaymentStore`, `ITicketStore`, `StartPayment` and `RefundPayments` in `AddOneSeat` as you build them.

Write steps 3 to 7 yourself, as `PaymentStore.TryStartAsync`. Use these two helpers for the locks:

```csharp
using Microsoft.EntityFrameworkCore;
using OneSeat.Core.Bookings;

namespace OneSeat.Infrastructure.Persistence;

/// <summary>Always lock the seats first, then the booking. Mixing the order can deadlock.</summary>
internal static class RowLocks
{
    public static Task<List<Guid>> LockSeatsAsync(this AppDbContext db, Guid bookingId, CancellationToken ct) =>
        db.Database.SqlQuery<Guid>(
            $"SELECT id FROM event_seats WHERE booking_id = {bookingId} ORDER BY id FOR UPDATE").ToListAsync(ct);

    public static async Task<Booking> LockBookingAsync(this AppDbContext db, Guid bookingId, CancellationToken ct) =>
        (await db.Bookings.FromSql($"SELECT * FROM bookings WHERE id = {bookingId} FOR UPDATE").ToListAsync(ct)).Single();
}
```

Why it works like this:

- **Razorpay is never called inside a transaction.** A slow network call would keep the seats locked for everyone.
- **Everything is checked again after locking,** because the hold can end while Razorpay is answering.
- **Clicking Pay twice is safe.** Both requests may create an order at Razorpay, but only one is saved, and both clicks return that one. Nobody ever pays the other order.
- **The hold is extended only once,** because only the first insert changes the expiry time. Otherwise a customer could keep seats forever by clicking Pay.
- **The receipt is the new payment's ID.** Razorpay wants a different receipt for every order, so the booking ID wouldn't work for a second attempt.

## 6. Step 4: The webhook

### Check the signature

Razorpay signs the exact bytes of the body, so read them before anything parses the JSON.

```csharp
using System.Security.Cryptography;
using System.Text;

namespace OneSeat.Api.Webhooks;

public static class RazorpaySignature
{
    public static bool IsValid(byte[] body, string? signature, string secret)
    {
        if (string.IsNullOrEmpty(signature))
            return false;

        var expected = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body));
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(signature));
    }
}
```

<details>
<summary>Code: <code>backend/src/OneSeat.Api/Webhooks/RazorpayWebhookController.cs</code></summary>

```csharp
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using OneSeat.Core;
using OneSeat.Core.Payments;

namespace OneSeat.Api.Webhooks;

public record WebhookSecret(string Value);

[ApiController]
[Route("api/v1/webhooks/razorpay")]
public class RazorpayWebhookController(
    IPaymentStore payments, WebhookSecret secret, ILogger<RazorpayWebhookController> logger) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Receive(CancellationToken ct)
    {
        // The signature covers the exact bytes, so read the body before anything parses it.
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, ct);
        var body = buffer.ToArray();

        if (!RazorpaySignature.IsValid(body, Request.Headers["X-Razorpay-Signature"], secret.Value))
            return Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid signature.");

        using var json = JsonDocument.Parse(body);
        if (json.RootElement.GetProperty("event").GetString() != "payment.captured")
            return Ok();

        var entity = json.RootElement.GetProperty("payload").GetProperty("payment").GetProperty("entity");
        var captured = new CapturedPayment(
            entity.GetProperty("order_id").GetString() ?? "",
            entity.GetProperty("id").GetString()!,
            Money.FromPaise(entity.GetProperty("amount").GetInt64()));

        var eventId = Request.Headers["X-Razorpay-Event-Id"].FirstOrDefault();
        var outcome = await payments.ConfirmAsync(captured, eventId, ct);

        var level = outcome is PaymentOutcome.SecondPayment or PaymentOutcome.UnknownOrder ? LogLevel.Error : LogLevel.Information;
        logger.Log(level, "Payment {PaymentId} for order {OrderId}: {Outcome}", captured.PaymentId, captured.OrderId, outcome);
        return Ok();
    }
}
```

</details>

Register the secret in the API's `Program.cs`, and refuse to start without it. An empty secret would let anyone create a valid signature.

```csharp
builder.Services.AddSingleton(new WebhookSecret(builder.Configuration["Razorpay:WebhookSecret"] is { Length: > 0 } secret
    ? secret
    : throw new InvalidOperationException("Razorpay:WebhookSecret is missing.")));
```

### Decide what the payment means

Put the decision in `Core`, in a method without any database code. Then you can test every case in milliseconds.

| # | Situation | Outcome | What changes |
|---|---|---|---|
| 1 | This event ID was saved before | `DuplicateEvent` | Nothing |
| 2 | No payment has this order ID | `UnknownOrder` | Only the event ID is saved. Log an error |
| 3 | The payment isn't `created` any more, same payment ID | `AlreadyHandled` | Nothing |
| 4 | The payment isn't `created` any more, different payment ID | `SecondPayment` | Nothing. Log an error, and refund it in the Razorpay dashboard |
| 5 | Booking pending, owns all its seats, and the amount matches | `Confirmed` | Seats `sold`, booking `confirmed`, payment `captured`, one ticket per seat |
| 6 | Anything else | `RefundNeeded` | Payment `refund_pending`. If the booking was pending, it becomes `expired` and its remaining seats are freed |

Razorpay says an order can be paid only once, so row 4 should never happen. Handle it anyway, because it's someone's money.

Write a static class `PaymentRules` with this method. It covers rows 3 to 6:

```csharp
public static PaymentOutcome Decide(
    Payment payment, Booking booking, int seatsOwned, int seatsListed, CapturedPayment captured)
```

Start with its tests:

<details>
<summary>Code: <code>backend/tests/OneSeat.UnitTests/PaymentRulesTests.cs</code></summary>

```csharp
using OneSeat.Core.Bookings;
using OneSeat.Core.Payments;

namespace OneSeat.UnitTests;

public class PaymentRulesTests
{
    [Theory]
    // payment status, booking status, seats owned, amount, payment ID, expected
    [InlineData("created", "pending_payment", 2, 1000, "pay_1", PaymentOutcome.Confirmed)]
    [InlineData("created", "pending_payment", 1, 1000, "pay_1", PaymentOutcome.RefundNeeded)]
    [InlineData("created", "pending_payment", 0, 1000, "pay_1", PaymentOutcome.RefundNeeded)]
    [InlineData("created", "pending_payment", 2, 999, "pay_1", PaymentOutcome.RefundNeeded)]
    [InlineData("created", "expired", 0, 1000, "pay_1", PaymentOutcome.RefundNeeded)]
    [InlineData("created", "cancelled", 0, 1000, "pay_1", PaymentOutcome.RefundNeeded)]
    [InlineData("captured", "confirmed", 2, 1000, "pay_1", PaymentOutcome.AlreadyHandled)]
    [InlineData("refund_pending", "expired", 0, 1000, "pay_1", PaymentOutcome.AlreadyHandled)]
    [InlineData("refunded", "expired", 0, 1000, "pay_1", PaymentOutcome.AlreadyHandled)]
    [InlineData("captured", "confirmed", 2, 1000, "pay_2", PaymentOutcome.SecondPayment)]
    public void Outcome_depends_on_the_payment_booking_seats_and_amount(
        string paymentStatus, string bookingStatus, int seatsOwned, int amount, string paymentId, PaymentOutcome expected)
    {
        var payment = new Payment
        {
            OrderId = "order_1", Amount = 1000m, Status = paymentStatus,
            PaymentId = paymentStatus == PaymentStatus.Created ? null : "pay_1"
        };
        var booking = new Booking { IdempotencyKey = "k", Status = bookingStatus };

        var outcome = PaymentRules.Decide(
            payment, booking, seatsOwned, seatsListed: 2, new CapturedPayment("order_1", paymentId, amount));

        Assert.Equal(expected, outcome);
    }
}
```

</details>

### Save the result

Write `PaymentStore.ConfirmAsync` yourself. It returns one of the outcomes above:

| # | Step |
|---|---|
| 1 | Begin a transaction |
| 2 | Insert the event ID with `ON CONFLICT DO NOTHING`. 0 rows: return `DuplicateEvent` |
| 3 | Find the booking by order ID. None: commit, and return `UnknownOrder` |
| 4 | Lock the seats, then the booking |
| 5 | Load the payment, and count the seats in `booking_seats` |
| 6 | Call `PaymentRules.Decide` |
| 7 | Save the changes for that outcome |
| 8 | Commit |

- **The event ID is saved in the same transaction as the work.** If the API crashes halfway, both are rolled back, and Razorpay's next attempt is handled normally.
- **A late payment can still succeed.** If the time is up but nobody took the seats and cleanup hasn't run, the booking still owns them, so row 5 applies.

## 7. Step 5: Tickets

```bash
dotnet add backend/src/OneSeat.Infrastructure package QRCoder
```

```csharp
using QRCoder;

namespace OneSeat.Infrastructure.Tickets;

public static class QrCode
{
    public static byte[] Png(string text) =>
        PngByteQRCodeHelper.GetQRCode(text, QRCodeGenerator.ECCLevel.Q, 8);
}
```

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Tickets/ITicketStore.cs</code></summary>

```csharp
namespace OneSeat.Core.Tickets;

public record TicketDetails(string Section, string Row, int Number, string Code);

public interface ITicketStore
{
    Task<List<TicketDetails>> ListAsync(Guid bookingId, CancellationToken ct);
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Persistence/TicketStore.cs</code></summary>

```csharp
using Microsoft.EntityFrameworkCore;
using OneSeat.Core.Tickets;

namespace OneSeat.Infrastructure.Persistence;

public class TicketStore(AppDbContext db) : ITicketStore
{
    public Task<List<TicketDetails>> ListAsync(Guid bookingId, CancellationToken ct) =>
        (from t in db.Tickets
         join es in db.EventSeats on t.EventSeatId equals es.Id
         join s in db.Seats on es.SeatId equals s.Id
         where t.BookingId == bookingId
         orderby s.Section, s.RowLabel, s.SeatNumber
         select new TicketDetails(s.Section, s.RowLabel, s.SeatNumber, t.Code)).ToListAsync(ct);
}
```

</details>

`GET /bookings/{id}/tickets` returns the seat, the code and the QR image. The image is a data URL, so Angular can put it straight into `<img [src]>`.

<details>
<summary>Code: <code>backend/src/OneSeat.Api/Controllers/PaymentsController.cs</code></summary>

```csharp
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OneSeat.Api.Auth;
using OneSeat.Core;
using OneSeat.Core.Bookings;
using OneSeat.Core.Payments;
using OneSeat.Core.Tickets;
using OneSeat.Core.Users;
using OneSeat.Infrastructure.Tickets;

namespace OneSeat.Api.Controllers;

[ApiController]
[Route("api/v1/bookings/{id:guid}")]
[Authorize(Roles = Roles.Customer)]
public class PaymentsController(StartPayment startPayment, IBookingStore bookings, ITicketStore tickets) : ControllerBase
{
    [HttpPost("payment")]
    public async Task<IActionResult> Start(Guid id, CancellationToken ct) =>
        Ok(await startPayment.ExecuteAsync(id, User.UserId(), ct));

    [HttpGet("tickets")]
    public async Task<IActionResult> Tickets(Guid id, CancellationToken ct)
    {
        if (await bookings.FindAsync(id, User.UserId(), ct) is null)
            throw new NotFoundException("Booking not found.");

        return Ok((await tickets.ListAsync(id, ct)).Select(t => new
        {
            t.Section, t.Row, t.Number, t.Code,
            QrCode = "data:image/png;base64," + Convert.ToBase64String(QrCode.Png(t.Code))
        }));
    }
}
```

</details>

## 8. Step 6: Refunds

The webhook only marks a payment as `refund_pending`. The worker then sends the refund, so a slow answer from Razorpay can't delay the webhook.

```csharp
namespace OneSeat.Core.Payments;

public class RefundPayments(IPaymentStore payments, IPaymentGateway gateway)
{
    public async Task<(int Refunded, List<PaymentFailure> Failures)> ExecuteAsync(CancellationToken ct)
    {
        var refunded = 0;
        var failures = new List<PaymentFailure>();

        foreach (var payment in await payments.ListRefundsDueAsync(limit: 50, ct))
        {
            try
            {
                var refundId = await gateway.RefundAsync(payment.PaymentId!, payment.Id.ToString(), ct);
                await payments.MarkRefundedAsync(payment.Id, refundId, ct);
                refunded++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failures.Add(new PaymentFailure(payment.Id, ex)); // One bad refund must not block the others.
            }
        }
        return (refunded, failures);
    }
}
```

`PaymentFailure` is a small record: `public record PaymentFailure(Guid Id, Exception Error);`.

- **The idempotency key is the payment row's ID.** If the worker crashes after the refund but before saving it, the next run sends the same key, and Razorpay doesn't refund twice.
- **The request contains no amount.** Razorpay then refunds everything it captured, even if that isn't what you expected.
- **Each refund has its own `try`.** One failing refund must not block the others.
- **`MarkRefundedAsync` changes only rows that are still `refund_pending`,** with the check inside the `UPDATE`, as in milestone 1.

<details>
<summary>Code: <code>backend/src/OneSeat.Worker/Jobs/RefundJob.cs</code></summary>

```csharp
using OneSeat.Core.Payments;

namespace OneSeat.Worker.Jobs;

public class RefundJob(IServiceScopeFactory scopes, ILogger<RefundJob> logger)
    : RepeatingJob(scopes, logger, TimeSpan.FromSeconds(30))
{
    protected override async Task RunOnceAsync(IServiceProvider services, CancellationToken ct)
    {
        var (refunded, failures) = await services.GetRequiredService<RefundPayments>().ExecuteAsync(ct);
        if (refunded > 0)
            Logger.LogInformation("Refunded {Count} payments", refunded);
        foreach (var failure in failures)
            Logger.LogError(failure.Error, "Refund for payment {Id} failed and will be tried again", failure.Id);
    }
}
```

</details>

Add `builder.Services.AddHostedService<RefundJob>();` to the worker.

## 9. Step 7: Integration tests

Add these settings to `ApiFixture`. The last one is for [step 11](#13-step-11-limit-login-attempts), because the tests log in far more often than a person would.

```csharp
public const string WebhookSecret = "test-webhook-secret";
```

```csharp
builder.UseSetting("Payments:Provider", "Fake");
builder.UseSetting("Razorpay:WebhookSecret", WebhookSecret);
builder.UseSetting("RateLimits:AuthPerMinute", "10000");
```

This helper signs a webhook the way Razorpay does:

<details>
<summary>Code: <code>backend/tests/OneSeat.IntegrationTests/PaymentData.cs</code></summary>

```csharp
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OneSeat.IntegrationTests;

public static class PaymentData
{
    public static async Task<string> StartPaymentAsync(this HttpClient customer, Guid bookingId) =>
        (await (await customer.PostAsync($"/api/v1/bookings/{bookingId}/payment", null)).ReadJsonAsync())
        .GetProperty("orderId").GetString()!;

    public static Task<HttpResponseMessage> SendCapturedAsync(
        this ApiFixture api, string orderId, decimal rupees, string paymentId, string? eventId = null, string? signature = null)
    {
        var body = JsonSerializer.Serialize(new
        {
            @event = "payment.captured",
            payload = new { payment = new { entity = new { id = paymentId, order_id = orderId, amount = (long)(rupees * 100), status = "captured" } } }
        });
        signature ??= Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes(ApiFixture.WebhookSecret), Encoding.UTF8.GetBytes(body)));

        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/webhooks/razorpay")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("X-Razorpay-Signature", signature);
        request.Headers.Add("X-Razorpay-Event-Id", eventId ?? Guid.NewGuid().ToString());
        return api.CreateClient().SendAsync(request);
    }
}
```

</details>

| # | Test | Expected |
|---|---|---|
| 1 | Pay for 2 seats | Booking `confirmed`, seats `sold`, 2 different tickets |
| 2 | The same webhook 10 times at once, then 10 more with new event IDs | 2 tickets in total |
| 3 | A wrong signature | `400`, and the event ID isn't saved |
| 4 | Someone else took a seat before the payment arrived | `refund_pending`, and the other booking is untouched |
| 5 | Run the refund job, send the webhook again, run the job again | `refunded` once |
| 6 | The time is up, but nobody took the seats | `confirmed` |
| 7 | Pay for a cancelled booking | `refund_pending`, and the booking stays `cancelled` |
| 8 | Pay the wrong amount | `refund_pending`, and the seats are free |
| 9 | Click Pay 5 times at once | One order, and the hold is extended once |
| 10 | Click Pay after the hold ended | `409` |
| 11 | Pay for, or open the tickets of, someone else's booking | `404` |

Test 2 uses new event IDs on purpose. They prove that the payment status protects you too, not only the saved event IDs.

These are the finished tests:

<details>
<summary>Code: <code>backend/tests/OneSeat.IntegrationTests/PaymentTests.cs</code></summary>

```csharp
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OneSeat.Core.Payments;

namespace OneSeat.IntegrationTests;

[Collection("api")]
public class PaymentTests(ApiFixture api)
{
    [Fact]
    public async Task Paying_sells_the_seats_and_creates_one_ticket_each()
    {
        var (customer, bookingId, seatIds, orderId) = await BookAndStartAsync();

        Assert.Equal(HttpStatusCode.OK, (await api.SendCapturedAsync(orderId, 1000m, NewPaymentId())).StatusCode);

        Assert.Equal("confirmed", await BookingStatusAsync(customer, bookingId));
        Assert.Equal(2, await api.WithDbAsync(db => db.EventSeats.CountAsync(s => seatIds.Contains(s.Id) && s.Status == "sold")));
        var tickets = await (await customer.GetAsync($"/api/v1/bookings/{bookingId}/tickets")).ReadJsonAsync();
        Assert.Equal(2, tickets.GetArrayLength());
        Assert.StartsWith("data:image/png;base64,iVBOR", tickets[0].GetProperty("qrCode").GetString());
        Assert.NotEqual(tickets[0].GetProperty("code").GetString(), tickets[1].GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_same_webhook_ten_times_at_once_creates_one_set_of_tickets()
    {
        var (_, bookingId, _, orderId) = await BookAndStartAsync();
        var paymentId = NewPaymentId();

        var same = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => api.SendCapturedAsync(orderId, 1000m, paymentId, "evt_" + orderId)));
        var newEventIds = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => api.SendCapturedAsync(orderId, 1000m, paymentId)));

        Assert.All(same.Concat(newEventIds), r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
        Assert.Equal(2, await api.WithDbAsync(db => db.Tickets.CountAsync(t => t.BookingId == bookingId)));
        Assert.Equal("captured", await PaymentStatusAsync(bookingId));
    }

    [Fact]
    public async Task A_wrong_signature_is_rejected_and_nothing_is_saved()
    {
        var (customer, bookingId, _, orderId) = await BookAndStartAsync();

        var response = await api.SendCapturedAsync(orderId, 1000m, NewPaymentId(), eventId: "evt_forged", signature: new string('0', 64));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("pending_payment", await BookingStatusAsync(customer, bookingId));
        Assert.False(await api.WithDbAsync(db => db.WebhookEvents.AnyAsync(e => e.ProviderEventId == "evt_forged")));
    }

    [Fact]
    public async Task A_payment_after_someone_else_took_a_seat_is_refunded_once()
    {
        var (customer, bookingId, seatIds, orderId) = await BookAndStartAsync();
        await api.MakeOverdueAsync(bookingId);
        var eventId = await api.WithDbAsync(db => db.Bookings.Where(b => b.Id == bookingId).Select(b => b.EventId).SingleAsync());
        var other = await api.LogInAsync("customer");
        var otherBooking = await other.BookAsync(eventId, [seatIds[0]]).BookedIdAsync();
        var paymentId = NewPaymentId();

        await api.SendCapturedAsync(orderId, 1000m, paymentId);

        Assert.Equal("refund_pending", await PaymentStatusAsync(bookingId));
        Assert.Equal("expired", await BookingStatusAsync(customer, bookingId));
        Assert.Equal("pending_payment", await BookingStatusAsync(other, otherBooking));
        Assert.Equal("available", await api.WithDbAsync(db => db.EventSeats.Where(s => s.Id == seatIds[1]).Select(s => s.Status).SingleAsync()));

        await RunRefundsAsync();
        await api.SendCapturedAsync(orderId, 1000m, paymentId);
        await RunRefundsAsync();

        var payment = await api.WithDbAsync(db => db.Payments.AsNoTracking().SingleAsync(p => p.BookingId == bookingId));
        Assert.Equal("refunded", payment.Status);
        Assert.Equal($"rfnd_fake_{payment.Id}", payment.RefundId);
        Assert.Equal(0, await api.WithDbAsync(db => db.Tickets.CountAsync(t => t.BookingId == bookingId)));
    }

    [Fact]
    public async Task A_late_payment_still_works_while_nobody_took_the_seats()
    {
        var (customer, bookingId, _, orderId) = await BookAndStartAsync();
        await api.MakeOverdueAsync(bookingId);

        await api.SendCapturedAsync(orderId, 1000m, NewPaymentId());

        Assert.Equal("confirmed", await BookingStatusAsync(customer, bookingId));
    }

    [Fact]
    public async Task A_cancelled_booking_or_a_wrong_amount_is_refunded()
    {
        var cancelled = await BookAndStartAsync();
        await cancelled.Customer.PostAsync($"/api/v1/bookings/{cancelled.BookingId}/cancel", null);
        await api.SendCapturedAsync(cancelled.OrderId, 1000m, NewPaymentId());
        Assert.Equal("refund_pending", await PaymentStatusAsync(cancelled.BookingId));
        Assert.Equal("cancelled", await BookingStatusAsync(cancelled.Customer, cancelled.BookingId));

        var wrongAmount = await BookAndStartAsync();
        await api.SendCapturedAsync(wrongAmount.OrderId, 1m, NewPaymentId());
        Assert.Equal("refund_pending", await PaymentStatusAsync(wrongAmount.BookingId));
        Assert.Equal("expired", await BookingStatusAsync(wrongAmount.Customer, wrongAmount.BookingId));
    }

    [Fact]
    public async Task Clicking_pay_many_times_gives_one_order_and_extends_the_hold_once()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var customer = await api.LogInAsync("customer");
        var bookingId = await customer.BookAsync(eventId, seatIds[..2]).BookedIdAsync();

        var orders = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => customer.StartPaymentAsync(bookingId)));
        Assert.Single(orders.Distinct());
        var firstExpiry = await ExpiresAtAsync(bookingId);
        Assert.InRange((firstExpiry - DateTimeOffset.UtcNow).TotalSeconds, 570, 600);

        await customer.StartPaymentAsync(bookingId);
        Assert.Equal(firstExpiry, await ExpiresAtAsync(bookingId));
    }

    [Fact]
    public async Task An_ended_hold_cannot_be_paid_for()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var customer = await api.LogInAsync("customer");
        var bookingId = await customer.BookAsync(eventId, seatIds[..1]).BookedIdAsync();
        await api.MakeOverdueAsync(bookingId);

        var response = await customer.PostAsync($"/api/v1/bookings/{bookingId}/payment", null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_orders_are_accepted_and_other_peoples_tickets_are_hidden()
    {
        Assert.Equal(HttpStatusCode.OK, (await api.SendCapturedAsync("order_unknown", 1m, NewPaymentId())).StatusCode);

        var (_, bookingId, _, _) = await BookAndStartAsync();
        var other = await api.LogInAsync("customer");
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/v1/bookings/{bookingId}/tickets")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/v1/bookings/{bookingId}/payment", null)).StatusCode);
    }

    private async Task<(HttpClient Customer, Guid BookingId, Guid[] SeatIds, string OrderId)> BookAndStartAsync()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var customer = await api.LogInAsync("customer");
        var bookingId = await customer.BookAsync(eventId, seatIds[..2]).BookedIdAsync();
        return (customer, bookingId, seatIds[..2], await customer.StartPaymentAsync(bookingId));
    }

    private async Task RunRefundsAsync()
    {
        using var scope = api.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<RefundPayments>().ExecuteAsync(CancellationToken.None);
    }

    private static string NewPaymentId() => $"pay_{Guid.NewGuid():N}";

    private static async Task<string?> BookingStatusAsync(HttpClient customer, Guid id) =>
        (await (await customer.GetAsync($"/api/v1/bookings/{id}")).ReadJsonAsync()).GetProperty("status").GetString();

    private Task<string> PaymentStatusAsync(Guid bookingId) =>
        api.WithDbAsync(db => db.Payments.Where(p => p.BookingId == bookingId).Select(p => p.Status).SingleAsync());

    private Task<DateTimeOffset> ExpiresAtAsync(Guid bookingId) =>
        api.WithDbAsync(db => db.Bookings.Where(b => b.Id == bookingId).Select(b => b.ExpiresAt).SingleAsync());
}
```

</details>

This one checks what the real gateway sends, without calling Razorpay:

<details>
<summary>Code: <code>backend/tests/OneSeat.IntegrationTests/RazorpayGatewayTests.cs</code></summary>

```csharp
using System.Net;
using System.Text;
using OneSeat.Api.Webhooks;
using OneSeat.Infrastructure.Payments;

namespace OneSeat.IntegrationTests;

public class RazorpayGatewayTests
{
    [Fact]
    public async Task Orders_are_sent_in_paise_and_refunds_carry_an_idempotency_key()
    {
        var stub = new StubHandler();
        var gateway = new RazorpayGateway(
            new HttpClient(stub) { BaseAddress = new Uri("https://api.razorpay.com/v1/") }, new RazorpayKeys("rzp_test_x", "secret"));

        Assert.Equal("id_1", await gateway.CreateOrderAsync("receipt-1", 500.50m, CancellationToken.None));
        Assert.Equal("id_1", await gateway.RefundAsync("pay_9", "refund-key-0001", CancellationToken.None));

        Assert.Equal("POST https://api.razorpay.com/v1/orders {\"amount\":50050,\"currency\":\"INR\",\"receipt\":\"receipt-1\"} ", stub.Calls[0]);
        Assert.Equal("POST https://api.razorpay.com/v1/payments/pay_9/refund {\"speed\":\"normal\"} refund-key-0001", stub.Calls[1]);
    }

    [Fact]
    public void The_signature_matches_a_known_hmac_sha256_value()
    {
        const string known = "893a72d8cab129e5ba85aea4599fd53f59bfe652cff4098a3780313228d8c20f";
        var body = Encoding.UTF8.GetBytes("hello world!");

        Assert.True(RazorpaySignature.IsValid(body, known, "mysecret"));
        Assert.False(RazorpaySignature.IsValid(body, known, "other"));
        Assert.False(RazorpaySignature.IsValid(body, null, "mysecret"));
        Assert.False(RazorpaySignature.IsValid(body, "short", "mysecret"));
    }

    private class StubHandler : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            request.Headers.TryGetValues("X-Refund-Idempotency", out var key);
            Calls.Add($"{request.Method} {request.RequestUri} {await request.Content!.ReadAsStringAsync(ct)} {key?.Single()}");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"id\":\"id_1\"}") };
        }
    }
}
```

</details>

## 10. Step 8: Try it by hand

This script sends the webhook that Razorpay would send. Save it as `tools/send-webhook.mjs`:

```js
// Signs and sends a payment.captured webhook to the local API, the way Razorpay would.
import { createHmac, randomUUID } from 'node:crypto';

const [orderId, amount, paymentId = `pay_local_${Date.now()}`, eventId = randomUUID()] = process.argv.slice(2);
const secret = process.env.WEBHOOK_SECRET;
if (!orderId || !amount || !secret) {
  console.error('Set WEBHOOK_SECRET, then run: node tools/send-webhook.mjs ORDER_ID AMOUNT_IN_PAISE [PAYMENT_ID] [EVENT_ID]');
  process.exit(1);
}

const body = JSON.stringify({
  event: 'payment.captured',
  payload: { payment: { entity: { id: paymentId, order_id: orderId, amount: Number(amount), status: 'captured' } } },
});

const response = await fetch(`${process.env.API_URL ?? 'http://localhost:5080'}/api/v1/webhooks/razorpay`, {
  method: 'POST',
  headers: {
    'Content-Type': 'application/json',
    'X-Razorpay-Signature': createHmac('sha256', secret).update(body).digest('hex'),
    'X-Razorpay-Event-Id': eventId,
  },
  body,
});
console.log(response.status, { orderId, paymentId, eventId });
```

1. Start the API and the worker, then create and hold a booking.
2. Call `POST /bookings/{id}/payment`, and copy `orderId` and `amount`.
3. Set the secret and run the script:

```powershell
$env:WEBHOOK_SECRET = "YOUR_WEBHOOK_SECRET"
node tools/send-webhook.mjs ORDER_ID AMOUNT
```

In Bash, use `export WEBHOOK_SECRET=YOUR_WEBHOOK_SECRET` for the first line.

**Check:** the script prints `200`, and the booking is `confirmed`. Running it again changes nothing.

## 11. Step 9: Angular

The booking page now has these states:

| Booking | What the customer sees |
|---|---|
| `pending_payment`, time left | Countdown, **Pay** and **Cancel** |
| `pending_payment`, after Checkout reports success | "Confirming your payment", while the page checks every 2 seconds |
| `pending_payment`, no result after 2 minutes | "This is taking longer than usual. Your tickets will appear here." |
| `confirmed` | The tickets with their QR codes |
| `expired` or `cancelled` | A link back to the event. After a payment: "Your payment came too late and will be refunded." |

**Pay** does this:

1. Call `startPayment`, and restart the countdown with the new `secondsLeft`.
2. Open Checkout.
3. If it reports success, call `waitForResult`. If the customer closed it, stay on the page. They can press **Pay** again and get the same order.

<details>
<summary>Code: <code>frontend/src/app/features/bookings/checkout.service.ts</code></summary>

```ts
import { Injectable } from '@angular/core';
import { PaymentDetails } from './booking.service';

interface CheckoutOptions {
  key: string;
  order_id: string;
  amount: number;
  currency: string;
  name: string;
  description: string;
  timeout: number;
  handler: () => void;
  modal: { ondismiss: () => void };
}

declare global {
  interface Window {
    Razorpay?: new (options: CheckoutOptions) => { open(): void };
  }
}

@Injectable({ providedIn: 'root' })
export class CheckoutService {
  private script?: Promise<void>;

  /** Returns true when Checkout reports success. That is only a hint: the API decides what really happened. */
  async open(payment: PaymentDetails, description: string): Promise<boolean> {
    await this.loadScript();
    return new Promise((resolve) => {
      const checkout = new window.Razorpay!({
        key: payment.keyId,
        order_id: payment.orderId,
        amount: payment.amount,
        currency: payment.currency,
        name: 'OneSeat',
        description,
        timeout: payment.secondsLeft,
        handler: () => resolve(true),
        modal: { ondismiss: () => resolve(false) },
      });
      checkout.open();
    });
  }

  private loadScript(): Promise<void> {
    this.script ??= new Promise((resolve, reject) => {
      const script = document.createElement('script');
      script.src = 'https://checkout.razorpay.com/v1/checkout.js';
      script.onload = () => resolve();
      script.onerror = () => {
        this.script = undefined;
        script.remove();
        reject(new Error('Checkout could not be loaded.'));
      };
      document.head.append(script);
    });
    return this.script;
  }
}
```

</details>

Add these two methods to `BookingService`:

```ts
startPayment(id: string): Observable<PaymentDetails> {
  return this.http.post<PaymentDetails>(`/api/v1/bookings/${id}/payment`, null);
}

/** Asks every 2 seconds, for up to 2 minutes, until the booking stops waiting for payment. */
waitForResult(id: string): Observable<Booking> {
  return timer(0, 2_000).pipe(
    switchMap(() => this.get(id)),
    takeWhile((booking) => booking.status === 'pending_payment', true),
    takeUntil(timer(120_000)),
  );
}
```

Checkout can't open with the fake gateway. Until step 10, use the script from step 8 to pay.

## 12. Step 10: Razorpay test mode

### Connect your account

1. Follow "Milestone 3: Razorpay test mode" in section 12 of [SETUP.md](../SETUP.md) to get your keys and create the webhook. Subscribe only to `payment.captured`.
2. Switch to the real gateway:

```bash
dotnet user-secrets set "Payments:Provider" "Razorpay" --project backend/src/OneSeat.Api
```

3. Pay with the test UPI ID `success@razorpay`. Then try `failure@razorpay`, and pay again on the same order.

In test mode, Razorpay treats a cancelled UPI payment as successful, so don't use that to test cancelling.

### About the browser's answer

Razorpay's guide says you must verify the signature that Checkout gives to the browser. That protects apps that trust the browser. OneSeat ignores that answer and confirms a booking only from the signed webhook, so there's nothing to verify. If you ever send the browser's result to your API, verify it first.

## 13. Step 11: Limit login attempts

Do this before the app is public. Without a limit, anyone can try thousands of passwords.

```csharp
var authLimit = builder.Configuration.GetValue("RateLimits:AuthPerMinute", 20);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = authLimit, Window = TimeSpan.FromMinutes(1) }));
});
```

Add `app.UseRateLimiter();` after `app.UseAuthorization();`. Then attach the policy to `AuthController`. **Without this line, the limit does nothing, and nothing tells you:**

```csharp
[EnableRateLimiting("auth")]
```

That's why it needs a test:

<details>
<summary>Code: <code>backend/tests/OneSeat.IntegrationTests/RateLimitTests.cs</code></summary>

```csharp
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace OneSeat.IntegrationTests;

[Collection("api")]
public class RateLimitTests(ApiFixture api)
{
    [Fact]
    public async Task Too_many_logins_from_one_address_get_429()
    {
        using var limited = api.WithWebHostBuilder(b => b.UseSetting("RateLimits:AuthPerMinute", "3"));
        var client = limited.CreateClient();
        var statuses = new List<HttpStatusCode>();

        for (var i = 0; i < 5; i++)
            statuses.Add((await client.PostAsJsonAsync("/api/v1/auth/login",
                new { email = "a@example.com", password = "wrong-password" })).StatusCode);

        Assert.Equal(3, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(2, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
    }
}
```

</details>

## 14. Step 12: Deploy

### How it runs

```mermaid
flowchart LR
    browser(["Browser"]) -->|"HTTPS"| web["web<br/>Caddy and the Angular files"]
    razorpay{{"Razorpay"}} -->|"Webhook"| web
    web -->|"/api"| api["api"]
    api --> db[("postgres")]
    api -->|"Orders"| razorpay
    worker["worker"] --> db
    worker -->|"Refunds"| razorpay
    migrate["migrate<br/>runs once, then stops"] --> db
```

Only `web` is reachable from the internet. Caddy gets the HTTPS certificate by itself.

### Let the API run migrations

Add this to the API's `Program.cs`, right after `builder.Build()`. It also needs `using Microsoft.EntityFrameworkCore;`.

```csharp
if (args.Contains("--migrate"))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    return;
}
```

The `migrate` service uses it before the API and the worker start. For bigger projects, Microsoft recommends a migration bundle instead.

This is the complete `Program.cs` at the end of this milestone:

<details>
<summary>Code: <code>backend/src/OneSeat.Api/Program.cs</code></summary>

```csharp
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using OneSeat.Api;
using OneSeat.Api.Auth;
using OneSeat.Api.Webhooks;
using OneSeat.Core.Users;
using OneSeat.Infrastructure;
using OneSeat.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOneSeat(builder.Configuration.GetConnectionString("Default"));
builder.Services.AddPayments(builder.Configuration);
builder.Services.AddSingleton(new WebhookSecret(builder.Configuration["Razorpay:WebhookSecret"] is { Length: > 0 } secret
    ? secret
    : throw new InvalidOperationException("Razorpay:WebhookSecret is missing.")));

builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<AppExceptionHandler>();

builder.Services.AddSingleton<TokenService>();
builder.Services.AddSingleton<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddAuthorization();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.MapInboundClaims = false; // Keep the claim names "sub" and "role" exactly as they are in the token.
    o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidIssuer = TokenService.Issuer,
        ValidAudience = TokenService.Issuer,
        IssuerSigningKey = TokenService.SigningKey(builder.Configuration),
        NameClaimType = "sub",
        RoleClaimType = "role"
    };
});

var authLimit = builder.Configuration.GetValue("RateLimits:AuthPerMinute", 20);
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth", context => RateLimitPartition.GetFixedWindowLimiter(
        context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = authLimit, Window = TimeSpan.FromMinutes(1) }));
});

var app = builder.Build();

if (args.Contains("--migrate"))
{
    using var scope = app.Services.CreateScope();
    await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    return;
}

app.UseExceptionHandler();
app.UseStatusCodePages();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapControllers();
app.MapHealthChecks("/api/health");

app.Run();
```

</details>

### Files

`Dockerfile`, in the repository root:

```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish backend/src/OneSeat.Api -c Release -o /out/api
RUN dotnet publish backend/src/OneSeat.Worker -c Release -o /out/worker

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS api
WORKDIR /app
COPY --from=build /out/api .
USER $APP_UID
ENTRYPOINT ["dotnet", "OneSeat.Api.dll"]

FROM mcr.microsoft.com/dotnet/runtime:10.0 AS worker
WORKDIR /app
COPY --from=build /out/worker .
USER $APP_UID
ENTRYPOINT ["dotnet", "OneSeat.Worker.dll"]
```

`.dockerignore`, in the repository root:

```text
.env
.git
**/bin
**/obj
docs
frontend
```

`frontend/Dockerfile`:

```dockerfile
FROM node:26-alpine AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci
COPY . .
RUN npm run build

FROM caddy:2-alpine
COPY Caddyfile /etc/caddy/Caddyfile
COPY --from=build /app/dist/oneseat-web/browser /srv
```

`frontend/.dockerignore`:

```text
.angular
dist
node_modules
```

`frontend/Caddyfile`:

```text
{$SITE_ADDRESS::80} {
	encode

	handle /api/* {
		reverse_proxy api:8080
	}

	handle {
		root /srv
		try_files {path} /index.html
		file_server
	}
}
```

`compose.prod.yaml`, in the repository root:

```yaml
name: oneseat-prod

x-app: &app
  # PostgreSQL allows 100 connections by default. The API and the worker may each use up to 40.
  ConnectionStrings__Default: Host=postgres;Database=oneseat;Username=oneseat;Password=${POSTGRES_PASSWORD:?};Maximum Pool Size=40
  Jwt__Key: ${JWT_KEY:?}
  Payments__Provider: ${PAYMENTS_PROVIDER:-Razorpay}
  Razorpay__KeyId: ${RAZORPAY_KEY_ID:-}
  Razorpay__KeySecret: ${RAZORPAY_KEY_SECRET:-}
  Razorpay__WebhookSecret: ${RAZORPAY_WEBHOOK_SECRET:?}

services:
  postgres:
    image: postgres:18-alpine
    environment:
      POSTGRES_USER: oneseat
      POSTGRES_PASSWORD: ${POSTGRES_PASSWORD:?}
      POSTGRES_DB: oneseat
    volumes: ["pgdata:/var/lib/postgresql"]
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U oneseat -d oneseat"]
      interval: 5s
      timeout: 5s
      retries: 10
    restart: unless-stopped

  # Runs once per deployment, before the API and the worker start.
  migrate:
    image: oneseat-api
    build: { context: ., target: api }
    command: ["--migrate"]
    environment: *app
    depends_on:
      postgres: { condition: service_healthy }

  api:
    image: oneseat-api
    build: { context: ., target: api }
    environment:
      <<: *app
      # Trusts the proxy's X-Forwarded-For header. Safe only because this service publishes no port.
      ASPNETCORE_FORWARDEDHEADERS_ENABLED: "true"
      RateLimits__AuthPerMinute: ${AUTH_LIMIT:-20}
    depends_on:
      migrate: { condition: service_completed_successfully }
    restart: unless-stopped

  worker:
    image: oneseat-worker
    build: { context: ., target: worker }
    environment: *app
    depends_on:
      migrate: { condition: service_completed_successfully }
    restart: unless-stopped

  web:
    image: oneseat-web
    build: ./frontend
    environment:
      SITE_ADDRESS: ${SITE_ADDRESS:-:80}
    ports: ["80:80", "443:443"]
    volumes: ["caddy-data:/data"]
    depends_on: [api]
    restart: unless-stopped

volumes:
  pgdata:
  caddy-data:
```

### Put it on a server

You need a Linux server with Docker, at least 2 GB of memory, and a domain name that points to it. Open ports 80 and 443. Kafka in milestone 4 needs more memory, so choose a provider where you can resize the server.

1. Clone the repository on the server.
2. Create `.env` next to `compose.prod.yaml`. Git already ignores this file.

    ```ini
    SITE_ADDRESS=tickets.example.com
    POSTGRES_PASSWORD=
    JWT_KEY=
    RAZORPAY_KEY_ID=
    RAZORPAY_KEY_SECRET=
    RAZORPAY_WEBHOOK_SECRET=
    ```

    Create new values with `openssl rand -hex 32`, and don't reuse the ones from your computer. The database password goes into a connection string, so it must contain only letters and digits.

3. Start everything:

    ```bash
    docker compose -f compose.prod.yaml up -d --build
    docker compose -f compose.prod.yaml ps
    ```

4. In the Razorpay dashboard, set the webhook URL to `https://tickets.example.com/api/v1/webhooks/razorpay`, with the webhook secret from `.env`.

To update later, run `git pull` and then the same `up` command.

**Check:** `https://tickets.example.com/api/health` says `Healthy`, and you can book, pay and see tickets on your phone.

## 15. API

| Endpoint | Who | Success | Errors |
|---|---|---|---|
| `POST /bookings/{id}/payment` | Booking owner | 200, see below | 404, 409 hold ended |
| `GET /bookings/{id}/tickets` | Booking owner | 200 list, empty until the booking is confirmed | 404 |
| `POST /webhooks/razorpay` | Razorpay | 200 | 400 bad signature |

```json
{
  "orderId": "order_RB58MiP5SPFYyM",
  "keyId": "rzp_test_XXXXXXXXXXXXXX",
  "amount": 180000,
  "currency": "INR",
  "secondsLeft": 600
}
```

`amount` is in paise. `keyId` is public, but the key secret must never leave the server.

## 16. Done when

- [ ] All tests in step 7 pass, together with those from milestones 1 and 2.
- [ ] You paid in Razorpay test mode and saw your tickets.
- [ ] Sending the same webhook twice changes nothing.
- [ ] You made a late payment and saw its refund in the Razorpay dashboard.
- [ ] Six quick login attempts work, and a long series gets `429`.
- [ ] The app runs on HTTPS, and the link is in your repository's README.

To make a late payment, start a payment, set the expiry times to `now()` with the command from step 7 of milestone 2, book the same seats as another customer, and then pay.

## 17. Common mistakes

| Problem | Cause | Fix |
|---|---|---|
| Every signature is invalid | The body was parsed and written out again, or the wrong secret is used | Hash the raw bytes. The webhook secret isn't the API key secret |
| Razorpay turned your webhook off | It got no `2xx` answer for 24 hours | Fix the error, then enable the webhook again in the dashboard |
| The webhook never arrives on your computer | Razorpay can't call `localhost` | Use the tunnel from SETUP.md, or the script from step 8 |
| Amounts are 100 times too small | Rupees were sent instead of paise | Use `Money.ToPaise` |
| A customer paid, but the page says expired | The page trusted its own countdown | Show what the API says, and keep checking after a payment |
| All visitors share one login limit | The API sees the proxy's address for everyone | Set `ASPNETCORE_FORWARDEDHEADERS_ENABLED`, as in the compose file |
| `Razorpay:KeyId is missing` at start | `Payments:Provider` isn't `Fake`, and there are no keys | Set the provider or the keys |

## 18. Questions to be ready for

- **What if the payment succeeds but your server is down?** Razorpay sends the webhook again for 24 hours. The event ID is saved together with the result, so a half-finished attempt leaves nothing behind.
- **Why not trust the success message in the browser?** The customer may close the tab before it arrives, and anyone can fake it.
- **What if the payment arrives after the seats are gone?** The payment is marked for refund in the same transaction, and the worker refunds it with an idempotency key.
- **Why does the worker send refunds, and not the webhook?** The webhook must answer within 5 seconds. A job can also try again until it works.
- **How do you stop a double refund?** The status changes only from `refund_pending`, and Razorpay ignores repeats with the same key.
- **Why compare signatures with `FixedTimeEquals`?** A normal comparison stops at the first wrong character. The time it takes can help an attacker guess the signature.

## 19. Update ARCHITECTURE.md

- In section 6.2, replace the table of webhook results with the six rows from [step 4](#6-step-4-the-webhook). The old table would mark a refunded payment for refund again if the same payment were reported twice.
- In section 2, move the Dockerfiles from milestone 5 to milestone 3.
- In section 4, add `Dockerfile`, `compose.prod.yaml` and `tools/` to the folder tree.

Next: [Milestone 4: Async](./MILESTONE-4-ASYNC.md)
