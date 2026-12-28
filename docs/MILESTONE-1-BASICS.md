# Milestone 1: Basics

When this milestone is done, an organiser can create a venue and publish an event, and anyone can open the event and see its seats. Nobody can book yet. That comes in [milestone 2](./MILESTONE-2-BOOKING.md).

The whole design is in [ARCHITECTURE.md](../ARCHITECTURE.md), and the tools are in [SETUP.md](../SETUP.md).

These docs use `OneSeat` for .NET projects and namespaces, `oneseat` for the database and its user, and `oneseat-web` for the Angular app.

## Contents

1. [Scope](#1-scope)
2. [Flow](#2-flow)
3. [How the code is organised](#3-how-the-code-is-organised)
4. [Step 1: Database](#4-step-1-database)
5. [Step 2: Error responses](#5-step-2-error-responses)
6. [Step 3: Accounts](#6-step-3-accounts)
7. [Step 4: Venues](#7-step-4-venues)
8. [Step 5: Events and publishing](#8-step-5-events-and-publishing)
9. [Step 6: Integration tests](#9-step-6-integration-tests)
10. [Step 7: Angular](#10-step-7-angular)
11. [API](#11-api)
12. [Done when](#12-done-when)
13. [Common mistakes](#13-common-mistakes)
14. [Questions to be ready for](#14-questions-to-be-ready-for)
15. [Update ARCHITECTURE.md](#15-update-architecturemd)

Use one branch and one pull request per step, and merge only when CI is green.

## 1. Scope

| In this milestone | Not yet |
|---|---|
| Register and log in as a customer or an organiser | Password reset, refresh tokens |
| Venues with sections, rows and numbered seats | Editing or deleting a venue |
| Draft events, and publishing with one price per section | Changing or cancelling an event |
| A public event list and seat map | Holding seats, paying, tickets |
| The first migration, and tests on real PostgreSQL | |

## 2. Flow

```mermaid
flowchart TD
    login["Organiser registers<br/>and logs in"] --> venue["Creates a venue with<br/>sections, rows and seats"]
    venue --> draft["Creates a draft event"]
    draft --> publish["Publishes it with one<br/>price per section"]
    publish --> valid{"Own draft, and a price<br/>for every section?"}
    valid -->|"No"| error["400, 404 or 409.<br/>Nothing is saved"]
    valid -->|"Yes"| rows["Creates one event_seats<br/>row per seat"]
    rows --> list["Event appears in<br/>the public list"]
    list --> map["Anyone can open<br/>the seat map"]
```

Publishing copies the venue's seats into `event_seats`. From then on, each row is one sellable seat with its own price and status. The booking lock in milestone 2 depends on that.

## 3. How the code is organised

Every feature has the same four parts:

| Part | Project | Example | Job |
|---|---|---|---|
| Controller | `OneSeat.Api` | `EventsController` | Checks the token and the input, returns a status code |
| Use case | `OneSeat.Core` | `PublishEvent` | Applies the rules |
| Store interface | `OneSeat.Core` | `IEventStore` | Says what the use case needs from the database |
| Store | `OneSeat.Infrastructure` | `EventStore` | Does it with EF Core |

This is how a publish request moves through them:

```mermaid
sequenceDiagram
    autonumber
    participant W as Browser
    participant C as EventsController
    participant U as PublishEvent
    participant S as EventStore
    participant D as PostgreSQL

    W->>C: POST /events/{id}/publish
    C->>C: Check the token and the role
    C->>U: Event ID, organiser ID, prices
    U->>S: Load the event and the venue's seats
    U->>U: Check the owner and the prices
    U->>S: Publish with these seats
    S->>D: Begin, set status to published if it's a draft
    alt It was a draft
        S->>D: Insert one row per seat, commit
        C-->>W: 200
    else It was already published
        S->>D: Roll back
        C-->>W: 409
    end
```

A plain read has no rules to apply, so its controller can call the store interface directly.

## 4. Step 1: Database

### Start PostgreSQL

Do steps 6 and 7 of [SETUP.md](../SETUP.md) if you skipped them, using `oneseat` for the user and the database. Then check the connection:

```bash
docker compose up -d --wait
docker compose exec postgres psql -U oneseat -d oneseat -c "select version();"
```

### Add two packages

```bash
dotnet add backend/src/OneSeat.Infrastructure package EFCore.NamingConventions --version "10.*"
dotnet add backend/src/OneSeat.Infrastructure package Microsoft.EntityFrameworkCore.Relational --version "10.*"
```

- **`EFCore.NamingConventions`** names tables and columns `event_seats` instead of `EventSeats`. The SQL in later milestones expects this. Add it before the first migration, because switching later renames everything.
- **`Microsoft.EntityFrameworkCore.Relational`** keeps EF Core on the same version in every project. Without it, a later build warns about conflicting versions (`MSB3277`).

### Create the entities

These are plain classes in `OneSeat.Core`, with no EF Core code:

| Entity | Folder | Properties besides `Id` |
|---|---|---|
| `User` | `Users/` | `Email`, `PasswordHash`, `Role`, `CreatedAt` |
| `Venue` | `Venues/` | `OrganiserId`, `Name`, `City`, `CreatedAt` |
| `Seat` | `Venues/` | `VenueId`, `Section`, `RowLabel`, `SeatNumber` |
| `Event` | `Events/` | `VenueId`, `OrganiserId`, `Title`, `StartsAt`, `Status`, `CreatedAt` |
| `EventSeat` | `Events/` | `EventId`, `SeatId`, `Price`, `Status` |

For example, `Events/Event.cs`:

```csharp
namespace OneSeat.Core.Events;

public class Event
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid VenueId { get; set; }
    public Guid OrganiserId { get; set; }
    public required string Title { get; set; }
    public DateTimeOffset StartsAt { get; set; }
    public string Status { get; set; } = EventStatus.Draft;
    public DateTimeOffset CreatedAt { get; set; }
}

public static class EventStatus
{
    public const string Draft = "draft";
    public const string Published = "published";
}
```

`User` and `EventSeat` also have constants, for the roles and the seat statuses:

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Users/User.cs</code></summary>

```csharp
namespace OneSeat.Core.Users;

public class User
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public required string Email { get; set; }
    public required string PasswordHash { get; set; }
    public required string Role { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public static class Roles
{
    public const string Customer = "customer";
    public const string Organiser = "organiser";
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Events/EventSeat.cs</code></summary>

```csharp
namespace OneSeat.Core.Events;

public class EventSeat
{
    public Guid Id { get; set; } = Guid.CreateVersion7();
    public Guid EventId { get; set; }
    public Guid SeatId { get; set; }
    public decimal Price { get; set; }
    public string Status { get; set; } = SeatStatus.Available;
}

public static class SeatStatus
{
    public const string Available = "available";
    public const string Held = "held";
    public const string Sold = "sold";
}
```

</details>

Follow the same rules everywhere:

- **IDs:** `Guid.CreateVersion7()`, created by the app.
- **Money:** `decimal`, never `double`.
- **Times:** `DateTimeOffset`, always in UTC.
- **Statuses:** lowercase text with a constant for each value. The SQL in milestone 2 compares them as text.

### Configure the tables

Add one configuration class per entity in `Infrastructure/Persistence/Configurations`:

| Table | Unique | Foreign keys | Other |
|---|---|---|---|
| `users` | `email` | | |
| `venues` | | `users` | |
| `seats` | `venue_id`, `section`, `row_label`, `seat_number` | `venues` | |
| `events` | | `venues`, `users` | |
| `event_seats` | `event_id`, `seat_id` | `events`, `seats` | `price` is `numeric(10,2)` |

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Persistence/Configurations/EventSeatConfiguration.cs</code></summary>

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using OneSeat.Core.Events;
using OneSeat.Core.Venues;

namespace OneSeat.Infrastructure.Persistence.Configurations;

public class EventSeatConfiguration : IEntityTypeConfiguration<EventSeat>
{
    public void Configure(EntityTypeBuilder<EventSeat> b)
    {
        b.Property(x => x.Price).HasPrecision(10, 2);
        b.HasIndex(x => new { x.EventId, x.SeatId }).IsUnique();
        b.HasOne<Event>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<Seat>().WithMany().HasForeignKey(x => x.SeatId).OnDelete(DeleteBehavior.Restrict);
    }
}
```

</details>

For every `CreatedAt`, let the database fill in the time:

```csharp
b.Property(x => x.CreatedAt).HasDefaultValueSql("now()");
```

### Register everything in one place

The API and the worker both need the database, so put the registration in `OneSeat.Infrastructure`. If you already registered `AppDbContext` in `Program.cs`, move it here. Add the store and use case lines as you build each one.

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Persistence/AppDbContext.cs</code></summary>

```csharp
using Microsoft.EntityFrameworkCore;
using OneSeat.Core.Events;
using OneSeat.Core.Users;
using OneSeat.Core.Venues;

namespace OneSeat.Infrastructure.Persistence;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Venue> Venues => Set<Venue>();
    public DbSet<Seat> Seats => Set<Seat>();
    public DbSet<Event> Events => Set<Event>();
    public DbSet<EventSeat> EventSeats => Set<EventSeat>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/DependencyInjection.cs</code></summary>

```csharp
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OneSeat.Core.Events;
using OneSeat.Core.Users;
using OneSeat.Core.Venues;
using OneSeat.Infrastructure.Persistence;

namespace OneSeat.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddOneSeat(this IServiceCollection services, string? connectionString)
    {
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("ConnectionStrings:Default is missing.");

        services.AddDbContext<AppDbContext>(o => o
            .UseNpgsql(connectionString)
            .UseSnakeCaseNamingConvention());

        services.AddScoped<IUserStore, UserStore>();
        services.AddScoped<IVenueStore, VenueStore>();
        services.AddScoped<IEventStore, EventStore>();

        services.AddScoped<CreateVenue>();
        services.AddScoped<CreateEvent>();
        services.AddScoped<PublishEvent>();
        return services;
    }
}
```

</details>

In the API's `Program.cs`, right after `CreateBuilder`:

```csharp
builder.Services.AddOneSeat(builder.Configuration.GetConnectionString("Default"));
```

### Create and apply the first migration

Use this command instead of the one in section 12 of SETUP.md. It keeps migrations next to the `DbContext`.

```bash
dotnet ef migrations add Initial --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api --output-dir Persistence/Migrations
```

Read the generated file before you apply it. It should have **5 tables, 3 unique indexes, 6 foreign keys** and one `numeric(10,2)` column.

```bash
dotnet ef database update --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api
docker compose exec postgres psql -U oneseat -d oneseat -c "\dt" -c "\d event_seats"
```

**Check:** the table is called `event_seats`, and `\d` lists both foreign keys.

## 5. Step 2: Error responses

Use cases throw one of three exceptions, and one class in the API turns them into standard problem details responses. Controllers then need no `try` blocks.

| Exception | Status | Use it for |
|---|---|---|
| `InvalidInputException` | 400 | Input that breaks a rule |
| `NotFoundException` | 404 | Something that doesn't exist, or belongs to someone else |
| `ConflictException` | 409 | Something that isn't possible in the current state |

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Errors.cs</code></summary>

```csharp
namespace OneSeat.Core;

public class InvalidInputException(string message) : Exception(message);

public class NotFoundException(string message) : Exception(message);

public class ConflictException(string message) : Exception(message);
```

</details>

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

        context.Response.StatusCode = status.Value;
        return await problems.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context,
            ProblemDetails = new ProblemDetails { Status = status, Title = exception.Message }
        });
    }
}
```

</details>

Returning `404` for someone else's event is deliberate. A `403` would confirm that the ID exists.

## 6. Step 3: Accounts

### Rules

**Register**

- Trim the email and make it lowercase, so `A@x.com` and `a@x.com` are one account.
- Require at least 12 characters in the password, and store only the hash from `PasswordHasher<User>`.
- Accept only the roles `customer` and `organiser`.
- Let the unique index catch duplicates. If you check first and insert later, two requests at the same moment can both pass the check.

**Log in**

- Return the same `401` message for an unknown email and a wrong password.
- Return a token that lasts 60 minutes and holds two claims: `sub` (the user ID) and `role`.

### Code

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Users/IUserStore.cs</code></summary>

```csharp
namespace OneSeat.Core.Users;

public interface IUserStore
{
    Task<User?> FindByEmailAsync(string email, CancellationToken ct);

    /// <summary>Returns false when the email is already registered.</summary>
    Task<bool> TryAddAsync(User user, CancellationToken ct);
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Infrastructure/Persistence/UserStore.cs</code></summary>

```csharp
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OneSeat.Core.Users;

namespace OneSeat.Infrastructure.Persistence;

public class UserStore(AppDbContext db) : IUserStore
{
    public Task<User?> FindByEmailAsync(string email, CancellationToken ct) =>
        db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Email == email, ct);

    public async Task<bool> TryAddAsync(User user, CancellationToken ct)
    {
        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex)
            when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Api/Auth/TokenService.cs</code></summary>

```csharp
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using OneSeat.Core.Users;

namespace OneSeat.Api.Auth;

public class TokenService(IConfiguration config)
{
    public const string Issuer = "oneseat";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(60);

    public (string Token, DateTimeOffset ExpiresAt) Create(User user)
    {
        var expiresAt = DateTimeOffset.UtcNow.Add(Lifetime);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = Issuer,
            Expires = expiresAt.UtcDateTime,
            Subject = new ClaimsIdentity([new Claim("sub", user.Id.ToString()), new Claim("role", user.Role)]),
            SigningCredentials = new SigningCredentials(SigningKey(config), SecurityAlgorithms.HmacSha256)
        });
        return (token, expiresAt);
    }

    public static SymmetricSecurityKey SigningKey(IConfiguration config)
    {
        var key = config["Jwt:Key"];
        if (key is null || key.Length < 32)
            throw new InvalidOperationException("Jwt:Key is missing or shorter than 32 characters.");
        return new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key));
    }
}

public static class CurrentUser
{
    public static Guid UserId(this ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue("sub")!);
}
```

</details>

<details>
<summary>Code: <code>backend/src/OneSeat.Api/Auth/AuthController.cs</code></summary>

```csharp
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using OneSeat.Core;
using OneSeat.Core.Users;

namespace OneSeat.Api.Auth;

public record RegisterRequest(
    [Required, EmailAddress, StringLength(254)] string Email,
    [Required, StringLength(100, MinimumLength = 12)] string Password,
    [Required] string Role);

public record LoginRequest([Required] string Email, [Required] string Password);

[ApiController]
[Route("api/v1/auth")]
public class AuthController(IUserStore users, IPasswordHasher<User> hasher, TokenService tokens) : ControllerBase
{
    [HttpPost("register")]
    public async Task<IActionResult> Register(RegisterRequest request, CancellationToken ct)
    {
        if (request.Role is not (Roles.Customer or Roles.Organiser))
            throw new InvalidInputException("Role must be 'customer' or 'organiser'.");

        var user = new User { Email = Normalise(request.Email), PasswordHash = "", Role = request.Role };
        user.PasswordHash = hasher.HashPassword(user, request.Password);

        if (!await users.TryAddAsync(user, ct))
            throw new ConflictException("This email is already registered.");

        return StatusCode(StatusCodes.Status201Created, new { user.Id, user.Email, user.Role });
    }

    [HttpPost("login")]
    public async Task<IActionResult> LogIn(LoginRequest request, CancellationToken ct)
    {
        var user = await users.FindByEmailAsync(Normalise(request.Email), ct);
        if (user is null ||
            hasher.VerifyHashedPassword(user, user.PasswordHash, request.Password) == PasswordVerificationResult.Failed)
            return Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Wrong email or password.");

        var (accessToken, expiresAt) = tokens.Create(user);
        return Ok(new { accessToken, expiresAt, user.Role });
    }

    private static string Normalise(string email) => email.Trim().ToLowerInvariant();
}
```

</details>

This is the complete `Program.cs` at the end of this milestone:

<details>
<summary>Code: <code>backend/src/OneSeat.Api/Program.cs</code></summary>

```csharp
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using OneSeat.Api;
using OneSeat.Api.Auth;
using OneSeat.Core.Users;
using OneSeat.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOneSeat(builder.Configuration.GetConnectionString("Default"));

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

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHealthChecks("/api/health");

app.Run();
```

</details>

`MapInboundClaims = false` matters. Without it, ASP.NET Core renames `sub` and `role`, and `User.UserId()` finds nothing.

### Try it

First set the API port to 5080, as shown in step 5 of SETUP.md. Then put this in `backend/src/OneSeat.Api/OneSeat.Api.http`. Visual Studio and Rider can run it directly, and VS Code needs the REST Client extension.

```http
@api = http://localhost:5080/api/v1

### Register
POST {{api}}/auth/register
Content-Type: application/json

{ "email": "organiser@example.com", "password": "correct-horse-battery", "role": "organiser" }

### Log in, then copy the accessToken
POST {{api}}/auth/login
Content-Type: application/json

{ "email": "organiser@example.com", "password": "correct-horse-battery" }
```

**Check:** registering twice gives `201`, then `409`. A wrong password gives `401`.

## 7. Step 4: Venues

Write this one yourself, using the four parts from [section 3](#3-how-the-code-is-organised). Step 5 has a complete example to compare with.

The organiser describes the rows, and the server creates the seats, numbered from 1:

```json
{
  "name": "Town Hall",
  "city": "Shillong",
  "sections": [
    { "name": "Front", "rows": [{ "label": "A", "seats": 10 }, { "label": "B", "seats": 12 }] },
    { "name": "Back", "rows": [{ "label": "C", "seats": 14 }] }
  ]
}
```

Rules for `CreateVenue`:

- Every section needs at least one row, and every row at least one seat.
- Section names are different, and row labels are different within a section.
- A venue has at most 2,000 seats.
- The venue and all its seats are saved together, or not at all. One `SaveChangesAsync` does that.

Keep these names, because the tests in the next step use them:

```csharp
public record RowSpec(string Label, int Seats);

public record SectionSpec(string Name, IReadOnlyList<RowSpec> Rows);

// In CreateVenue: checks the rules and returns one Seat per place, without touching the database.
public static List<Seat> BuildSeats(Guid venueId, IReadOnlyList<SectionSpec> sections)
```

`VenueStore` implements this interface:

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Venues/IVenueStore.cs</code></summary>

```csharp
namespace OneSeat.Core.Venues;

public record VenueSummary(Guid Id, string Name, string City, IReadOnlyList<string> Sections, int SeatCount);

public interface IVenueStore
{
    Task AddAsync(Venue venue, IReadOnlyList<Seat> seats, CancellationToken ct);
    Task<Venue?> FindAsync(Guid id, CancellationToken ct);
    Task<List<Seat>> ListSeatsAsync(Guid venueId, CancellationToken ct);
    Task<List<VenueSummary>> ListByOrganiserAsync(Guid organiserId, CancellationToken ct);
}
```

</details>

Also add `GET /venues`. It returns the organiser's own venues with their section names, which the publish form needs.

**Check:** the example creates 36 rows in `seats`.

## 8. Step 5: Events and publishing

### Create a draft

`CreateEvent` checks that the venue belongs to this organiser and that the start time is in the future. Then it saves the time in UTC:

```csharp
StartsAt = startsAt.ToUniversalTime()
```

PostgreSQL's .NET driver refuses any other offset, such as `+05:30`.

### Publish

This is the complete example for the four parts. `EventStore` implements this interface:

<details>
<summary>Code: <code>backend/src/OneSeat.Core/Events/IEventStore.cs</code></summary>

```csharp
namespace OneSeat.Core.Events;

public record EventSummary(
    Guid Id, string Title, DateTimeOffset StartsAt, string Status, Guid VenueId, string VenueName, string City);

public record SeatMapEntry(Guid Id, string Section, string Row, int Number, decimal Price, string Status);

public interface IEventStore
{
    Task AddAsync(Event ev, CancellationToken ct);
    Task<Event?> FindAsync(Guid id, CancellationToken ct);
    Task<List<EventSummary>> ListUpcomingAsync(CancellationToken ct);
    Task<List<EventSummary>> ListByOrganiserAsync(Guid organiserId, CancellationToken ct);
    Task<List<SeatMapEntry>> GetSeatMapAsync(Guid eventId, CancellationToken ct);

    /// <summary>Returns false when the event is no longer a draft.</summary>
    Task<bool> TryPublishAsync(Guid eventId, IReadOnlyList<EventSeat> seats, CancellationToken ct);
}
```

</details>

The use case checks the owner and the prices:

```csharp
using OneSeat.Core.Venues;

namespace OneSeat.Core.Events;

public record SectionPrice(string Section, decimal Price);

public class PublishEvent(IEventStore events, IVenueStore venues)
{
    public async Task ExecuteAsync(
        Guid eventId, Guid organiserId, IReadOnlyList<SectionPrice> prices, CancellationToken ct)
    {
        var ev = await events.FindAsync(eventId, ct);
        if (ev is null || ev.OrganiserId != organiserId)
            throw new NotFoundException("Event not found.");

        var seats = await venues.ListSeatsAsync(ev.VenueId, ct);
        var eventSeats = BuildSeats(ev.Id, seats, prices);

        if (!await events.TryPublishAsync(ev.Id, eventSeats, ct))
            throw new ConflictException("This event is already published.");
    }

    public static List<EventSeat> BuildSeats(
        Guid eventId, IReadOnlyList<Seat> seats, IReadOnlyList<SectionPrice> prices)
    {
        var sections = seats.Select(s => s.Section).ToHashSet();
        if (prices.Count != sections.Count || !sections.SetEquals(prices.Select(p => p.Section)))
            throw new InvalidInputException("Give exactly one price for each section.");
        if (prices.Any(p => p.Price < 1 || decimal.Round(p.Price, 2) != p.Price))
            throw new InvalidInputException("A price must be at least 1.00, with no more than 2 decimal places.");

        var priceOf = prices.ToDictionary(p => p.Section, p => p.Price);
        return seats
            .Select(s => new EventSeat { EventId = eventId, SeatId = s.Id, Price = priceOf[s.Section] })
            .ToList();
    }
}
```

The store does the status change and the inserts in one transaction:

```csharp
public async Task<bool> TryPublishAsync(Guid eventId, IReadOnlyList<EventSeat> seats, CancellationToken ct)
{
    await using var tx = await db.Database.BeginTransactionAsync(ct);

    // The status check is part of the UPDATE, so two publish requests can't both succeed.
    var updated = await db.Events
        .Where(e => e.Id == eventId && e.Status == EventStatus.Draft)
        .ExecuteUpdateAsync(set => set.SetProperty(e => e.Status, EventStatus.Published), ct);
    if (updated == 0)
        return false;

    db.EventSeats.AddRange(seats);
    await db.SaveChangesAsync(ct);
    await tx.CommitAsync(ct);
    return true;
}
```

The `Status == EventStatus.Draft` check is part of the `UPDATE`. If two publish requests arrive together, the second one waits for the first, finds no draft and returns `false`. You'll use the same idea for cancelling and refunds.

The controller only connects the parts:

```csharp
public record PublishEventRequest([Required] IReadOnlyList<SectionPrice> Prices);
```

```csharp
[HttpPost("{id:guid}/publish")]
[Authorize(Roles = Roles.Organiser)]
public async Task<IActionResult> Publish(Guid id, PublishEventRequest request, CancellationToken ct)
{
    await publishEvent.ExecuteAsync(id, User.UserId(), request.Prices, ct);
    return Ok(new { Id = id, Status = EventStatus.Published });
}
```

### Public pages

- `GET /events` returns published events that haven't started, soonest first.
- `GET /events/{id}/seats` returns the seat map. A draft gives `404`.
- `GET /events/mine` returns the organiser's own events, including drafts.

The seat map joins two tables:

```csharp
public Task<List<SeatMapEntry>> GetSeatMapAsync(Guid eventId, CancellationToken ct) =>
    (from es in db.EventSeats
     join s in db.Seats on es.SeatId equals s.Id
     where es.EventId == eventId
     orderby s.Section, s.RowLabel, s.SeatNumber
     select new SeatMapEntry(es.Id, s.Section, s.RowLabel, s.SeatNumber, es.Price, es.Status)).ToListAsync(ct);
```

### Unit tests

The price rules need no database, so test them directly. Cover a missing section, an unknown section, a section priced twice, and prices of `0`, `-5` and `10.005`.

<details>
<summary>Code: <code>backend/tests/OneSeat.UnitTests/PublishEventTests.cs</code></summary>

```csharp
using OneSeat.Core;
using OneSeat.Core.Events;
using OneSeat.Core.Venues;

namespace OneSeat.UnitTests;

public class PublishEventTests
{
    private static readonly List<Seat> Seats = CreateVenue.BuildSeats(Guid.NewGuid(),
        [new SectionSpec("Front", [new RowSpec("A", 2)]), new SectionSpec("Back", [new RowSpec("B", 3)])]);

    [Fact]
    public void Each_seat_gets_the_price_of_its_section()
    {
        var result = PublishEvent.BuildSeats(Guid.NewGuid(), Seats, [new("Front", 900m), new("Back", 500m)]);

        Assert.Equal(5, result.Count);
        Assert.Equal(2, result.Count(s => s.Price == 900m));
        Assert.All(result, s => Assert.Equal(SeatStatus.Available, s.Status));
    }

    [Fact]
    public void A_missing_section_is_rejected() => AssertRejected(new SectionPrice("Front", 900m));

    [Fact]
    public void An_unknown_section_is_rejected() => AssertRejected(new("Front", 900m), new("Balcony", 500m));

    [Fact]
    public void A_section_priced_twice_is_rejected() => AssertRejected(new("Front", 900m), new("Front", 800m));

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(10.005)]
    public void A_bad_price_is_rejected(double price) => AssertRejected(new("Front", (decimal)price), new("Back", 500m));

    private static void AssertRejected(params SectionPrice[] prices) =>
        Assert.Throws<InvalidInputException>(() => PublishEvent.BuildSeats(Guid.NewGuid(), Seats, prices));
}
```

</details>

## 9. Step 6: Integration tests

These tests run the real API against a real PostgreSQL that Testcontainers starts in Docker. Every later milestone uses the same fixture.

```csharp
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OneSeat.Infrastructure.Persistence;
using Testcontainers.PostgreSql;

namespace OneSeat.IntegrationTests;

public class ApiFixture : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18-alpine").Build();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Default", _postgres.GetConnectionString());
        builder.UseSetting("Jwt:Key", "only-for-tests-0123456789-0123456789");
    }

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await WithDbAsync(db => db.Database.MigrateAsync());
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
    }

    public async Task WithDbAsync(Func<AppDbContext, Task> action)
    {
        using var scope = Services.CreateScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    public async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> action)
    {
        using var scope = Services.CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}

[CollectionDefinition("api")]
public class ApiCollection : ICollectionFixture<ApiFixture>;
```

`UseSetting` replaces your local settings, so tests can never touch your development database, and CI needs no secrets.

Small helpers keep the tests short:

<details>
<summary>Code: <code>backend/tests/OneSeat.IntegrationTests/TestData.cs</code></summary>

```csharp
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace OneSeat.IntegrationTests;

public static class TestData
{
    public static async Task<HttpClient> LogInAsync(this ApiFixture api, string role)
    {
        var client = api.CreateClient();
        var account = new { email = $"{Guid.NewGuid():N}@example.com", password = "correct-horse-battery", role };

        (await client.PostAsJsonAsync("/api/v1/auth/register", account)).EnsureSuccessStatusCode();
        var login = await (await client.PostAsJsonAsync("/api/v1/auth/login", account)).ReadJsonAsync();

        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", login.GetProperty("accessToken").GetString());
        return client;
    }

    /// <summary>Creates a venue with one section and one row, then publishes an event there.</summary>
    public static async Task<(Guid EventId, Guid[] SeatIds)> PublishEventAsync(this ApiFixture api, int seats = 4)
    {
        var organiser = await api.LogInAsync("organiser");
        var eventId = await organiser.CreateDraftAsync(seats);

        (await organiser.PostAsJsonAsync($"/api/v1/events/{eventId}/publish",
            new { prices = new[] { new { section = "Main", price = 500m } } })).EnsureSuccessStatusCode();

        var map = await (await organiser.GetAsync($"/api/v1/events/{eventId}/seats")).ReadJsonAsync();
        return (eventId, map.GetProperty("seats").EnumerateArray().Select(s => s.GetProperty("id").GetGuid()).ToArray());
    }

    public static async Task<Guid> CreateDraftAsync(this HttpClient organiser, int seats = 4)
    {
        var venue = await (await organiser.PostAsJsonAsync("/api/v1/venues", new
        {
            name = "Town Hall",
            city = "Shillong",
            sections = new[] { new { name = "Main", rows = new[] { new { label = "A", seats } } } }
        })).ReadJsonAsync();

        var draft = await (await organiser.PostAsJsonAsync("/api/v1/events", new
        {
            venueId = venue.GetProperty("id").GetGuid(),
            title = "Winter Concert",
            startsAt = DateTimeOffset.UtcNow.AddDays(30)
        })).ReadJsonAsync();
        return draft.GetProperty("id").GetGuid();
    }

    public static async Task<JsonElement> ReadJsonAsync(this HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
```

</details>

Write at least these tests:

| Test | Expected |
|---|---|
| Publish an event with 7 seats | 7 `available` rows with the right price |
| Send 5 publish requests at once | One `200` and four `409` |
| Publish another organiser's event | `404` |
| Create a venue as a customer | `403` |
| Register the same email twice, once in capitals | `201`, then `409` |
| Insert the same seat twice for one event, directly in the database | The unique index rejects it |
| Call `GET /venues` without a token | `401` |
| Open the seat map of a draft | `404` |
| Create an event at `19:00+05:30` | The response shows `13:30` UTC |

These are the finished tests. Read them before you write the endpoints, because they show exactly what each one must return.

<details>
<summary>Code: <code>backend/tests/OneSeat.IntegrationTests/BasicsTests.cs</code></summary>

```csharp
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OneSeat.Core.Events;

namespace OneSeat.IntegrationTests;

[Collection("api")]
public class BasicsTests(ApiFixture api)
{
    private static readonly object MainPrice = new { prices = new[] { new { section = "Main", price = 500m } } };

    [Fact]
    public async Task Publishing_creates_one_available_seat_per_venue_seat()
    {
        var (eventId, seatIds) = await api.PublishEventAsync(seats: 7);

        Assert.Equal(7, seatIds.Length);
        Assert.Equal(7, await api.WithDbAsync(db =>
            db.EventSeats.CountAsync(s => s.EventId == eventId && s.Status == "available" && s.Price == 500m)));
    }

    [Fact]
    public async Task Two_publish_requests_at_once_publish_only_once()
    {
        var organiser = await api.LogInAsync("organiser");
        var eventId = await organiser.CreateDraftAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ =>
            organiser.PostAsJsonAsync($"/api/v1/events/{eventId}/publish", MainPrice)));

        Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
        Assert.Equal(4, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
    }

    [Fact]
    public async Task An_organiser_cannot_publish_someone_elses_event()
    {
        var eventId = await (await api.LogInAsync("organiser")).CreateDraftAsync();
        var other = await api.LogInAsync("organiser");

        var response = await other.PostAsJsonAsync($"/api/v1/events/{eventId}/publish", MainPrice);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_customer_cannot_create_a_venue()
    {
        var customer = await api.LogInAsync("customer");

        var response = await customer.PostAsJsonAsync("/api/v1/venues", new { name = "X", city = "Y", sections = Array.Empty<object>() });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task The_same_email_cannot_register_twice()
    {
        var client = api.CreateClient();
        var email = $"{Guid.NewGuid():N}@example.com";
        object Account(string e) => new { email = e, password = "correct-horse-battery", role = "customer" };

        var first = await client.PostAsJsonAsync("/api/v1/auth/register", Account(email));
        var second = await client.PostAsJsonAsync("/api/v1/auth/register", Account(email.ToUpperInvariant()));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task The_database_rejects_the_same_seat_twice_for_one_event()
    {
        var (_, seatIds) = await api.PublishEventAsync();

        var error = await Assert.ThrowsAsync<DbUpdateException>(() => api.WithDbAsync(async db =>
        {
            var seat = await db.EventSeats.AsNoTracking().SingleAsync(s => s.Id == seatIds[0]);
            db.EventSeats.Add(new EventSeat { EventId = seat.EventId, SeatId = seat.SeatId, Price = 1m });
            await db.SaveChangesAsync();
        }));

        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(error.InnerException).SqlState);
    }

    [Fact]
    public async Task Requests_without_a_token_or_with_a_wrong_password_get_401()
    {
        var client = api.CreateClient();

        var noToken = await client.GetAsync("/api/v1/venues");
        var wrongPassword = await client.PostAsJsonAsync("/api/v1/auth/login", new { email = "nobody@example.com", password = "wrong-password-1" });

        Assert.Equal(HttpStatusCode.Unauthorized, noToken.StatusCode);
        Assert.Equal("application/problem+json", noToken.Content.Headers.ContentType?.MediaType);
        Assert.Equal(HttpStatusCode.Unauthorized, wrongPassword.StatusCode);
    }

    [Fact]
    public async Task Drafts_are_hidden_and_the_start_time_is_stored_in_utc()
    {
        var organiser = await api.LogInAsync("organiser");
        var draftId = await organiser.CreateDraftAsync();

        var list = await (await api.CreateClient().GetAsync("/api/v1/events")).ReadJsonAsync();
        var seats = await api.CreateClient().GetAsync($"/api/v1/events/{draftId}/seats");
        var mine = await (await organiser.GetAsync("/api/v1/events/mine")).ReadJsonAsync();

        Assert.DoesNotContain(list.EnumerateArray(), e => e.GetProperty("id").GetGuid() == draftId);
        Assert.Equal(HttpStatusCode.NotFound, seats.StatusCode);
        Assert.Equal("draft", Assert.Single(mine.EnumerateArray()).GetProperty("status").GetString());

        var venueId = mine[0].GetProperty("venueId").GetGuid();
        var indianTime = await organiser.PostAsJsonAsync("/api/v1/events", new { venueId, title = "T", startsAt = "2099-01-01T19:00:00+05:30" });
        Assert.Contains("2099-01-01T13:30:00", await indianTime.Content.ReadAsStringAsync());
    }
}
```

</details>

## 10. Step 7: Angular

### Create the app

Run these from the repository root:

```bash
npx --yes @angular/cli@22 new oneseat-web --directory frontend --style scss --ssr false --ai-config none --skip-git
cd frontend
npx ng add @angular/material --skip-confirmation --defaults
npx ng add angular-eslint --skip-confirmation
npx ng config projects.oneseat-web.architect.serve.options.proxyConfig proxy.conf.json
cd ..
```

Then create `frontend/proxy.conf.json`, so the browser reaches the API without CORS settings:

```json
{
  "/api": {
    "target": "http://localhost:5080",
    "secure": false
  }
}
```

### Shared code

| File in `src/app/core` | Job |
|---|---|
| `auth.service.ts` | Logs in and out, and keeps the token in `sessionStorage` |
| `auth.interceptor.ts` | Adds the token to requests, and sends expired users to the login page |
| `role.guard.ts` | Protects pages by role |
| `api-error.ts` | Turns an error response into a message for the user |

<details>
<summary>Code: <code>frontend/src/app/core/auth.service.ts</code></summary>

```ts
import { HttpClient } from '@angular/common/http';
import { Injectable, computed, inject, signal } from '@angular/core';
import { Observable, tap } from 'rxjs';

export type Role = 'customer' | 'organiser';

interface Session {
  accessToken: string;
  expiresAt: string;
  role: Role;
}

const STORAGE_KEY = 'oneseat.session';

@Injectable({ providedIn: 'root' })
export class AuthService {
  private readonly http = inject(HttpClient);
  private readonly session = signal<Session | null>(
    JSON.parse(sessionStorage.getItem(STORAGE_KEY) ?? 'null'),
  );

  readonly role = computed(() => this.session()?.role ?? null);
  readonly token = computed(() => this.session()?.accessToken ?? null);

  register(email: string, password: string, role: Role): Observable<unknown> {
    return this.http.post('/api/v1/auth/register', { email, password, role });
  }

  logIn(email: string, password: string): Observable<Session> {
    return this.http
      .post<Session>('/api/v1/auth/login', { email, password })
      .pipe(tap((session) => this.save(session)));
  }

  logOut(): void {
    this.save(null);
  }

  private save(session: Session | null): void {
    this.session.set(session);
    if (session) sessionStorage.setItem(STORAGE_KEY, JSON.stringify(session));
    else sessionStorage.removeItem(STORAGE_KEY);
  }
}
```

</details>

<details>
<summary>Code: <code>frontend/src/app/core/auth.interceptor.ts</code></summary>

```ts
import { HttpErrorResponse, HttpInterceptorFn } from '@angular/common/http';
import { inject } from '@angular/core';
import { Router } from '@angular/router';
import { catchError, throwError } from 'rxjs';
import { AuthService } from './auth.service';

export const authInterceptor: HttpInterceptorFn = (request, next) => {
  const auth = inject(AuthService);
  const router = inject(Router);
  const token = auth.token();

  const authorised = token
    ? request.clone({ setHeaders: { Authorization: `Bearer ${token}` } })
    : request;

  return next(authorised).pipe(
    catchError((error: HttpErrorResponse) => {
      // A 401 from the login page means a wrong password. Anywhere else, the token has expired.
      if (error.status === 401 && !request.url.endsWith('/auth/login')) {
        auth.logOut();
        void router.navigate(['/login'], { queryParams: { returnTo: router.url } });
      }
      return throwError(() => error);
    }),
  );
};
```

</details>

<details>
<summary>Code: <code>frontend/src/app/core/role.guard.ts</code></summary>

```ts
import { inject } from '@angular/core';
import { CanActivateFn, Router } from '@angular/router';
import { AuthService, Role } from './auth.service';

export const requireRole =
  (role: Role): CanActivateFn =>
  (_route, state) =>
    inject(AuthService).role() === role ||
    inject(Router).createUrlTree(['/login'], { queryParams: { returnTo: state.url } });
```

</details>

<details>
<summary>Code: <code>frontend/src/app/core/api-error.ts</code></summary>

```ts
import { HttpErrorResponse } from '@angular/common/http';

/** The API puts a message that is safe to show in the `title` of its error responses. */
export function errorMessage(error: unknown): string {
  if (!(error instanceof HttpErrorResponse)) return 'Something went wrong.';
  return error.error?.title ?? 'The server could not be reached. Please try again.';
}
```

</details>

<details>
<summary>Code: <code>frontend/src/app/app.config.ts</code></summary>

```ts
import { provideHttpClient, withInterceptors } from '@angular/common/http';
import { ApplicationConfig, provideBrowserGlobalErrorListeners } from '@angular/core';
import { provideRouter, withComponentInputBinding } from '@angular/router';
import { routes } from './app.routes';
import { authInterceptor } from './core/auth.interceptor';

export const appConfig: ApplicationConfig = {
  providers: [
    provideBrowserGlobalErrorListeners(),
    provideRouter(routes, withComponentInputBinding()),
    provideHttpClient(withInterceptors([authInterceptor])),
  ],
};
```

</details>

### Pages

| Route | Who | Shows | Calls |
|---|---|---|---|
| `/` | Anyone | Published events | `GET /events` |
| `/events/:id` | Anyone | The seat map and prices | `GET /events/{id}/seats` |
| `/login`, `/register` | Anyone | A form | `POST /auth/login`, `POST /auth/register` |
| `/organiser` | Organiser | Own events and venues | `GET /events/mine`, `GET /venues` |
| `/organiser/venues/new` | Organiser | Sections and rows, with a seat total | `POST /venues` |
| `/organiser/events/new` | Organiser | Venue, title and start time | `POST /events` |
| `/organiser/events/:id/publish` | Organiser | One price field per section | `POST /events/{id}/publish` |

Load each group of pages lazily, and protect the organiser pages:

```ts
{ path: 'organiser', canActivate: [requireRole('organiser')], loadChildren: () => import('./features/organiser/organiser.routes') }
```

Every page needs four states: loading, empty, error and data. In the forms, disable the submit button while a request is running.

This seat map component is also used in milestone 2, so it already supports selecting up to 6 seats:

<details>
<summary>Code: <code>frontend/src/app/features/events/seat-map.ts</code></summary>

```ts
import { Component, computed, input, model } from '@angular/core';

export interface Seat {
  id: string;
  section: string;
  row: string;
  number: number;
  price: number;
  status: 'available' | 'held' | 'sold';
}

export const MAX_SEATS = 6;

@Component({
  selector: 'app-seat-map',
  template: `
    @for (row of rows(); track row.label) {
      <div class="row">
        <span class="label">{{ row.label }}</span>
        @for (seat of row.seats; track seat.id) {
          <button
            type="button"
            [disabled]="!canToggle(seat)"
            [attr.aria-pressed]="selected().has(seat.id)"
            [attr.aria-label]="row.label + ', seat ' + seat.number + ', ' + seat.status"
            (click)="toggle(seat)"
          >
            {{ seat.number }}
          </button>
        }
      </div>
    }
  `,
  styles: `
    .row { display: flex; align-items: center; gap: 4px; margin-bottom: 4px; }
    .label { width: 9rem; }
    button { width: 2.25rem; height: 2.25rem; }
    button[aria-pressed='true'] { background: #1b5e20; color: white; }
  `,
})
export class SeatMap {
  readonly seats = input.required<Seat[]>();
  readonly selected = model<ReadonlySet<string>>(new Set());

  protected readonly rows = computed(() => {
    const rows = new Map<string, Seat[]>();
    for (const seat of this.seats()) {
      const label = `${seat.section}, row ${seat.row}`;
      rows.set(label, [...(rows.get(label) ?? []), seat]);
    }
    return [...rows].map(([label, seats]) => ({ label, seats }));
  });

  protected canToggle(seat: Seat): boolean {
    if (this.selected().has(seat.id)) return true;
    return seat.status === 'available' && this.selected().size < MAX_SEATS;
  }

  protected toggle(seat: Seat): void {
    const next = new Set(this.selected());
    if (!next.delete(seat.id)) next.add(seat.id);
    this.selected.set(next);
  }
}
```

</details>

Test it with Vitest: a sold seat can't be selected, and neither can a seventh seat.

A `datetime-local` input has no time zone. Convert its value with `new Date(value).toISOString()` before sending it.

## 11. API

All paths start with `/api/v1`. Protected endpoints also return `401` without a valid token and `403` for the wrong role.

| Endpoint | Who | Body | Success | Errors |
|---|---|---|---|---|
| `POST /auth/register` | Anyone | `email`, `password`, `role` | 201 `id`, `email`, `role` | 400, 409 |
| `POST /auth/login` | Anyone | `email`, `password` | 200 `accessToken`, `expiresAt`, `role` | 401 |
| `GET /venues` | Organiser | | 200 list with `sections`, `seatCount` | |
| `POST /venues` | Organiser | `name`, `city`, `sections` | 201 | 400 |
| `GET /events` | Anyone | | 200 list | |
| `GET /events/mine` | Organiser | | 200 list with `status` | |
| `POST /events` | Organiser | `venueId`, `title`, `startsAt` | 201 with `status: draft` | 400, 404 |
| `POST /events/{id}/publish` | Event owner | `prices: [{ section, price }]` | 200 | 400, 404, 409 |
| `GET /events/{id}/seats` | Anyone | | 200, see below | 404 |

```json
{
  "id": "0192f0c1-0000-7000-8000-000000000001",
  "title": "Winter Concert",
  "startsAt": "2027-03-01T13:30:00+00:00",
  "seats": [
    { "id": "0192f0c1-0000-7000-8000-000000000002", "section": "Front", "row": "A", "number": 1, "price": 900.00, "status": "available" }
  ]
}
```

The `id` of each seat is the `event_seats` ID. Milestone 2 uses it for booking.

## 12. Done when

- [ ] A new organiser can register, create a venue and publish an event in the browser.
- [ ] A visitor who isn't logged in can open that event and see every seat.
- [ ] A customer can't reach the organiser pages or call their endpoints.
- [ ] All tests in [step 6](#9-step-6-integration-tests) pass on your computer and in CI.
- [ ] A new, empty database works after `docker compose down -v`, `docker compose up -d --wait` and `dotnet ef database update`. The first command deletes your local data.

## 13. Common mistakes

| Problem | Cause | Fix |
|---|---|---|
| A foreign key is missing from the migration | A property called `EventId` doesn't create one by itself | Add the `HasOne<Event>()` line to the configuration |
| Tables are called `EventSeats` | The naming package was added after the migration | Remove the migration, add `UseSnakeCaseNamingConvention()`, and create it again |
| `MSB3277` warning about EF Core versions | Projects resolve different 10.0.x versions | Add `Microsoft.EntityFrameworkCore.Relational` to `OneSeat.Infrastructure` |
| `Cannot write DateTimeOffset with Offset=05:30:00` | The time wasn't converted to UTC | Call `ToUniversalTime()` before saving |
| Every call returns `403`, even for an organiser | The role claim isn't recognised | Set `MapInboundClaims = false` and `RoleClaimType = "role"` |
| `Jwt:Key is missing` when you run `dotnet ef` | `dotnet ef` runs your `Program.cs`, which needs the secret | Do step 7 of SETUP.md |
| Tests fail with a Docker error | Docker isn't running | Start Docker first |

Once a migration is pushed, never edit it. Add a new one.

## 14. Questions to be ready for

- **Why is the status check inside the `UPDATE`?** Checking first and updating later leaves a gap where two requests can both pass. One statement has no gap.
- **Why return 404 for someone else's event?** A 403 would confirm that the event exists.
- **Why version 7 GUIDs?** They start with a timestamp, so new rows go at the end of the index. Random GUIDs scatter inserts across it.
- **Why hash passwords instead of encrypting them?** Encryption can be reversed by anyone who gets the key. A salted, slow hash can't be reversed, only guessed.
- **Why test on real PostgreSQL?** The in-memory provider has no unique indexes, no row locks and no SQL, so it can't find the bugs that matter here.

## 15. Update ARCHITECTURE.md

Add two endpoints to its API table: `GET /venues` and `GET /events/mine`. The organiser pages need them.

Next: [Milestone 2: Booking](./MILESTONE-2-BOOKING.md)
