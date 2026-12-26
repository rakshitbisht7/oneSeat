# AGENTS.md — OneSeat Workspace Guide

This file provides repository context, commands, and guardrails for AI coding assistants working on **OneSeat**.

## Project Snapshot

- **Name:** OneSeat (Event Ticketing System)
- **Stack:** .NET 10 (`OneSeat.Core`, `OneSeat.Infrastructure`, `OneSeat.Api`, `OneSeat.Worker`), PostgreSQL 18, Angular 22 + Angular Material, Docker Compose, Kafka & Mailpit (Milestone 4), Razorpay test mode (Milestone 3)
- **Primary Invariant:** A seat must never be sold twice for the same event.

## Repository Layout

```text
oneseat/
├── OneSeat.slnx
├── global.json
├── dotnet-tools.json
├── compose.yaml
├── docs/
│   ├── ARCHITECTURE.md
│   └── SETUP.md
├── backend/
│   ├── src/
│   │   ├── OneSeat.Core/            # Domain entities, rules, use cases, interfaces
│   │   ├── OneSeat.Infrastructure/  # EF Core, PostgreSQL locks, Razorpay, Kafka, Email
│   │   ├── OneSeat.Api/             # Thin HTTP controllers, Auth, Webhooks
│   │   └── OneSeat.Worker/          # Background jobs & Kafka consumers
│   └── tests/
│       ├── OneSeat.UnitTests/
│       └── OneSeat.IntegrationTests/
├── frontend/                        # Angular 22 app (proxies /api -> localhost:5080)
└── load-tests/                      # k6 scripts (Milestone 5)
```

## Common Commands

| Task                       | Command                                                                                                                  |
| -------------------------- | ------------------------------------------------------------------------------------------------------------------------ |
| Build solution             | `dotnet build`                                                                                                           |
| Run all tests              | `dotnet test`                                                                                                            |
| Start PostgreSQL           | `docker compose up -d --wait`                                                                                            |
| Start Kafka + Mailpit (M4) | `docker compose --profile async up -d`                                                                                   |
| Run API (`:5080`)          | `dotnet run --project backend/src/OneSeat.Api`                                                                           |
| Run Worker                 | `dotnet run --project backend/src/OneSeat.Worker`                                                                        |
| Run Frontend (`:4200`)     | `npm start` (in `frontend/`)                                                                                             |
| Add EF migration           | `dotnet ef migrations add <Name> --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api` |
| Apply EF migrations        | `dotnet ef database update --project backend/src/OneSeat.Infrastructure --startup-project backend/src/OneSeat.Api`       |

## Rules for Generating or Editing Code

1. **Respect project boundaries:** Never add EF Core, SQL, HTTP, Razorpay, or Kafka references to `OneSeat.Core`. Never put booking logic or SQL in `OneSeat.Api`.
2. **Enforce lock ordering:** Whenever locking seats and a booking, always lock `event_seats` sorted by `id` ascending (`ORDER BY id FOR UPDATE`) before locking `bookings`.
3. **Always treat expired holds as free:** Use `(status = 'available' OR (status = 'held' AND hold_expires_at < now()))` on both seat-map reads and hold attempts.
4. **Never call external services in DB transactions:** Keep Razorpay/Kafka/SMTP calls outside `BeginTransaction`/`Commit`.
5. **Pin .NET 10 packages:** When adding NuGet packages for EF Core, Npgsql, JwtBearer, or Mvc.Testing, pass `--version "10.*"`.
6. **Test against real PostgreSQL:** Integration tests must use `Testcontainers.PostgreSql`, never EF Core InMemory.
7. **Keep API responses standard:** Prefix all routes with `/api/v1` and return RFC 7807 `ProblemDetails` on errors.
8. **Respect v1 scope:** Do not introduce microservices, Redis locks, refresh tokens, ticket resale, or cancellation of confirmed bookings unless explicitly requested.
9. **Protect secrets:** Never hardcode keys or commit `.env` / `appsettings.Development.json`.

## Additional Rules

- Architecture & guarantees: `.agent/rules/architecture.md`
- C# / .NET 10 coding rules: `.agent/rules/csharp.md`
