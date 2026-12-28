# Milestone 4: Async

When this milestone is done, every confirmed booking gets an email with its tickets, even if Kafka or the mail server was down at the time. Payments whose webhook never arrived are found and fixed automatically.

Before you start, [milestone 3](./MILESTONE-3-PAYMENT.md) must work and be deployed.

## Contents

1. [Scope](#1-scope)
2. [Flow](#2-flow)
3. [Step 1: Start Kafka and Mailpit](#3-step-1-start-kafka-and-mailpit)
4. [Step 2: Save the message with the booking](#4-step-2-save-the-message-with-the-booking)
5. [Step 3: Publish from the outbox](#5-step-3-publish-from-the-outbox)
6. [Step 4: Send the email once](#6-step-4-send-the-email-once)
7. [Step 5: Find missed payments](#7-step-5-find-missed-payments)
8. [Step 6: Tests](#8-step-6-tests)
9. [Step 7: Failure drills](#9-step-7-failure-drills)
10. [Step 8: Deploy](#10-step-8-deploy)
11. [Done when](#11-done-when)
12. [Common mistakes](#12-common-mistakes)
13. [Questions to be ready for](#13-questions-to-be-ready-for)

## 1. Scope

| In this milestone | Not yet |
|---|---|
| Outbox table and a job that publishes to Kafka | More kinds of messages |
| One consumer that emails QR tickets | Reminder emails, SMS |
| Skipping messages that were handled before | |
| Checking Razorpay for payments without a webhook | |

The booking and payment code from milestones 2 and 3 changes by one line.

## 2. Flow

### From booking to email

```mermaid
sequenceDiagram
    autonumber
    participant A as API
    participant D as PostgreSQL
    participant J as OutboxJob (worker)
    participant K as Kafka
    participant C as TicketEmailConsumer (worker)
    participant M as Mail server

    A->>D: One transaction: confirm the booking and save the message
    J->>D: Lock unsent messages
    J->>K: Publish
    K-->>J: Stored
    J->>D: Mark as sent, commit
    K->>C: BookingConfirmed
    C->>D: Handled before?
    alt No
        C->>M: Email with QR tickets
        C->>D: Save the message ID
    else Yes
        C->>C: Skip it
    end
    C->>K: Commit the offset
```

### Finding a missed payment

```mermaid
flowchart TD
    run["Every 5 minutes"] --> list["Payments that have been<br/>created for over 2 minutes"]
    list --> ask["Ask Razorpay<br/>about each order"]
    ask --> paid{"Captured payment found?"}
    paid -->|"No"| wait["Check again next time"]
    paid -->|"Yes"| confirm["Same confirm step<br/>as the webhook"]
    confirm --> result["Booking confirmed,<br/>or payment refunded"]
```

## 3. Step 1: Start Kafka and Mailpit

Both are already in `compose.yaml`, in the `async` profile:

```bash
docker compose --profile async up -d
docker compose exec kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:9092 --create --if-not-exists --topic booking-events --partitions 3
dotnet add backend/src/OneSeat.Infrastructure package Confluent.Kafka
dotnet add backend/src/OneSeat.Infrastructure package MailKit
```

Mailpit catches every email. Open its inbox at <http://localhost:8025>.

**Check:** this command lists `booking-events`:

```bash
docker compose exec kafka /opt/kafka/bin/kafka-topics.sh --bootstrap-server localhost:9092 --list
```

## 4. Step 2: Save the message with the booking

If you publish to Kafka directly after confirming, a crash between the two loses the email. So save the message in the **same transaction** as the booking, and publish it later. This is the outbox pattern.

```csharp
using System.Text.Json;

namespace OneSeat.Core.Messaging;

public class OutboxMessage
{
    public const string BookingConfirmed = "BookingConfirmed";

    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Type { get; set; }
    public required string Payload { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }

    public static OutboxMessage ForBooking(string type, Guid bookingId) =>
        new() { Type = type, Payload = JsonSerializer.Serialize(new { bookingId }) };

    public static Guid ReadBookingId(string payload) =>
        JsonDocument.Parse(payload).RootElement.GetProperty("bookingId").GetGuid();
}
```

`ProcessedMessage` has `Consumer`, `MessageId` and `CreatedAt`. The first two form its primary key. Add `OutboxMessages` and `ProcessedMessages` to `AppDbContext`.

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Persistence/Configurations/MessageConfiguration.cs</code></summary>

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneSeat.Core.Messaging;

namespace OneSeat.Infrastructure.Persistence.Configurations;

public class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> b)
    {
        b.Property(x => x.Payload).HasColumnType("jsonb");
        b.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
        b.HasIndex(x => x.CreatedAt).HasFilter("processed_at IS NULL");
    }
}

public class ProcessedMessageConfiguration : IEntityTypeConfiguration<ProcessedMessage>
{
    public void Configure(EntityTypeBuilder<ProcessedMessage> b)
    {
        b.HasKey(x => new { x.Consumer, x.MessageId });
        b.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
    }
}
```

</details>

```bash
dotnet ef migrations add AddMessaging --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api --output-dir Persistence/Migrations
dotnet ef database update --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api
```

In `PaymentStore.ConfirmAsync`, add one line where the tickets are created:

```csharp
db.OutboxMessages.Add(OutboxMessage.ForBooking(OutboxMessage.BookingConfirmed, booking.Id));
```

The message holds only the booking ID. The consumer reads the rest from the database, so an email address never ends up in Kafka.

**Check:** confirm a booking with the script from milestone 3. One row appears in `outbox_messages`, with an empty `processed_at`.

## 5. Step 3: Publish from the outbox

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Messaging/IEventPublisher.cs</code></summary>

```csharp
namespace OneSeat.Core.Messaging;

public interface IEventPublisher
{
    /// <summary>Finishes only when the broker has stored the message, and throws if it can't.</summary>
    Task PublishAsync(OutboxMessage message, CancellationToken ct);
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Messaging/IMessageStore.cs</code></summary>

```csharp
namespace OneSeat.Core.Messaging;

public interface IMessageStore
{
    Task<int> SendPendingAsync(IEventPublisher publisher, int limit, CancellationToken ct);

    Task<bool> WasHandledAsync(string consumer, Guid messageId, CancellationToken ct);
    Task MarkHandledAsync(string consumer, Guid messageId, CancellationToken ct);
}
```

</details>

```csharp
using Microsoft.EntityFrameworkCore;
using OneSeat.Core.Messaging;

namespace OneSeat.Infrastructure.Persistence;

public class MessageStore(AppDbContext db) : IMessageStore
{
    public async Task<int> SendPendingAsync(IEventPublisher publisher, int limit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // SKIP LOCKED lets a second worker take other messages instead of waiting for these.
        var messages = await db.OutboxMessages.FromSql($"""
            SELECT * FROM outbox_messages
            WHERE processed_at IS NULL
            ORDER BY created_at
            LIMIT {limit}
            FOR UPDATE SKIP LOCKED
            """).ToListAsync(ct);

        foreach (var message in messages)
        {
            await publisher.PublishAsync(message, ct);
            message.ProcessedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return messages.Count;
    }

    public Task<bool> WasHandledAsync(string consumer, Guid messageId, CancellationToken ct) =>
        db.ProcessedMessages.AnyAsync(m => m.Consumer == consumer && m.MessageId == messageId, ct);

    public Task MarkHandledAsync(string consumer, Guid messageId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO processed_messages (consumer, message_id) VALUES ({consumer}, {messageId})
            ON CONFLICT DO NOTHING
            """, ct);
}
```

- **`FOR UPDATE SKIP LOCKED`** lets two workers run at once. Each takes different messages, and neither waits.
- **If one message fails, the whole batch is rolled back.** Some messages may then be published twice. That's fine, because the consumer skips repeats.
- **This job calls Kafka inside a transaction,** which the payment code must never do with Razorpay. The difference is that only outbox rows are locked here, and no customer waits for them.

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Messaging/KafkaEventPublisher.cs</code></summary>

```csharp
using System.Text;
using Confluent.Kafka;
using OneSeat.Core.Messaging;

namespace OneSeat.Infrastructure.Messaging;

public record KafkaSettings(string BootstrapServers)
{
    public const string Topic = "booking-events";
}

public sealed class KafkaEventPublisher(KafkaSettings settings) : IEventPublisher, IDisposable
{
    private readonly IProducer<string, string> _producer = new ProducerBuilder<string, string>(new ProducerConfig
    {
        BootstrapServers = settings.BootstrapServers,
        Acks = Acks.All,
        EnableIdempotence = true,
        MessageTimeoutMs = 10_000 // The default is 5 minutes, which would hold the outbox rows locked for too long.
    }).Build();

    public Task PublishAsync(OutboxMessage message, CancellationToken ct) =>
        _producer.ProduceAsync(KafkaSettings.Topic, new Message<string, string>
        {
            Key = OutboxMessage.ReadBookingId(message.Payload).ToString(),
            Value = message.Payload,
            Headers = new Headers
            {
                { "message-id", Encoding.UTF8.GetBytes(message.Id.ToString()) },
                { "type", Encoding.UTF8.GetBytes(message.Type) }
            }
        }, ct);

    public void Dispose() => _producer.Dispose();
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Worker/Jobs/OutboxJob.cs</code></summary>

```csharp
using OneSeat.Core.Messaging;

namespace OneSeat.Worker.Jobs;

public class OutboxJob(IServiceScopeFactory scopes, IEventPublisher publisher, ILogger<OutboxJob> logger)
    : RepeatingJob(scopes, logger, TimeSpan.FromSeconds(2))
{
    protected override async Task RunOnceAsync(IServiceProvider services, CancellationToken ct)
    {
        var sent = await services.GetRequiredService<IMessageStore>().SendPendingAsync(publisher, limit: 50, ct);
        if (sent > 0)
            Logger.LogInformation("Published {Count} messages", sent);
    }
}
```

</details>

Register `IMessageStore` in `AddOneSeat`, next to the other stores. The publisher goes into a new method, `AddMessaging`, which only the worker calls:

```csharp
services.AddSingleton(new KafkaSettings(config["Kafka:BootstrapServers"] ?? "localhost:9092"));
services.AddSingleton<IEventPublisher, KafkaEventPublisher>();
```

Then add `builder.Services.AddHostedService<OutboxJob>();` to the worker.

**Check:** `processed_at` is filled within a few seconds.

## 6. Step 4: Send the email once

### The rule

```csharp
using OneSeat.Core.Messaging;

namespace OneSeat.Core.Tickets;

public class SendTicketEmail(IMessageStore messages, ITicketStore tickets, IEmailSender sender)
{
    public const string Consumer = "ticket-email";

    /// <summary>Returns false when this message was handled before.</summary>
    public async Task<bool> ExecuteAsync(Guid messageId, Guid bookingId, CancellationToken ct)
    {
        if (await messages.WasHandledAsync(Consumer, messageId, ct))
            return false;

        var email = await tickets.FindEmailAsync(bookingId, ct)
            ?? throw new InvalidOperationException($"Booking {bookingId} has no tickets.");
        await sender.SendTicketsAsync(email, ct);
        await messages.MarkHandledAsync(Consumer, messageId, ct);
        return true;
    }
}
```

It uses these two interfaces. `ITicketStore` gets one more method and a `TicketEmail` record:

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Tickets/IEmailSender.cs</code></summary>

```csharp
namespace OneSeat.Core.Tickets;

public interface IEmailSender
{
    /// <summary>Throws when sending should be tried again later.</summary>
    Task SendTicketsAsync(TicketEmail email, CancellationToken ct);
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Tickets/ITicketStore.cs</code></summary>

```csharp
namespace OneSeat.Core.Tickets;

public record TicketDetails(string Section, string Row, int Number, string Code);

public record TicketEmail(
    Guid BookingId, string To, string EventTitle, DateTimeOffset StartsAt, string Venue, IReadOnlyList<TicketDetails> Tickets);

public interface ITicketStore
{
    Task<List<TicketDetails>> ListAsync(Guid bookingId, CancellationToken ct);
    Task<TicketEmail?> FindEmailAsync(Guid bookingId, CancellationToken ct);
}
```

</details>

The message ID is saved **after** the email is sent. If the worker crashes between the two, the customer gets the same email twice. The other order could lose the email, which is worse.

### The consumer

```csharp
using System.Text;
using Confluent.Kafka;
using OneSeat.Core.Messaging;
using OneSeat.Core.Tickets;
using OneSeat.Infrastructure.Messaging;

namespace OneSeat.Worker.Consumers;

public class TicketEmailConsumer(
    IServiceScopeFactory scopes, KafkaSettings settings, ILogger<TicketEmailConsumer> logger) : BackgroundService
{
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(10);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ConsumeAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // The next consumer starts at the last committed offset, so the failed message comes again.
                logger.LogError(ex, "Ticket email failed and will be tried again in {Delay}", RetryDelay);
                await Task.Delay(RetryDelay, stoppingToken);
            }
        }
    }

    private async Task ConsumeAsync(CancellationToken ct)
    {
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = settings.BootstrapServers,
            GroupId = SendTicketEmail.Consumer,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        }).Build();
        consumer.Subscribe(KafkaSettings.Topic);

        try
        {
            while (true)
            {
                var result = consumer.Consume(ct);
                await HandleAsync(result.Message, ct);
                consumer.Commit(result);
            }
        }
        finally
        {
            consumer.Close();
        }
    }

    private async Task HandleAsync(Message<string, string> message, CancellationToken ct)
    {
        if (Header(message, "type") != OutboxMessage.BookingConfirmed)
            return;
        if (!Guid.TryParse(Header(message, "message-id"), out var messageId))
        {
            logger.LogError("Skipped a message without a valid message-id. Key: {Key}", message.Key);
            return;
        }

        await using var scope = scopes.CreateAsyncScope();
        var sent = await scope.ServiceProvider.GetRequiredService<SendTicketEmail>()
            .ExecuteAsync(messageId, OutboxMessage.ReadBookingId(message.Value), ct);
        logger.LogInformation("Message {Id}: {Result}", messageId, sent ? "tickets emailed" : "skipped, handled before");
    }

    private static string? Header(Message<string, string> message, string name) =>
        message.Headers.TryGetLastBytes(name, out var value) ? Encoding.UTF8.GetString(value) : null;
}
```

- **`EnableAutoCommit = false`** means Kafka only moves on after the email was sent.
- **After an error, the consumer starts again.** It continues from the last committed message, so the failed one is delivered again. There's no separate retry code.
- **A message that can never work is logged and skipped.** Otherwise it would block all messages behind it.

### The email

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Email/SmtpEmailSender.cs</code></summary>

```csharp
using System.Net;
using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using Microsoft.Extensions.Logging;
using MimeKit;
using MimeKit.Utils;
using OneSeat.Core.Tickets;
using OneSeat.Infrastructure.Tickets;

namespace OneSeat.Infrastructure.Email;

public record SmtpSettings(string Host, int Port, string From);

public class SmtpEmailSender(SmtpSettings settings, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    private static readonly TimeZoneInfo India = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");

    public async Task SendTicketsAsync(TicketEmail email, CancellationToken ct)
    {
        using var message = Build(email);
        using var client = new SmtpClient();
        await client.ConnectAsync(settings.Host, settings.Port, SecureSocketOptions.StartTlsWhenAvailable, ct);
        try
        {
            await client.SendAsync(message, ct);
        }
        catch (SmtpCommandException ex) when ((int)ex.StatusCode >= 500)
        {
            // A permanent rejection, such as an address that doesn't exist, will never succeed.
            logger.LogError(ex, "The tickets for booking {BookingId} can't be delivered", email.BookingId);
        }
        await client.DisconnectAsync(true, ct);
    }

    private MimeMessage Build(TicketEmail email)
    {
        var body = new BodyBuilder();
        var startsAt = TimeZoneInfo.ConvertTime(email.StartsAt, India);

        // Organisers type the title, venue and seat names, so encode them before they go into HTML.
        var html = new StringBuilder()
            .Append($"<h1>{Encode(email.EventTitle)}</h1>")
            .Append($"<p>{Encode(email.Venue)}<br>{startsAt:dddd, d MMMM yyyy 'at' HH:mm}</p>");
        foreach (var ticket in email.Tickets)
        {
            var image = body.LinkedResources.Add($"{ticket.Code}.png", QrCode.Png(ticket.Code), new ContentType("image", "png"));
            image.ContentId = MimeUtils.GenerateMessageId();
            html.Append($"<h2>{Encode(ticket.Section)}, row {Encode(ticket.Row)}, seat {ticket.Number}</h2>")
                .Append($"<img src=\"cid:{image.ContentId}\" alt=\"QR code for ticket {ticket.Code}\">");
        }
        body.HtmlBody = html.ToString();

        var message = new MimeMessage { Subject = $"Your tickets for {email.EventTitle}", Body = body.ToMessageBody() };
        message.From.Add(MailboxAddress.Parse(settings.From));
        message.To.Add(MailboxAddress.Parse(email.To));
        return message;
    }

    private static string Encode(string text) => WebUtility.HtmlEncode(text);
}
```

</details>

- **Organisers type the event title,** so encode it before it goes into HTML. Try an event called `Rock & Roll <script>`.
- **Times are stored in UTC,** but customers want Indian time.
- **A permanent rejection isn't retried.** An address that doesn't exist will never work, and trying forever would block other customers.
- **MailKit 5 needs `using MailKit;`** for `SendAsync(message, ...)`. Many examples on the internet are for older versions.

`FindEmailAsync` in `TicketStore` collects the address, event, venue and tickets:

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

    public async Task<TicketEmail?> FindEmailAsync(Guid bookingId, CancellationToken ct)
    {
        var tickets = await ListAsync(bookingId, ct);
        if (tickets.Count == 0)
            return null;

        return await (from b in db.Bookings
                      join u in db.Users on b.UserId equals u.Id
                      join e in db.Events on b.EventId equals e.Id
                      join v in db.Venues on e.VenueId equals v.Id
                      where b.Id == bookingId
                      select new TicketEmail(b.Id, u.Email, e.Title, e.StartsAt, v.Name + ", " + v.City, tickets))
            .SingleAsync(ct);
    }
}
```

</details>

### Register everything

This is the complete `AddMessaging`:

```csharp
/// <summary>Only the worker needs this. The API writes to the outbox and never talks to Kafka.</summary>
public static IServiceCollection AddMessaging(this IServiceCollection services, IConfiguration config)
{
    services.AddSingleton(new KafkaSettings(config["Kafka:BootstrapServers"] ?? "localhost:9092"));
    services.AddSingleton(new SmtpSettings(
        config["Smtp:Host"] ?? "localhost",
        config.GetValue("Smtp:Port", 1025),
        config["Smtp:From"] ?? "OneSeat <tickets@oneseat.example>"));

    services.AddSingleton<IEventPublisher, KafkaEventPublisher>();
    services.AddScoped<IEmailSender, SmtpEmailSender>();
    services.AddScoped<SendTicketEmail>();
    return services;
}
```

Add `builder.Services.AddHostedService<TicketEmailConsumer>();` to the worker.

**Check:** confirm a booking, then open Mailpit. The email shows one QR code per seat.

## 7. Step 5: Find missed payments

Razorpay stops sending a webhook after 24 hours of failures. A bank can also confirm a payment days later. So ask Razorpay directly.

Add a method to `IPaymentGateway` that returns the captured payment of an order, or `null`:

```csharp
Task<CapturedPayment?> FindCapturedAsync(string orderId, CancellationToken ct);
```

This is the version for Razorpay:

```csharp
public async Task<CapturedPayment?> FindCapturedAsync(string orderId, CancellationToken ct)
{
    using var response = await http.GetAsync($"orders/{orderId}/payments", ct);
    foreach (var item in (await ReadAsync(response, ct)).GetProperty("items").EnumerateArray())
    {
        if (item.GetProperty("status").GetString() == "captured")
            return new CapturedPayment(
                orderId, item.GetProperty("id").GetString()!, Money.FromPaise(item.GetProperty("amount").GetInt64()));
    }
    return null;
}
```

Let the fake gateway answer from a dictionary, so tests can pretend that a payment happened:

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Payments/FakePaymentGateway.cs</code></summary>

```csharp
using System.Collections.Concurrent;
using OneSeat.Core.Payments;

namespace OneSeat.Infrastructure.Payments;

public class FakePaymentGateway : IPaymentGateway
{
    public string KeyId => "fake";

    /// <summary>Tests add entries here to act like a payment whose webhook never arrived.</summary>
    public ConcurrentDictionary<string, CapturedPayment> Captured { get; } = new();

    public Task<string> CreateOrderAsync(string receipt, decimal amount, CancellationToken ct) =>
        Task.FromResult($"order_fake_{receipt}");

    public Task<string> RefundAsync(string paymentId, string idempotencyKey, CancellationToken ct) =>
        Task.FromResult($"rfnd_fake_{idempotencyKey}");

    public Task<CapturedPayment?> FindCapturedAsync(string orderId, CancellationToken ct) =>
        Task.FromResult(Captured.GetValueOrDefault(orderId));
}
```

</details>

The use case reuses `ConfirmAsync`, without an event ID:

```csharp
namespace OneSeat.Core.Payments;

public class ReconcilePayments(IPaymentStore payments, IPaymentGateway gateway)
{
    public async Task<(int Recovered, List<PaymentFailure> Failures)> ExecuteAsync(TimeSpan maxAge, CancellationToken ct)
    {
        var recovered = 0;
        var failures = new List<PaymentFailure>();

        foreach (var payment in await payments.ListWaitingAsync(minAge: TimeSpan.FromMinutes(2), maxAge, limit: 200, ct))
        {
            try
            {
                var captured = await gateway.FindCapturedAsync(payment.OrderId, ct);
                if (captured is null)
                    continue;
                if (await payments.ConfirmAsync(captured, webhookEventId: null, ct)
                    is PaymentOutcome.Confirmed or PaymentOutcome.RefundNeeded)
                    recovered++;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                failures.Add(new PaymentFailure(payment.Id, ex));
            }
        }
        return (recovered, failures);
    }
}
```

Add `ListWaitingAsync` to `IPaymentStore` and `PaymentStore`. It returns payments that are still `created` and in the right age range:

```csharp
public Task<List<Payment>> ListWaitingAsync(TimeSpan minAge, TimeSpan maxAge, int limit, CancellationToken ct) =>
    db.Payments.AsNoTracking()
        .Where(p => p.Status == PaymentStatus.Created
                    && p.CreatedAt < DateTimeOffset.UtcNow - minAge
                    && p.CreatedAt > DateTimeOffset.UtcNow - maxAge)
        .OrderByDescending(p => p.CreatedAt)
        .Take(limit)
        .ToListAsync(ct);
```

```csharp
using OneSeat.Core.Payments;

namespace OneSeat.Worker.Jobs;

public class ReconcileJob(IServiceScopeFactory scopes, ILogger<ReconcileJob> logger)
    : RepeatingJob(scopes, logger, TimeSpan.FromMinutes(5))
{
    private int _runs;

    protected override async Task RunOnceAsync(IServiceProvider services, CancellationToken ct)
    {
        // Recent orders are checked on every run, older ones only on every 12th run, which is once an hour.
        var maxAge = _runs++ % 12 == 0 ? TimeSpan.FromDays(4) : TimeSpan.FromHours(1);

        var (recovered, failures) = await services.GetRequiredService<ReconcilePayments>().ExecuteAsync(maxAge, ct);
        if (recovered > 0)
            Logger.LogWarning("Recovered {Count} payments that had no webhook", recovered);
        foreach (var failure in failures)
            Logger.LogError(failure.Error, "Could not check payment {Id}", failure.Id);
    }
}
```

- **Payments younger than 2 minutes are left alone,** because their webhook is probably on its way.
- **Old payments are checked once an hour, for 4 days.** Razorpay keeps asking banks for 3 days.
- **Nothing can happen twice.** If the webhook and this job arrive together, the second one waits for the lock and finds the payment already handled.

Most orders that stay `created` were never paid. That's normal.

Register `ReconcilePayments` in `AddOneSeat`. This is the worker's complete `Program.cs`:

<details>
<summary>Code: <code>backend/src/OneSeat.Worker/Program.cs</code></summary>

```csharp
using OneSeat.Infrastructure;
using OneSeat.Worker.Consumers;
using OneSeat.Worker.Jobs;

var builder = Host.CreateApplicationBuilder(args);

builder.Services.AddOneSeat(builder.Configuration.GetConnectionString("Default"));
builder.Services.AddPayments(builder.Configuration);
builder.Services.AddMessaging(builder.Configuration);

builder.Services.AddHostedService<HoldCleanupJob>();
builder.Services.AddHostedService<RefundJob>();
builder.Services.AddHostedService<ReconcileJob>();
builder.Services.AddHostedService<OutboxJob>();
builder.Services.AddHostedService<TicketEmailConsumer>();

builder.Build().Run();
```

</details>

## 8. Step 6: Tests

| # | Test | Expected |
|---|---|---|
| 1 | Publish while the broker is down, then again when it's back | The message waits, then is published once |
| 2 | Refund a payment | No message in the outbox |
| 3 | Handle one message while the mail server is down, then twice when it's back | One email |
| 4 | A payment without a webhook, younger than 2 minutes | Nothing happens |
| 5 | The same payment, older than 2 minutes, checked twice | Confirmed once, with one set of tickets |

These tests need no Kafka. Small fake classes stand in for the broker and the mail server:

<details>
<summary>Code: <code>backend/tests/OneSeat.IntegrationTests/MessagingTests.cs</code></summary>

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OneSeat.Core.Messaging;
using OneSeat.Core.Payments;
using OneSeat.Core.Tickets;
using OneSeat.Infrastructure.Payments;

namespace OneSeat.IntegrationTests;

[Collection("api")]
public class MessagingTests(ApiFixture api)
{
    [Fact]
    public async Task A_message_waits_in_the_outbox_until_the_broker_is_back()
    {
        var (bookingId, orderId) = await BookAndStartAsync();
        await api.SendCapturedAsync(orderId, 500m, "pay_" + orderId);
        var broker = new FakeBroker { IsDown = true };

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendPendingAsync(broker));
        Assert.Equal(1, await PendingAsync(bookingId));

        broker.IsDown = false;
        await SendPendingAsync(broker);
        await SendPendingAsync(broker);

        Assert.Equal(0, await PendingAsync(bookingId));
        Assert.Single(broker.Sent, m => OutboxMessage.ReadBookingId(m.Payload) == bookingId);
    }

    [Fact]
    public async Task A_refunded_payment_writes_no_message()
    {
        var (bookingId, orderId) = await BookAndStartAsync();
        await api.SendCapturedAsync(orderId, 1m, "pay_" + orderId);

        Assert.Equal(0, await PendingAsync(bookingId));
    }

    [Fact]
    public async Task The_same_message_twice_sends_one_email()
    {
        var (bookingId, orderId) = await BookAndStartAsync();
        await api.SendCapturedAsync(orderId, 500m, "pay_" + orderId);
        var sender = new FakeSender();
        var messageId = Guid.NewGuid();

        sender.IsDown = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => EmailAsync(sender, messageId, bookingId));
        sender.IsDown = false;
        Assert.True(await EmailAsync(sender, messageId, bookingId));
        Assert.False(await EmailAsync(sender, messageId, bookingId));

        var email = Assert.Single(sender.Sent);
        Assert.Single(email.Tickets);
        Assert.Contains("@example.com", email.To);
    }

    [Fact]
    public async Task Reconciliation_confirms_a_payment_whose_webhook_never_arrived()
    {
        var (bookingId, orderId) = await BookAndStartAsync();
        var gateway = (FakePaymentGateway)api.Services.GetRequiredService<IPaymentGateway>();
        gateway.Captured[orderId] = new CapturedPayment(orderId, "pay_" + orderId, 500m);

        Assert.Equal(0, await ReconcileAsync()); // Too new: the webhook may still be on its way.
        await api.WithDbAsync(db => db.Database.ExecuteSqlAsync(
            $"UPDATE payments SET created_at = now() - interval '3 minutes' WHERE booking_id = {bookingId}"));

        Assert.Equal(1, await ReconcileAsync());
        Assert.Equal(0, await ReconcileAsync());
        Assert.Equal(1, await api.WithDbAsync(db => db.Tickets.CountAsync(t => t.BookingId == bookingId)));
    }

    private async Task<(Guid BookingId, string OrderId)> BookAndStartAsync()
    {
        var (eventId, seatIds) = await api.PublishEventAsync();
        var customer = await api.LogInAsync("customer");
        var bookingId = await customer.BookAsync(eventId, seatIds[..1]).BookedIdAsync();
        return (bookingId, await customer.StartPaymentAsync(bookingId));
    }

    private Task<int> PendingAsync(Guid bookingId) => api.WithDbAsync(async db =>
        (await db.OutboxMessages.Where(m => m.ProcessedAt == null).Select(m => m.Payload).ToListAsync())
        .Count(p => OutboxMessage.ReadBookingId(p) == bookingId));

    private async Task SendPendingAsync(IEventPublisher publisher)
    {
        using var scope = api.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IMessageStore>().SendPendingAsync(publisher, 500, CancellationToken.None);
    }

    private async Task<bool> EmailAsync(IEmailSender sender, Guid messageId, Guid bookingId)
    {
        using var scope = api.Services.CreateScope();
        var services = scope.ServiceProvider;
        return await new SendTicketEmail(
                services.GetRequiredService<IMessageStore>(), services.GetRequiredService<ITicketStore>(), sender)
            .ExecuteAsync(messageId, bookingId, CancellationToken.None);
    }

    private async Task<int> ReconcileAsync()
    {
        using var scope = api.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<ReconcilePayments>()
            .ExecuteAsync(TimeSpan.FromHours(1), CancellationToken.None)).Recovered;
    }

    private class FakeBroker : IEventPublisher
    {
        public bool IsDown { get; set; }
        public List<OutboxMessage> Sent { get; } = [];

        public Task PublishAsync(OutboxMessage message, CancellationToken ct)
        {
            if (IsDown) throw new InvalidOperationException("Broker is down.");
            Sent.Add(message);
            return Task.CompletedTask;
        }
    }

    private class FakeSender : IEmailSender
    {
        public bool IsDown { get; set; }
        public List<TicketEmail> Sent { get; } = [];

        public Task SendTicketsAsync(TicketEmail email, CancellationToken ct)
        {
            if (IsDown) throw new InvalidOperationException("Mail server is down.");
            Sent.Add(email);
            return Task.CompletedTask;
        }
    }
}
```

</details>

## 9. Step 7: Failure drills

Do these by hand and write down what you see. They make good interview stories.

| # | Do this | You should see |
|---|---|---|
| 1 | `docker compose stop kafka`, then pay for a booking | The booking is confirmed and the tickets are in the app. The message waits in the outbox |
| 2 | `docker compose start kafka` | The email arrives without any help |
| 3 | `docker compose stop mailpit`, then pay | The worker logs an error every 10 seconds |
| 4 | `docker compose start mailpit` | The email arrives once |
| 5 | Stop the worker, pay for 3 bookings, start it again | 3 emails |
| 6 | Turn the webhook off in Razorpay, then pay | The booking is confirmed within about 7 minutes |

Turn the webhook on again after the last one.

## 10. Step 8: Deploy

In `compose.prod.yaml`, give the worker three more settings:

```yaml
  worker:
    image: oneseat-worker
    build: { context: ., target: worker }
    environment:
      <<: *app
      Kafka__BootstrapServers: kafka:9092
      Smtp__Host: mailpit
      Smtp__Port: "1025"
    depends_on:
      migrate: { condition: service_completed_successfully }
    restart: unless-stopped
```

Add two services, and the volume `kafka-data:` at the bottom of the file:

```yaml
  kafka:
    image: apache/kafka:4.3.2
    environment:
      KAFKA_NODE_ID: 1
      KAFKA_PROCESS_ROLES: broker,controller
      KAFKA_LISTENERS: PLAINTEXT://:9092,CONTROLLER://:9093
      KAFKA_ADVERTISED_LISTENERS: PLAINTEXT://kafka:9092
      KAFKA_CONTROLLER_LISTENER_NAMES: CONTROLLER
      KAFKA_LISTENER_SECURITY_PROTOCOL_MAP: CONTROLLER:PLAINTEXT,PLAINTEXT:PLAINTEXT
      KAFKA_CONTROLLER_QUORUM_VOTERS: 1@localhost:9093
      KAFKA_OFFSETS_TOPIC_REPLICATION_FACTOR: 1
      KAFKA_TRANSACTION_STATE_LOG_REPLICATION_FACTOR: 1
      KAFKA_TRANSACTION_STATE_LOG_MIN_ISR: 1
      KAFKA_GROUP_INITIAL_REBALANCE_DELAY_MS: 0
      KAFKA_NUM_PARTITIONS: 3
      KAFKA_LOG_DIRS: /var/lib/kafka/data
      KAFKA_HEAP_OPTS: -Xms512m -Xmx512m
    volumes: ["kafka-data:/var/lib/kafka/data"]
    restart: unless-stopped

  mailpit:
    image: axllent/mailpit
    ports: ["127.0.0.1:8025:8025"]
    restart: unless-stopped
```

- **`kafka:9092` is the address inside Docker.** The dev setup uses `localhost:9092`, because there your worker runs outside Docker.
- **The volume matters.** Without it, recreating the container loses messages that were published but not yet handled.
- **Kafka creates the topic with the first message.** Until then, the worker logs that the topic is missing, and tries again.

**Keep Mailpit on the public demo.** Anyone can register with any address, so with a real mail server, strangers could make your app send email to other people. Customers still see their tickets in the app. To look at the inbox, open a tunnel with `ssh -L 8025:localhost:8025 USER@SERVER` and visit <http://localhost:8025>.

## 11. Done when

- [ ] All tests pass, and you did all six drills.
- [ ] A confirmed booking always leads to exactly one email in Mailpit, unless you crashed the worker on purpose.
- [ ] Stopping Kafka never affects booking or paying.
- [ ] The deployed worker sends emails too.
- [ ] You can explain why messages may be sent twice, and why that's harmless.

## 12. Common mistakes

| Problem | Cause | Fix |
|---|---|---|
| An email is lost after a crash | The message was published directly, or its ID was saved before sending | Use the outbox, and save the ID after sending |
| One broken message blocks everything | It throws every time and is delivered again | Log and skip messages that can never work |
| The outbox rows stay locked for minutes when Kafka is down | The Kafka client waits 5 minutes by default | Set `MessageTimeoutMs`, as in the publisher |
| The worker can't reach Kafka inside Docker | Kafka advertises `localhost` | Set `KAFKA_ADVERTISED_LISTENERS`, as in the compose file |
| Kafka doesn't start after you change one setting | If you set any option, the image drops all its defaults | Set every option from the example |
| `cannot convert from 'MimeKit.MimeMessage'` | MailKit 5 moved this method | Add `using MailKit;` |
| Reconciliation never gets past one order | An old order from the fake gateway fails every time | Catch errors per payment, as in `ReconcilePayments` |

## 13. Questions to be ready for

- **Why an outbox?** The database and Kafka can't share a transaction. Without the outbox, a crash can save one and lose the other.
- **Can a message be sent twice?** Yes. That's called at-least-once delivery. The consumer saves the IDs of handled messages and skips repeats.
- **Is exactly-once possible here?** Not for email, because the mail server can't join a transaction. You choose between maybe twice and maybe never.
- **Why is the booking ID the message key?** Messages with the same key stay in order. That matters once a booking has more than one message.
- **Do you really need Kafka for this?** No. The worker could send the email straight from the outbox. Kafka is here to practise event-driven design, and it lets you add consumers without touching the booking code. Say this openly, because interviewers like honest trade-offs.
- **What if the webhook and the reconciliation job run together?** They use the same method and the same lock, so the second finds the work already done.

Next: [Milestone 5: Proof](./MILESTONE-5-PROOF.md)
