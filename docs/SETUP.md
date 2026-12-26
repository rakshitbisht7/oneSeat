# SeatLock setup

This guide creates the SeatLock repository from nothing and gets it running on your computer. For the design, see [ARCHITECTURE.md](./ARCHITECTURE.md).

The commands work in both PowerShell and Bash. Run them from the `seatlock` folder unless a step says otherwise.

## Contents

1. [Install the tools](#1-install-the-tools)
2. [Create the backend](#2-create-the-backend)
3. [Add packages](#3-add-packages)
4. [Create the frontend](#4-create-the-frontend)
5. [Connect the frontend to the API](#5-connect-the-frontend-to-the-api)
6. [Start PostgreSQL](#6-start-postgresql)
7. [Save local secrets](#7-save-local-secrets)
8. [Add CI](#8-add-ci)
9. [Check that everything works](#9-check-that-everything-works)
10. [Push to GitHub](#10-push-to-github)
11. [Daily use](#11-daily-use)
12. [Added in later milestones](#12-added-in-later-milestones)
13. [Troubleshooting](#13-troubleshooting)

## 1. Install the tools

| Tool | Version | Check it |
|---|---|---|
| Git | Any recent version | `git --version` |
| .NET SDK | 10.0 | `dotnet --version` |
| Node.js | 26 LTS | `node --version` |
| Docker with Compose | Any recent version | `docker compose version` |
| Editor | VS Code with C# Dev Kit, Visual Studio or Rider | |

You also need a GitHub account. You don't need a Razorpay account until milestone 3.

## 2. Create the backend

Create the folder and the solution:

```bash
mkdir seatlock
cd seatlock
git init -b main
dotnet new gitignore
dotnet new globaljson --sdk-version 10.0.100 --roll-forward latestFeature
dotnet new sln -n SeatLock
```

Create the projects and add them to the solution:

```bash
dotnet new classlib -o backend/src/SeatLock.Core
dotnet new classlib -o backend/src/SeatLock.Infrastructure
dotnet new webapi --use-controllers -o backend/src/SeatLock.Api
dotnet new worker -o backend/src/SeatLock.Worker
dotnet new xunit -o backend/tests/SeatLock.UnitTests
dotnet new xunit -o backend/tests/SeatLock.IntegrationTests
dotnet sln add backend/src/SeatLock.Core backend/src/SeatLock.Infrastructure backend/src/SeatLock.Api backend/src/SeatLock.Worker backend/tests/SeatLock.UnitTests backend/tests/SeatLock.IntegrationTests
```

Connect the projects:

```bash
dotnet add backend/src/SeatLock.Infrastructure reference backend/src/SeatLock.Core
dotnet add backend/src/SeatLock.Api reference backend/src/SeatLock.Infrastructure
dotnet add backend/src/SeatLock.Worker reference backend/src/SeatLock.Infrastructure
dotnet add backend/tests/SeatLock.UnitTests reference backend/src/SeatLock.Core
dotnet add backend/tests/SeatLock.IntegrationTests reference backend/src/SeatLock.Api
```

Then create a `docs` folder and copy this file and `ARCHITECTURE.md` into it.

## 3. Add packages

Keep the `10.*` versions. Without them, NuGet picks version 11, which doesn't install on .NET 10.

```bash
dotnet add backend/src/SeatLock.Infrastructure package Npgsql.EntityFrameworkCore.PostgreSQL --version "10.*"
dotnet add backend/src/SeatLock.Api package Microsoft.EntityFrameworkCore.Design --version "10.*"
dotnet add backend/src/SeatLock.Api package Microsoft.AspNetCore.Authentication.JwtBearer --version "10.*"
dotnet add backend/src/SeatLock.Api package Microsoft.Bcl.Cryptography --version "10.*"
dotnet add backend/tests/SeatLock.IntegrationTests package Microsoft.AspNetCore.Mvc.Testing --version "10.*"
dotnet add backend/tests/SeatLock.IntegrationTests package Testcontainers.PostgreSql
dotnet new tool-manifest
dotnet tool install dotnet-ef --version "10.*"
```

| Package | Why it's needed |
|---|---|
| `Npgsql.EntityFrameworkCore.PostgreSQL` | EF Core for PostgreSQL |
| `Microsoft.EntityFrameworkCore.Design` and `dotnet-ef` | Create and run migrations |
| `Microsoft.AspNetCore.Authentication.JwtBearer` | Checks login tokens |
| `Microsoft.Bcl.Cryptography` | Replaces a version with a known vulnerability that the JWT package pulls in |
| `Microsoft.AspNetCore.Mvc.Testing` | Runs the API inside integration tests |
| `Testcontainers.PostgreSql` | Starts a real PostgreSQL for integration tests |

## 4. Create the frontend

```bash
npx --yes @angular/cli@22 new seatlock-web --directory frontend --style scss --ssr false --ai-config none --skip-git
cd frontend
npx ng add @angular/material --skip-confirmation --defaults
npx ng add angular-eslint --skip-confirmation
cd ..
```

## 5. Connect the frontend to the API

During development, Angular runs on port 4200 and the API on port 5080. A proxy sends every `/api` call from Angular to the API, so you don't need CORS settings.

**Fix the API port.** Replace `backend/src/SeatLock.Api/Properties/launchSettings.json` with:

```json
{
  "profiles": {
    "http": {
      "commandName": "Project",
      "dotnetRunMessages": true,
      "launchBrowser": false,
      "applicationUrl": "http://localhost:5080",
      "environmentVariables": {
        "ASPNETCORE_ENVIRONMENT": "Development"
      }
    }
  }
}
```

**Add a health endpoint.** Replace `backend/src/SeatLock.Api/Program.cs` with:

```csharp
var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllers();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthorization();

app.MapControllers();
app.MapHealthChecks("/api/health");

app.Run();
```

This leaves out HTTPS redirection because the hosting platform or reverse proxy should handle HTTPS.

**Delete the sample code:**

```bash
rm backend/src/SeatLock.Api/WeatherForecast.cs
rm backend/src/SeatLock.Api/Controllers/WeatherForecastController.cs
```

**Add the proxy.** Create `frontend/proxy.conf.json`:

```json
{
  "/api": {
    "target": "http://localhost:5080",
    "secure": false
  }
}
```

Then tell Angular to use it:

```bash
cd frontend
npx ng config projects.seatlock-web.architect.serve.options.proxyConfig proxy.conf.json
cd ..
```

## 6. Start PostgreSQL

Create `.env` with a password of your choice. The `.gitignore` from step 2 already excludes this file.

```ini
POSTGRES_PASSWORD=choose-a-local-password
```

Create `compose.yaml`:

```yaml
services:
  postgres:
    image: postgres:18-alpine
    environment:
      POSTGRES_USER: seatlock
      POSTGRES_PASSWORD: ${POSTGRES_PASSWORD:?set this in .env}
      POSTGRES_DB: seatlock
    ports: ["127.0.0.1:5432:5432"]
    # PostgreSQL 17 and older use /var/lib/postgresql/data instead
    volumes: ["pgdata:/var/lib/postgresql"]
    healthcheck:
      test: ["CMD-SHELL", "pg_isready -U seatlock -d seatlock"]
      interval: 5s
      timeout: 5s
      retries: 10

  # Kafka and Mailpit start only with: docker compose --profile async up -d
  kafka:
    image: apache/kafka:4.3.2
    profiles: [async]
    ports: ["127.0.0.1:9092:9092"]

  # Catches test email. Inbox: http://localhost:8025
  mailpit:
    image: axllent/mailpit
    profiles: [async]
    ports: ["127.0.0.1:1025:1025", "127.0.0.1:8025:8025"]

volumes:
  pgdata:
```

Start it and check the connection:

```bash
docker compose up -d --wait
docker compose exec postgres psql -U seatlock -d seatlock -c "select version();"
```

## 7. Save local secrets

.NET user secrets are stored outside the repository, so they can't be committed by accident. The API and the worker share one set.

```bash
dotnet user-secrets init --id seatlock-dev --project backend/src/SeatLock.Api
dotnet user-secrets init --id seatlock-dev --project backend/src/SeatLock.Worker
```

Create a random key for signing login tokens:

```bash
node -e "console.log(require('crypto').randomBytes(48).toString('base64'))"
```

Save both values, using the password from `.env` and the key you just created:

```bash
dotnet user-secrets set "ConnectionStrings:Default" "Host=localhost;Port=5432;Database=seatlock;Username=seatlock;Password=YOUR_PASSWORD" --project backend/src/SeatLock.Api
dotnet user-secrets set "Jwt:Key" "YOUR_RANDOM_KEY" --project backend/src/SeatLock.Api
```

When you deploy, use environment variables instead, such as `ConnectionStrings__Default`.

## 8. Add CI

Create `.github/workflows/ci.yml`:

```yaml
name: ci
on:
  push:
    branches: [main]
  pull_request:
permissions:
  contents: read
jobs:
  backend:
    runs-on: ubuntu-latest
    steps:
      - uses: actions/checkout@v7
      - uses: actions/setup-dotnet@v6
        with:
          global-json-file: global.json
      - run: dotnet build -c Release
      - run: dotnet test -c Release --no-build
  frontend:
    runs-on: ubuntu-latest
    defaults:
      run:
        working-directory: frontend
    steps:
      - uses: actions/checkout@v7
      - uses: actions/setup-node@v7
        with:
          node-version: 26
      - run: npm ci
      - run: npm run lint
      - run: npm test -- --watch=false
      - run: npm run build
```

## 9. Check that everything works

1. Run `docker compose ps`. PostgreSQL should be `healthy`.
2. Run `dotnet test`. All tests should pass.
3. Run `dotnet run --project backend/src/SeatLock.Api`, then open <http://localhost:5080/api/health>. It should say `Healthy`.
4. In a second terminal, run `npm start` in the `frontend` folder, then open <http://localhost:4200/api/health>. It should also say `Healthy`, which proves that the proxy works.

The API doesn't use the database yet. That starts with the first migration in milestone 1.

## 10. Push to GitHub

Create an empty repository on GitHub first. Then set the name and email for this repository, so your commits belong to your personal account:

```bash
git config user.name "YOUR NAME"
git config user.email "YOUR_PERSONAL_EMAIL"
git add .
git status
```

Check that `.env` is **not** in the list, then commit and push:

```bash
git commit -m "Set up project"
git remote add origin https://github.com/YOUR_USER/seatlock.git
git push -u origin main
```

Wait for the CI run to turn green before writing any features. After that, use one branch and one pull request per task.

## 11. Daily use

| Task | Command |
|---|---|
| Start PostgreSQL | `docker compose up -d` |
| Run the API | `dotnet run --project backend/src/SeatLock.Api` |
| Run the worker | `dotnet run --project backend/src/SeatLock.Worker` |
| Run the frontend | `npm start` (in `frontend`) |
| Run backend tests | `dotnet test` |
| Run frontend tests | `npm test` (in `frontend`) |
| Stop the containers and keep the data | `docker compose down` |
| Stop the containers and **delete the local database** | `docker compose down -v` |

After cloning on a new computer, run `dotnet tool restore`, run `npm ci` in `frontend`, and repeat the `.env` and `user-secrets set` steps.

## 12. Added in later milestones

### Milestone 1: first migration

Once `AppDbContext` exists in `SeatLock.Infrastructure` and is registered in the API:

```bash
dotnet ef migrations add Initial --project backend/src/SeatLock.Infrastructure --startup-project backend/src/SeatLock.Api
dotnet ef database update --project backend/src/SeatLock.Infrastructure --startup-project backend/src/SeatLock.Api
```

### Milestone 3: Razorpay test mode

1. Sign up for Razorpay and switch the dashboard to **Test** mode.
2. Go to **Account & Settings**, then **Websites & API keys**, then **Generate Key**. Save the key secret straight away, because the dashboard won't show it again.
3. Save the keys, plus a webhook secret that you make up:

    ```bash
    dotnet user-secrets set "Razorpay:KeyId" "YOUR_KEY_ID" --project backend/src/SeatLock.Api
    dotnet user-secrets set "Razorpay:KeySecret" "YOUR_KEY_SECRET" --project backend/src/SeatLock.Api
    dotnet user-secrets set "Razorpay:WebhookSecret" "YOUR_WEBHOOK_SECRET" --project backend/src/SeatLock.Api
    ```

4. Get a public HTTPS address. Razorpay can't call `localhost` and blocks some tunnels, including `ngrok.io`. Its docs suggest [zrok](https://netfoundry.io/docs/zrok/get-started/), or you can use your deployed app.
5. Go to **Account & Settings**, then **Webhooks**, and add a webhook:
    - **URL:** `https://YOUR_PUBLIC_ADDRESS/api/v1/webhooks/razorpay`
    - **Secret:** the webhook secret from step 3
    - **Event:** `payment.captured`

If the dashboard asks for an OTP in test mode, enter `754081`.

### Milestone 4: Kafka and email

```bash
docker compose --profile async up -d
dotnet add backend/src/SeatLock.Infrastructure package Confluent.Kafka
dotnet add backend/src/SeatLock.Infrastructure package MailKit
dotnet add backend/src/SeatLock.Infrastructure package QRCoder
```

Kafka is then on `localhost:9092`, the test mail server is on `localhost:1025`, and the inbox is at <http://localhost:8025>.

## 13. Troubleshooting

| Problem | Cause | Fix |
|---|---|---|
| `NU1202 ... is not compatible with net10.0` | NuGet picked version 11 of a package | Add `--version "10.*"` to the command |
| `NU1903 ... has a known high severity vulnerability` | A package pulls in an outdated one | Run `dotnet nuget why SeatLock.slnx PACKAGE_NAME` to see which, then add a newer version directly |
| Port 5432 is already in use | PostgreSQL is already installed on your computer | Change the port to `127.0.0.1:5433:5432` in `compose.yaml` and use `Port=5433` in the connection string |
| `password authentication failed` after changing `.env` | PostgreSQL only reads the password when it first creates the database | Run `docker compose down -v`, which **deletes the local database**, then start it again |
| `dotnet ef` isn't found | Local tools aren't installed | Run `dotnet tool restore` |
| Integration tests can't connect to Docker | Docker isn't running | Start Docker, then run the tests again |
| `/api` calls from Angular fail | The API isn't running on port 5080 | Start the API and check step 5 |
