# OrderPulse — .NET 8 Event-Driven E-Commerce SUT & Multi-Layer QA Automation Framework

**OrderPulse** combines a production-style **C# / .NET 8 LTS** event-driven orders & inventory service with a strictly isolated **7-layer QA Automation Framework** covering REST, OpenAPI 3.0 contracts, gRPC (`h2c`), PostgreSQL transactional invariants, RabbitMQ Transactional Outbox + DLQ, SignalR live push, HMAC-SHA256 Webhooks, Playwright UI E2E, and NBomber SLA load testing.

---

## Architecture Overview

```mermaid
flowchart LR
    UI["Playwright / Storefront SPA (wwwroot)"] -->|"HTTP/1.1 + SignalR :5000"| API["OrderPulse.Api (ASP.NET Core 8)"]
    QA_HTTP["QA REST & OpenAPI Clients"] -->|"HTTP/1.1 :5000"| API
    QA_GRPC["QA gRPC Client / NBomber"] -->|"gRPC h2c :5001"| API

    API -->|"EF Core + FOR UPDATE + Advisory Lock"| PG[("PostgreSQL 16 (Domain + Outbox)")]
    API -->|"Post-Commit Events"| HUB["SignalR Hub (/hubs/orders)"]
    HUB -->|"Live Push"| UI

    OUTBOX["OutboxPublisher (SKIP LOCKED)"] -->|"Read & Mark Published"| PG
    OUTBOX -->|"AMQP Topic (orderpulse.events)"| RMQ["RabbitMQ 3.13 (+ DLX/DLQ)"]

    RMQ -->|"Consume (Idempotent)"| WORKER["OrderPulse.Worker (Fulfillment)"]
    WORKER -->|"Transitions + Outbox + processed_messages"| PG
    WORKER -->|"Post-Commit HTTP POST + HMAC-SHA256"| WM["Webhook Target (WireMock.Net)"]
    WORKER -->|"POST /api/v1/internal/realtime/notify"| API

    QA_DB["OrderDbVerifier (Dapper) & Reconcile"] -.->|"Direct SQL Verification"| PG
```

### Core Engineering Guarantees

1. **Compiler-Enforced QA/SUT Isolation**: `OrderPulse.QaFramework` and all functional/load test projects have **zero `<ProjectReference>`** to `src/*` (enforced by `ArchitectureIsolationTests`).
2. **Exact Monetary Arithmetic**: `decimal` in C# and `NUMERIC(18, 2)` in PostgreSQL — zero `float`/`double` money fields.
3. **Concurrency & Inventory Conservation**:
   - SQL-enforced `stock_available + stock_reserved = stock_total` (`ck_products_stock_conservation`).
   - Canonical ascending UUID lock acquisition (`SELECT ... FROM products WHERE id = ANY(@ids) ORDER BY id ASC FOR UPDATE`) preventing multi-SKU deadlocks.
   - Transactional idempotency via `pg_advisory_xact_lock(hashtextextended(...))` + SHA-256 canonical `request_hash`.
   - Refresh token rotation with **token-family reuse detection** (`REFRESH_TOKEN_REUSED`).
4. **Zero Blind `Task.Delay` Waits**: Deterministic `Channel<T>` streaming (`OrderSignalRClient`), Playwright auto-waiting locators (`GetByTestId`), and bounded DB/DLQ/Webhook polling with rich diagnostic dumps.
5. **Zero Secret Leaks**: Recursive JSON/Regex/cURL redaction (`SecretMasker`) + automated `OrderPulse.CiTools audit-allure` scanning every file and `.zip` entry before artifact upload and GitHub Pages deployment.

---

## 7-Layer Testing Pyramid

