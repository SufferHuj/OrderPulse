<a id="english"></a>

# OrderPulse — .NET 8 Event-Driven E-Commerce SUT & Multi-Layer QA Automation Framework

**Language:** **English** | [Русский](#russian)

[![OrderPulse CI & Allure Quality Gates](https://github.com/SufferHuj/OrderPulse/actions/workflows/ci.yml/badge.svg)](https://github.com/SufferHuj/OrderPulse/actions/workflows/ci.yml)
[![Allure Report](https://img.shields.io/badge/Allure_Report-GitHub_Pages-8A2BE2?logo=qameta&logoColor=white)](https://sufferhuj.github.io/OrderPulse/)
[![.NET 8 LTS](https://img.shields.io/badge/.NET-8.0_LTS-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/en-us/download/dotnet/8.0)
[![QaFramework Coverage](https://img.shields.io/badge/QaFramework_Coverage-94.32%25-brightgreen)](https://github.com/SufferHuj/OrderPulse/actions/workflows/ci.yml)
[![Allure Secret Audit](https://img.shields.io/badge/Secret_Leaks-0-success)](https://github.com/SufferHuj/OrderPulse/actions/workflows/ci.yml)

**OrderPulse** combines a production-style **C# / .NET 8 LTS** event-driven orders & inventory service with a strictly isolated **7-layer QA Automation Framework** covering REST, OpenAPI 3.0 contracts, gRPC (`h2c`), PostgreSQL transactional invariants, RabbitMQ Transactional Outbox + DLQ, SignalR live push, HMAC-SHA256 Webhooks, Playwright UI E2E, and NBomber SLA load testing.

> **Live Allure Report:** [https://sufferhuj.github.io/OrderPulse/](https://sufferhuj.github.io/OrderPulse/) (auto-deployed from `main` after SHA-256 verification of Allure CLI and secret-leak auditing)

---

## Verified CI Metrics

Measured on GitHub Actions ([run `52682334028`](https://github.com/SufferHuj/OrderPulse/actions/runs/52682334028), `ubuntu-latest`, Release build, `TreatWarningsAsErrors=true`, `NuGetAuditMode=all`):

| Metric | Result | Gate / Threshold |
| :--- | :--- | :--- |
| **Total Automated Tests** | **54 / 54 passed** (`23` QA Unit, `8` API Unit, `5` DB, `7` API/OpenAPI/gRPC/Webhooks, `5` Concurrency, `6` Async & Playwright E2E) | `0` failed / skipped |
| **Cross-Process Docker Compose Smoke** | **2 / 2 passed** (`215 ms`, `Api` + standalone `Worker` + `Postgres` + `RabbitMQ`) | `0` failed |
| **`OrderPulse.QaFramework` Coverage** | **`94.32%`** (`863 / 915` lines) | `>= 85.00%` |
| **NBomber Load — Error Rate** | **`0.00%`** (`900` requests, `15s` mixed REST + gRPC on Docker Compose) | `<= 1.00%` |
| **NBomber — `GET /api/v1/products`** | `375 ok`, **`P95 = 5.00 ms`** | `P95 <= 800 ms` |
| **NBomber — `POST /api/v1/orders`** (idempotent mix) | `225 ok`, **`P95 = 35.04 ms`** | `P95 <= 800 ms` |
| **NBomber — `gRPC BatchGetStock` (`h2c`)** | `300 ok`, **`P95 = 8.39 ms`** | `P95 <= 800 ms` |
| **Post-Load DB Reconcile** | **`0` discrepancies** (`8` products, `179` orders) | `0` violations |
| **Allure Secret Audit (`audit-allure`)** | **`0` leaks** (`76` unit + `434` integration + `26` compose files) | `0` leaks |
| **EF Core Migration Drift** | **`0` pending changes**, `Up -> Down(0) -> Up` verified | Clean snapshot |

---

## Architecture Overview

```mermaid
flowchart LR
    UI["Playwright / Storefront SPA (wwwroot)"] -->|"HTTP/1.1 + SignalR :5000"| API["OrderPulse.Api (ASP.NET Core 8)"]
    QA_HTTP["QA REST & OpenAPI Clients"] -->|"HTTP/1.1 :5000"| API
    QA_GRPC["QA gRPC Client / NBomber"] -->|"gRPC h2c :5001"| API

    API -->|"EF Core + NpgsqlDataSource + FOR UPDATE"| PG[("PostgreSQL 16 (Domain + Outbox)")]
    API -->|"Post-Commit Events"| HUB["SignalR Hub (/hubs/orders)"]
    HUB -->|"Live Push"| UI

    OUTBOX["OutboxPublisher (SKIP LOCKED + Batch Update)"] -->|"Read & Mark Published"| PG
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
   - Refresh token rotation with **token-family reuse detection** (`REFRESH_TOKEN_REUSED`) and constant-work BCrypt timing protection on login.
4. **Clean Architecture & .NET 8 Discipline**: Shared domain constants (`OrderPulse.Fulfillment.Contracts`), DI service abstractions (`IAuthService`, `IProductService`, `IOrderService`, `IJwtTokenService`), `TimeProvider`, shared singleton `NpgsqlDataSource`, modular EF Core `IEntityTypeConfiguration<T>`, and fault-isolated post-commit SignalR/Webhook delivery.
5. **Zero Blind `Task.Delay` Waits**: Deterministic broadcast event streaming (`OrderSignalRClient`), Playwright auto-waiting locators (`GetByTestId`), and bounded DB/DLQ/Webhook polling (`BoundedPoller`) with rich diagnostic dumps.
6. **Zero Secret Leaks**: Recursive JSON/Regex/cURL redaction (`SecretMasker`) + automated `OrderPulse.CiTools audit-allure` scanning every text file and `.zip` archive entry (JWT, Bearer/Basic, query tokens, HMAC signatures, embedded URL credentials) before artifact upload and GitHub Pages deployment.

---

## 7-Layer Testing Pyramid

| Layer | Project | Docker | Coverage Focus |
| :--- | :--- | :---: | :--- |
| **1. Unit** | `OrderPulse.Tests.Unit` + `OrderPulse.Api.UnitTests` | No | `SecretMasker`, `CurlBuilder`, `ResilientHttpRequester` retry/timeout policy (`GET` vs `POST` ± `Idempotency-Key`), `BoundedPoller`, `FluentValidation` contracts, `OpenApiContractValidator`, `SeededDataGenerator`, `.csproj` isolation, `ProductionStartupGuard`, `OrderRequestHasher`, `WebhookDispatcher` & Realtime resilience |
| **2. Database** | `OrderPulse.Tests.Database` | Yes | PostgreSQL `CHECK` constraints, `ON DELETE RESTRICT`, partial unique `(user_id, idempotency_key)`, rollback atomicity, EF Core migration reversibility (`Up -> Down(0) -> Up`) & `HasPendingModelChanges == false` |
| **3. API / Contract / gRPC** | `OrderPulse.Tests.Api` | Yes | Auth & refresh reuse detection, RBAC (`Customer` / `Operator` / `Admin`), order lifecycle, live OpenAPI 3.0 validation + boundary fuzzing (`< 500`), gRPC `InventoryService` (`h2c`), HMAC-SHA256 Webhooks (`503 -> 200` retry) |
| **4. Concurrency** | `OrderPulse.Tests.Concurrency` | Yes | `Task.WhenAll` races: Oversell (3 of 20), Idempotency (20 parallel -> 1 order), Multi-SKU Anti-Deadlock (`[A,B]` vs `[B,A]`), Cancel vs Ship race, Concurrent post-commit SignalR stream |
| **5. End-to-End** | `OrderPulse.Tests.E2E` | Yes | Full Outbox -> RabbitMQ -> Worker -> SignalR -> Webhook -> PostgreSQL pipeline, Idempotent consumer + DLQ poison routing, 4 Chromium Playwright UI E2E flows, plus **cross-process Docker Compose E2E smoke** verifying the `Worker -> POST /api/v1/internal/realtime/notify -> API -> SignalR` bridge |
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

# 5. Docker Compose cross-process stack + External SUT E2E smoke + NBomber SLA + DB Reconcile
docker compose up -d --build --wait
Invoke-RestMethod http://127.0.0.1:5000/health

$env:TEST_BASE_URL = "http://127.0.0.1:5000"
$env:TEST_GRPC_URL = "http://127.0.0.1:5001"
$env:TEST_DB_CONNECTION = "Host=127.0.0.1;Port=5438;Database=orderpulse;Username=orderpulse;Password=orderpulse_local_dev_pwd"
$env:TEST_RABBITMQ_HOST = "127.0.0.1"
$env:TEST_RABBITMQ_PORT = "5672"
$env:TEST_RABBITMQ_USER = "orderpulse"
$env:TEST_RABBITMQ_PASSWORD = "orderpulse_local_rmq_pwd"
dotnet test tests/OrderPulse.Tests.E2E --no-build --filter "FullyQualifiedName~BackendAsyncPipelineAndDlqTests" --settings allure.runsettings

dotnet run --project tests/OrderPulse.LoadTests --no-build -- --base-url http://127.0.0.1:5000 --grpc-url http://127.0.0.1:5001 --duration 15
dotnet run --project tools/OrderPulse.CiTools --no-build -- reconcile

# 6. Formatting, QaFramework coverage gate (>= 85%) & Allure secret audit
dotnet format OrderPulse.sln --verify-no-changes --no-restore
dotnet run --project tools/OrderPulse.CiTools --no-build -- check-coverage TestResults --assembly OrderPulse.QaFramework --min-line 85
dotnet run --project tools/OrderPulse.CiTools --no-build -- audit-allure allure-results
```

---

<a id="russian"></a>

# OrderPulse — Event-Driven E-Commerce сервис на .NET 8 и многослойный QA-фреймворк

**Язык:** [English](#english) | **Русский**

**OrderPulse** объединяет production-подобный **C# / .NET 8 LTS** event-driven сервис управления заказами и складскими остатками со строго изолированным **7-слойным фреймворком автоматизации тестирования**, покрывающим REST, контракты OpenAPI 3.0, gRPC (`h2c`), транзакционные инварианты PostgreSQL, RabbitMQ Transactional Outbox + DLQ, SignalR live-обновления, вебхуки с подписью HMAC-SHA256, UI E2E на Playwright и нагрузочное тестирование NBomber с проверкой SLA.

> **Онлайн-отчёт Allure:** [https://sufferhuj.github.io/OrderPulse/](https://sufferhuj.github.io/OrderPulse/) (автоматически публикуется с ветки `main` после SHA-256 верификации Allure CLI и проверки на утечки секретов)

---

## Подтверждённые метрики CI

Замерено в GitHub Actions ([запуск `52682334028`](https://github.com/SufferHuj/OrderPulse/actions/runs/52682334028), `ubuntu-latest`, сборка `Release`, `TreatWarningsAsErrors=true`, `NuGetAuditMode=all`):

| Метрика | Результат | Порог / Гейт |
| :--- | :--- | :--- |
| **Всего автотестов** | **54 / 54 пройдено** (`23` QA Unit, `8` API Unit, `5` DB, `7` API/OpenAPI/gRPC/Webhooks, `5` Concurrency, `6` Async & Playwright E2E) | `0` падений / пропусков |
| **Кросс-процессный Docker Compose Smoke** | **2 / 2 пройдено** (`215 мс`, `Api` + отдельный `Worker` + `Postgres` + `RabbitMQ`) | `0` падений |
| **Покрытие `OrderPulse.QaFramework`** | **`94.32%`** (`863 / 915` строк) | `>= 85.00%` |
| **Нагрузка NBomber — доля ошибок** | **`0.00%`** (`900` запросов, `15с` смешанный REST + gRPC в Docker Compose) | `<= 1.00%` |
| **NBomber — `GET /api/v1/products`** | `375 ok`, **`P95 = 5.00 мс`** | `P95 <= 800 мс` |
| **NBomber — `POST /api/v1/orders`** (идемпотентный микс) | `225 ok`, **`P95 = 35.04 мс`** | `P95 <= 800 мс` |
| **NBomber — `gRPC BatchGetStock` (`h2c`)** | `300 ok`, **`P95 = 8.39 мс`** | `P95 <= 800 мс` |
| **Сверка целостности БД (`reconcile`)** | **`0` расхождений** (`8` товаров, `179` заказов) | `0` нарушений |
| **Аудит секретов Allure (`audit-allure`)** | **`0` утечек** (`76` unit + `434` integration + `26` compose файлов) | `0` утечек |
| **Дрейф миграций EF Core** | **`0` незамигрированных изменений**, проверено `Up -> Down(0) -> Up` | Чистый снапшот |

---

## Обзор архитектуры

```mermaid
flowchart LR
    UI["Playwright / Storefront SPA (wwwroot)"] -->|"HTTP/1.1 + SignalR :5000"| API["OrderPulse.Api (ASP.NET Core 8)"]
    QA_HTTP["QA REST & OpenAPI клиенты"] -->|"HTTP/1.1 :5000"| API
    QA_GRPC["QA gRPC клиент / NBomber"] -->|"gRPC h2c :5001"| API

    API -->|"EF Core + NpgsqlDataSource + FOR UPDATE"| PG[("PostgreSQL 16 (Domain + Outbox)")]
    API -->|"Post-Commit события"| HUB["SignalR Hub (/hubs/orders)"]
    HUB -->|"Live Push"| UI

    OUTBOX["OutboxPublisher (SKIP LOCKED + Batch Update)"] -->|"Чтение и отметка публикации"| PG
    OUTBOX -->|"AMQP Topic (orderpulse.events)"| RMQ["RabbitMQ 3.13 (+ DLX/DLQ)"]

    RMQ -->|"Чтение (Идемпотентно)"| WORKER["OrderPulse.Worker (Fulfillment)"]
    WORKER -->|"Переходы + Outbox + processed_messages"| PG
    WORKER -->|"Post-Commit HTTP POST + HMAC-SHA256"| WM["Webhook-приёмник (WireMock.Net)"]
    WORKER -->|"POST /api/v1/internal/realtime/notify"| API

    QA_DB["OrderDbVerifier (Dapper) & Reconcile"] -.->|"Прямая SQL-проверка"| PG
```

### Ключевые инженерные гарантии

1. **Изоляция QA от SUT на уровне компилятора**: `OrderPulse.QaFramework` и все функциональные/нагрузочные тестовые проекты имеют **ноль `<ProjectReference>`** на `src/*` (контролируется тестом `ArchitectureIsolationTests`).
2. **Точная денежная арифметика**: исключительно `decimal` в C# и `NUMERIC(18, 2)` в PostgreSQL — ноль полей `float`/`double` для денег.
3. **Конкурентность и сохранение остатков**:
   - SQL-инвариант `stock_available + stock_reserved = stock_total` (`ck_products_stock_conservation`).
   - Каноническая блокировка товаров по возрастанию UUID (`SELECT ... FROM products WHERE id = ANY(@ids) ORDER BY id ASC FOR UPDATE`), полностью исключающая multi-SKU дедлоки.
   - Транзакционная идемпотентность через `pg_advisory_xact_lock(hashtextextended(...))` и SHA-256 канонический `request_hash`.
   - Ротация refresh-токенов с **обнаружением повторного использования семейства токенов** (`REFRESH_TOKEN_REUSED`) и защитой от timing-атаки при логине.
4. **Чистая архитектура и практики .NET 8**: единые доменные константы (`OrderPulse.Fulfillment.Contracts`), сервисные абстракции в DI (`IAuthService`, `IProductService`, `IOrderService`, `IJwtTokenService`), `TimeProvider`, общий синглтон `NpgsqlDataSource`, модульные конфигурации EF Core (`IEntityTypeConfiguration<T>`) и отказоустойчивая изоляция post-commit доставки SignalR и вебхуков.
5. **Ноль слепых ожиданий `Task.Delay`**: детерминированный broadcast-приёмник событий (`OrderSignalRClient`), авто-ожидающие локаторы Playwright (`GetByTestId`) и ограниченный поллинг БД/DLQ/вебхуков (`BoundedPoller`) с подробной диагностикой при таймауте.
6. **Ноль утечек секретов**: рекурсивная очистка JSON/Regex/cURL (`SecretMasker`) + автоматический аудит `OrderPulse.CiTools audit-allure`, сканирующий каждый текстовый файл и содержимое `.zip`-архивов (JWT, Bearer/Basic, query-токены, HMAC-подписи, пароли в URL) перед загрузкой артефактов и публикацией GitHub Pages.

---

## 7-слойная пирамида тестирования

| Слой | Проект | Docker | Что проверяется |
| :--- | :--- | :---: | :--- |
| **1. Unit** | `OrderPulse.Tests.Unit` + `OrderPulse.Api.UnitTests` | Нет | `SecretMasker`, `CurlBuilder`, политика ретраев и таймаутов `ResilientHttpRequester` (`GET` против `POST` с/без `Idempotency-Key`), `BoundedPoller`, `FluentValidation`-контракты, `OpenApiContractValidator`, `SeededDataGenerator`, изоляция `.csproj`, `ProductionStartupGuard`, `OrderRequestHasher`, отказоустойчивость `WebhookDispatcher` и Realtime |
| **2. Database** | `OrderPulse.Tests.Database` | Да | `CHECK`-ограничения PostgreSQL, `ON DELETE RESTRICT`, частичный уникальный индекс `(user_id, idempotency_key)`, атомарность отката транзакций, обратимость миграций EF Core (`Up -> Down(0) -> Up`) и `HasPendingModelChanges == false` |
| **3. API / Contract / gRPC** | `OrderPulse.Tests.Api` | Да | Аутентификация и детекция переиспользования refresh-токена, RBAC (`Customer` / `Operator` / `Admin`), жизненный цикл заказа, валидация живой OpenAPI 3.0 схемы + граничный фаззинг (`< 500`), gRPC `InventoryService` (`h2c`), вебхуки HMAC-SHA256 (ретрай `503 -> 200`) |
| **4. Concurrency** | `OrderPulse.Tests.Concurrency` | Да | Гонки `Task.WhenAll`: оверселл (3 из 20), идемпотентность (20 параллельных -> 1 заказ), multi-SKU анти-дедлок (`[A,B]` против `[B,A]`), гонка Cancel vs Ship, параллельный post-commit поток SignalR |
| **5. End-to-End** | `OrderPulse.Tests.E2E` | Да | Полный пайплайн Outbox -> RabbitMQ -> Worker -> SignalR -> Webhook -> PostgreSQL, идемпотентный консьюмер + маршрутизация битых сообщений в DLQ, 4 UI E2E сценария на Chromium Playwright и **кросс-процессный Docker Compose E2E smoke**, проверяющий мост `Worker -> POST /api/v1/internal/realtime/notify -> API -> SignalR` |
| **6. Load & SLA** | `OrderPulse.LoadTests` | Да | Смешанный профиль NBomber (`GET /products`, идемпотентный `POST /orders`, gRPC `BatchGetStock`) с гейтами `FailRatio <= 1%` и `P95 <= 800 мс`, завершающийся глобальной SQL-сверкой `reconcile` |
| **7. CI & Security CLI** | `tools/OrderPulse.CiTools` | Нет / Да | `audit-allure`, `reconcile`, `check-coverage` (`OrderPulse.QaFramework >= 85%`), `allure-meta`, `ci-summary`, `install-browsers` |

---

## Быстрый старт (Windows PowerShell 5.1+)

```powershell
# 1. Восстановление пакетов по lock-файлу и сборка (0 предупреждений, NuGetAuditMode=all)
Copy-Item .env.example .env -Force
dotnet restore OrderPulse.sln --locked-mode
dotnet build OrderPulse.sln --no-restore

# 2. Установка Chromium для Playwright (кроссплатформенно, без требования pwsh 7)
dotnet run --project tools/OrderPulse.CiTools --no-build -- install-browsers

# 3. Быстрые оффлайн unit-тесты (без Docker)
dotnet test tests/OrderPulse.Tests.Unit --no-build --settings allure.runsettings
dotnet test tests/OrderPulse.Api.UnitTests --no-build --settings allure.runsettings

# 4. Полный многослойный прогон через Testcontainers (при запущенном Docker Desktop)
$env:TEST_SEED = "20261226"
dotnet test OrderPulse.sln --no-build --settings allure.runsettings --collect:"XPlat Code Coverage" --results-directory TestResults

# 5. Кросс-процессный стек Docker Compose + внешний E2E smoke + NBomber SLA + сверка БД
docker compose up -d --build --wait
Invoke-RestMethod http://127.0.0.1:5000/health

$env:TEST_BASE_URL = "http://127.0.0.1:5000"
$env:TEST_GRPC_URL = "http://127.0.0.1:5001"
$env:TEST_DB_CONNECTION = "Host=127.0.0.1;Port=5438;Database=orderpulse;Username=orderpulse;Password=orderpulse_local_dev_pwd"
$env:TEST_RABBITMQ_HOST = "127.0.0.1"
$env:TEST_RABBITMQ_PORT = "5672"
$env:TEST_RABBITMQ_USER = "orderpulse"
$env:TEST_RABBITMQ_PASSWORD = "orderpulse_local_rmq_pwd"
dotnet test tests/OrderPulse.Tests.E2E --no-build --filter "FullyQualifiedName~BackendAsyncPipelineAndDlqTests" --settings allure.runsettings

dotnet run --project tests/OrderPulse.LoadTests --no-build -- --base-url http://127.0.0.1:5000 --grpc-url http://127.0.0.1:5001 --duration 15
dotnet run --project tools/OrderPulse.CiTools --no-build -- reconcile

# 6. Форматирование, гейт покрытия QaFramework (>= 85%) и аудит секретов Allure
dotnet format OrderPulse.sln --verify-no-changes --no-restore
dotnet run --project tools/OrderPulse.CiTools --no-build -- check-coverage TestResults --assembly OrderPulse.QaFramework --min-line 85
dotnet run --project tools/OrderPulse.CiTools --no-build -- audit-allure allure-results
```