| Layer | Project | Docker | Coverage Focus |
| :--- | :--- | :---: | :--- |
| **1. Unit** | `OrderPulse.Tests.Unit` + `OrderPulse.Api.UnitTests` | No | `SecretMasker`, `CurlBuilder`, `ResilientHttpRequester` retry policy (`GET` vs `POST` ± `Idempotency-Key`), `FluentValidation` contracts, `OpenApiContractValidator`, `SeededDataGenerator`, `.csproj` isolation, `ProductionStartupGuard` |
| **2. Database** | `OrderPulse.Tests.Database` | Yes | PostgreSQL `CHECK` constraints, `ON DELETE RESTRICT`, partial unique `(user_id, idempotency_key)`, rollback atomicity, EF Core migration reversibility (`Up → Down(0) → Up`) & `HasPendingModelChanges == false` |
| **3. API / Contract / gRPC** | `OrderPulse.Tests.Api` | Yes | Auth & refresh reuse detection, RBAC (`Customer` / `Operator` / `Admin`), order lifecycle, live OpenAPI 3.0 validation + boundary fuzzing (`< 500`), gRPC `InventoryService` (`h2c`), HMAC-SHA256 Webhooks (`503 → 200` retry) |
| **4. Concurrency** | `OrderPulse.Tests.Concurrency` | Yes | `Task.WhenAll` races: Oversell (3 of 20), Idempotency (20 parallel → 1 order), Multi-SKU Anti-Deadlock (`[A,B]` vs `[B,A]`), Cancel vs Ship race, Concurrent post-commit SignalR stream |
| **5. End-to-End** | `OrderPulse.Tests.E2E` | Yes | Full Outbox → RabbitMQ → Worker → SignalR → Webhook → PostgreSQL pipeline, Idempotent consumer + DLQ poison routing, 4 Chromium Playwright UI E2E flows |
| **6. Load & SLA** | `OrderPulse.LoadTests` | Yes | Mixed NBomber profile (`GET /products`, idempotent `POST /orders`, gRPC `BatchGetStock`) enforcing `FailRatio <= 1%` & `P95 <= 800ms`, followed by global SQL `reconcile` |
| **7. CI & Security CLI** | `tools/OrderPulse.CiTools` | No / Yes | `audit-allure`, `reconcile`, `check-coverage` (`OrderPulse.QaFramework >= 85%`), `allure-meta`, `ci-summary`, `install-browsers` |

---

## Quick Start (Windows PowerShell 5.1+)

```powershell
# 1. Restore locked NuGet packages and build (0 warnings, NuGetAuditMode=all)
Copy-Item .env.example .env -Force
dotnet restore OrderPulse.sln --locked-mode
dotnet build OrderPulse.sln --no-restore

# 2. Install Playwright Chromium (cross-platform, no pwsh 7 required)
dotnet run --project tools/OrderPulse.CiTools --no-build -- install-browsers

# 3. Fast offline unit tests (no Docker required)
dotnet test tests/OrderPulse.Tests.Unit --no-build --settings allure.runsettings
dotnet test tests/OrderPulse.Api.UnitTests --no-build --settings allure.runsettings

# 4. Run full multi-layer suite via Testcontainers (Docker Desktop running)
$env:TEST_SEED = "20261226"
dotnet test OrderPulse.sln --no-build --settings allure.runsettings --collect:"XPlat Code Coverage" --results-directory TestResults

# 5. Docker Compose cross-process stack + NBomber Load SLA + Global DB Reconcile
docker compose up -d --build --wait
Invoke-RestMethod http://127.0.0.1:5000/health
dotnet run --project tests/OrderPulse.LoadTests --no-build -- --base-url http://127.0.0.1:5000 --grpc-url http://127.0.0.1:5001 --duration 15
dotnet run --project tools/OrderPulse.CiTools --no-build -- reconcile

# 6. Formatting, QaFramework coverage gate (>= 85%) & Allure secret audit
dotnet format OrderPulse.sln --verify-no-changes --no-restore
dotnet run --project tools/OrderPulse.CiTools --no-build -- check-coverage TestResults --assembly OrderPulse.QaFramework --min-line 85
dotnet run --project tools/OrderPulse.CiTools --no-build -- audit-allure allure-results
```
