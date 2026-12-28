# OrderPulse — Спецификация создания C# (.NET 8 LTS) SUT и многослойного QA Automation Framework

> [!IMPORTANT]
> Этот документ является актуальным самодостаточным ТЗ и пошаговой спецификацией репозитория **`OrderPulse`** (с учётом согласованных архитектурных и инфраструктурных уточнений).

---

## 1. Контекст, цель и инженерные принципы

### Место в инженерном портфолио

| Проект | Язык / парадигма | Домен | Главный фокус |
| :--- | :--- | :--- | :--- |
| **Cinescope** | Python (sync) | Кинотеатр | Классический синхронный QA-фреймворк |
| **LedgerFlow** | Python (async `FastAPI` + `pytest-asyncio`) | Финтех (счета, двойная запись) | Гонки на `asyncio.gather`, идемпотентность, WebSockets, Schemathesis, Locust |
| **OrderPulse** | **C# / .NET 8 LTS** (event-driven + microservices) | **E-commerce: заказы, склад, резервирование, fulfillment** | REST + OpenAPI + gRPC + RabbitMQ/Outbox + SignalR + Playwright UI + Testcontainers + WireMock.Net + NBomber + Allure.Net |

### Ключевые инженерные принципы (обязательны с первого коммита)

1. **Строгая изоляция QA от SUT на уровне компилятора**:
   - `OrderPulse.QaFramework`, `OrderPulse.Tests.Unit`, `OrderPulse.Tests.Api`, `OrderPulse.Tests.Concurrency`, `OrderPulse.Tests.E2E` и `OrderPulse.LoadTests` **не имеют** `<ProjectReference>` ни на один проект из `src/*` (отдельный архитектурный unit-тест проверяет `.csproj` на отсутствие ссылок на `src/`).
   - Запуск in-process Kestrel-хоста и применение/откат миграций EF Core инкапсулированы в `OrderPulse.TestHarness` (а офлайн unit-тесты самого SUT, такие как проверка `ProductionStartupGuard`, вынесены в `OrderPulse.Api.UnitTests` либо проверяются через изолированный запуск хоста, не смешивая DTO SUT с `QaFramework`).
2. **Нулевая терпимость к предупреждениям и дрейфу зависимостей**: `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, Roslyn analyzers, Central Package Management (`Directory.Packages.props`) и NuGet lockfiles (`packages.lock.json`; проверка через `dotnet restore --locked-mode` + `dotnet build --no-restore`, включая верификацию lockfiles в Linux SDK-контейнере против `NU1004`).
3. **Никаких `float`/`double` для денег**: только `decimal` в C# и `NUMERIC(18, 2)` в PostgreSQL.
4. **Никаких слепых `Task.Delay` в тестах**: все ожидания событий (SignalR, RabbitMQ/Outbox, Webhook, Playwright UI) строятся на `Channel<T>`, auto-waiting локаторах Playwright или bounded polling с чётким таймаутом и информативной диагностикой.
5. **Нулевые утечки секретов**:
   - Рекурсивная маскировка в HTTP/gRPC/SignalR/Playwright/исключениях.
   - Сырые архивы `playwright-trace.zip` (содержащие сетевые заголовки и тела) **никогда** не прикрепляются в публичный `allure-results` (сохраняются отдельно в `playwright-traces/`), а в Allure прикладываются только `failure-screenshot.png` и маскированный `browser-console.log`.
   - Автоматический CI-аудит `OrderPulse.CiTools audit-allure` сканирует каждый файл (включая вложенные `.zip`) в `allure-results` до загрузки артефактов и публикации в GitHub Pages.
6. **Воспроизводимость**: детерминированный `TEST_SEED` (`Bogus`) и полная изоляция данных между параллельными коллекциями xUnit.

---

## 2. Технологический стек (.NET 8 LTS)

### Требования к локальному окружению (Windows PowerShell)

- **.NET 8.0 SDK** (`winget install Microsoft.DotNet.SDK.8`)
- **Docker Desktop** (Linux containers) — нужен для `Testcontainers`, `docker compose` и интеграционных/E2E-тестов (офлайн unit-тесты работают без Docker)
- **PowerShell 5.1+** и **Git** (установка браузера Playwright выполняется кроссплатформенно через `OrderPulse.CiTools install-browsers`, без требования PowerShell 7 / `pwsh`)

### Карта технологий

| Слой | Технологии и NuGet-пакеты |
| :--- | :--- |
| **Runtime & Build** | `.NET 8.0 LTS`, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, `packages.lock.json`, `.editorconfig`, `.runsettings` |
| **SUT — API & Protocols** | `ASP.NET Core 8`, `Swashbuckle.AspNetCore` (OpenAPI 3.0), `Grpc.AspNetCore`, `Microsoft.AspNetCore.SignalR`, `Microsoft.AspNetCore.Authentication.JwtBearer`, `BCrypt.Net-Next` |
| **SUT — Data & Messaging** | `PostgreSQL 16`, `Npgsql.EntityFrameworkCore.PostgreSQL`, `EF Core 8 Migrations`, `RabbitMQ.Client` (**v7.x async API**), Transactional Outbox |
| **SUT — Мини-UI** | Статический SPA в `src/OrderPulse.Api/wwwroot/` (чистый HTML5 + CSS + ES-модули + локальный UMD bundle `@microsoft/signalr` 8.0.x в `wwwroot/lib/signalr.min.js`, **без Node.js/npm сборки**), все интерактивные элементы размечены `data-testid` |
| **QA — Test Runner & Assertions** | `xunit` (`2.9.x`), `xunit.runner.visualstudio` (**строго `2.8.2`** для совместимости с custom reporter `Allure.Xunit`), `FluentAssertions` (`7.x`, Apache-2.0) |
| **QA — HTTP / Contract / Mock** | `HttpClient`, `FluentValidation`, `NJsonSchema` / `Microsoft.OpenApi.Readers`, `WireMock.Net`, `Bogus` |
| **QA — gRPC & SignalR** | `Grpc.Net.Client`, `Google.Protobuf`, `Grpc.Tools`, `Microsoft.AspNetCore.SignalR.Client` |
| **QA — UI E2E** | `Microsoft.Playwright` (Chromium, Page Object Model, авто-скриншот + маскированная консоль в Allure, trace ZIP в `playwright-traces/`) |
| **QA — DB & Infra** | `Testcontainers.PostgreSql`, `Testcontainers.RabbitMq`, `Npgsql`, `Dapper` |
| **QA — Load & SLA** | `NBomber`, `NBomber.Http` |
| **QA — Reporting & Coverage** | `Allure.Xunit` (`2.12.x`), `coverlet.collector` (с исключением `[GeneratedCode]` / `obj/**`), агрегатор покрытия в `OrderPulse.CiTools check-coverage` |
| **CI/CD** | `GitHub Actions`, `GitHub Pages`, SHA-256 верифицированный `Allure CLI`, C#-утилита `tools/OrderPulse.CiTools` |

> [!TIP]
> **Критичная настройка Kestrel для gRPC + REST без TLS в Docker/CI:**
> В незашифрованном HTTP Kestrel не может обслуживать одновременно HTTP/1.1 и HTTP/2 (`h2c`) на одном порту. Настраиваются **два явных HTTP-порта** (с подавлением дефолтного `ASPNETCORE_HTTP_PORTS=8080` в Docker):
> - **Порт `5000`** (`Protocols = Http1`): REST API (`/api/v1/*`), Internal Realtime Notify (`/api/v1/internal/realtime/notify`), Swagger (`/swagger`), SignalR WebSockets (`/hubs/orders`), Health (`/health`), Статический Web UI (`/`).
> - **Порт `5001`** (`Protocols = Http2`): gRPC (`InventoryService`) по `h2c` (HTTP/2 cleartext).

---

## 3. Архитектура и структура Solution

### Схема взаимодействия компонентов

```mermaid
flowchart LR
    UI["Playwright / Browser UI (wwwroot)"] -->|"HTTP/1.1 + SignalR :5000"| API["OrderPulse.Api (ASP.NET Core 8)"]
    QA_HTTP["QA REST & OpenAPI Clients"] -->|"HTTP/1.1 :5000"| API
    QA_GRPC["QA gRPC Client / NBomber"] -->|"gRPC h2c :5001"| API

    API -->|"EF Core + FOR UPDATE + Advisory Lock"| PG[("PostgreSQL 16 (Domain + Outbox)")]
    API -->|"Post-Commit Events"| HUB["SignalR Hub (/hubs/orders)"]
    HUB -->|"Live Push"| UI

    OUTBOX["OutboxPublisher (SKIP LOCKED)"] -->|"Read & Mark Published"| PG
    OUTBOX -->|"AMQP Topic (orderpulse.events)"| RMQ["RabbitMQ 3.13 (+ DLX/DLQ)"]

    RMQ -->|"Consume (Idempotent)"| WORKER["OrderPulse.Worker (Fulfillment)"]
    WORKER -->|"State Transitions + Outbox + processed_messages"| PG
    WORKER -->|"Post-Commit HTTP POST + HMAC-SHA256"| WM["Webhook Target (WireMock.Net in Tests)"]
    WORKER -->|"POST /api/v1/internal/realtime/notify (X-Internal-Secret)"| API

    QA_DB["OrderDbVerifier (Dapper) & Reconcile"] -.->|"Direct SQL Checks"| PG
```

### Структура файлов и проектов (`OrderPulse.sln`)

```text
OrderPulse/
├── .editorconfig
├── .env.example
├── .gitattributes                       # Строго LF для *.yml, *.sh, *.proto, *.sql, *.json
├── .gitignore
├── allure.runsettings                   # xUnit ReporterSwitch=allure + ExcludeByAttribute для Coverlet
├── Directory.Build.props                # net8.0, Nullable, TreatWarningsAsErrors, Analyzers, LockFile
├── Directory.Packages.props             # Central Package Management (все версии NuGet в одном файле)
├── global.json                          # Фиксация .NET 8 SDK
├── OrderPulse.sln
├── README.md
├── docker-compose.yml                   # postgres, rabbitmq, orderpulse-api, orderpulse-worker
├── docker/
│   ├── Dockerfile.api                   # Multi-stage, curl для healthcheck, non-root USER $APP_UID
│   └── Dockerfile.worker                # Multi-stage, non-root USER $APP_UID
├── protos/
│   └── inventory.proto                  # Контракт gRPC InventoryService
├── src/
│   ├── OrderPulse.Fulfillment/          # Shared SUT library / Contracts для Fulfillment & Realtime Notification
│   ├── OrderPulse.Api/
│   │   ├── Configuration/               # Options + ProductionStartupGuard (JWT/BCrypt/Webhook/InternalSecret)
│   │   ├── Data/
│   │   │   ├── OrderPulseDbContext.cs
│   │   │   ├── Entities/                # User, RefreshToken, Product, Order, OrderItem, InventoryReservation, OutboxMessage, ProcessedMessage
│   │   │   └── Migrations/              # EF Core Migrations (обязательно обратимые Up/Down!)
│   │   ├── Services/                    # AuthService, ProductService, OrderService, OutboxPublisherService, FulfillmentProcessor, WebhookDispatcher
│   │   ├── Endpoints/                   # Health, Auth, Products, Orders, Admin, InternalRealtime
│   │   ├── Grpc/                        # InventoryGrpcService + Jwt auth
│   │   ├── Hubs/                        # OrdersHub (/hubs/orders) + IOrderRealtimeNotifier (InProcess / HttpInternal)
│   │   ├── Security/                    # JwtTokenService, PasswordHasher (Task.Run BCrypt), HmacSigner
│   │   ├── wwwroot/                     # Storefront & Operator Mini-UI (index.html, app.js, styles.css, lib/signalr.min.js)
│   │   └── Program.cs                   # App builder factory для реального Kestrel в TestHarness
│   └── OrderPulse.Worker/               # Standalone Generic Host (FulfillmentConsumer + HttpInternalHubNotifier)
├── tests/
│   ├── OrderPulse.QaFramework/          # СТРОГО 0 ссылок на src/* (только proto client stub)
│   │   ├── Config/TestSettings.cs
│   │   ├── Security/SecretMasker.cs
│   │   ├── Security/CurlBuilder.cs
│   │   ├── Http/ResilientHttpRequester.cs
│   │   ├── Http/ApiExceptions.cs
│   │   ├── Api/OrderPulseApiClient.cs
│   │   ├── Contracts/                   # Независимые record DTO + FluentValidation валидаторы
│   │   ├── OpenApi/OpenApiContractValidator.cs
│   │   ├── Grpc/InventoryGrpcClient.cs
│   │   ├── Realtime/OrderSignalRClient.cs
│   │   ├── Db/OrderDbVerifier.cs        # Npgsql + Dapper
│   │   ├── RabbitMq/RabbitMqInspector.cs
│   │   ├── Webhooks/WebhookMockServer.cs # Обёртка над WireMock.Net + HMAC верификация
│   │   ├── Ui/PlaywrightSession.cs      # Browser/Context lifecycle + screenshot/masked console в Allure, trace в отдельную папку
│   │   ├── Ui/Pages/                    # BasePage, LoginPage, CatalogPage, OrdersPage, AdminInventoryPage
│   │   └── Data/SeededDataGenerator.cs  # Bogus + TEST_SEED + per-test deterministic sub-seed
│   ├── OrderPulse.TestHarness/          # Dual-mode fixture: Testcontainers + реальный Kestrel (2 порта) ИЛИ External SUT
│   ├── OrderPulse.Tests.Unit/           # Layer 1a: офлайн тесты QaFramework + WireMock.Net + проверка архитектуры .csproj (0 ссылок на src/*)
│   ├── OrderPulse.Api.UnitTests/        # Layer 1b: офлайн тесты SUT (ProductionStartupGuard, HmacSigner и др., без Docker)
│   ├── OrderPulse.Tests.Database/       # Layer 2: SQL constraints, rollback, миграции Up->Down->Up + HasPendingModelChanges
│   ├── OrderPulse.Tests.Api/            # Layer 3: REST, Auth/Refresh/Reuse, RBAC, OpenAPI Contract, gRPC, Webhooks
│   ├── OrderPulse.Tests.Concurrency/    # Layer 4: Task.WhenAll (Oversell, Idempotency, Deadlock, Cancel vs Ship, SignalR)
│   ├── OrderPulse.Tests.E2E/            # Layer 5: Full Async Pipeline + DLQ/Idempotency + Playwright UI E2E
│   └── OrderPulse.LoadTests/            # Layer 6: NBomber mixed REST+gRPC profile + SLA gates
├── tools/
│   └── OrderPulse.CiTools/              # Layer 7: C# CLI (audit-allure, reconcile, allure-meta, ci-summary, check-coverage, install-browsers)
└── .github/
    └── workflows/ci.yml
```

---

## 4. Спецификация SUT (`OrderPulse.Api`, `OrderPulse.Worker` и Мини-UI)

### 4.1. Схема базы данных PostgreSQL 16

Все ограничения задаются **на уровне схемы PostgreSQL** (через EF Core Fluent API и миграции):

1. **`users`**
   - `id uuid PK`, `email varchar(255) NOT NULL UNIQUE`, `password_hash text NOT NULL`, `role varchar(32) NOT NULL CHECK (role IN ('Customer', 'Operator', 'Admin'))`, `is_active boolean NOT NULL DEFAULT true`, `created_at timestamptz NOT NULL`
2. **`refresh_tokens`**
   - `id uuid PK`, `user_id uuid NOT NULL REFERENCES users(id) ON DELETE RESTRICT`, `token_hash varchar(128) NOT NULL UNIQUE`, `family_id uuid NOT NULL`, `expires_at timestamptz NOT NULL`, `revoked_at timestamptz NULL`, `replaced_by_hash varchar(128) NULL`, `created_at timestamptz NOT NULL`
3. **`products`**
   - `id uuid PK`, `sku varchar(64) NOT NULL UNIQUE`, `name varchar(200) NOT NULL`, `price numeric(18,2) NOT NULL CHECK (price > 0)`, `currency varchar(3) NOT NULL CHECK (currency IN ('RUB', 'USD', 'EUR'))`
   - `stock_total integer NOT NULL CHECK (stock_total >= 0)`
   - `stock_available integer NOT NULL CHECK (stock_available >= 0)`
   - `stock_reserved integer NOT NULL CHECK (stock_reserved >= 0)`
   - `CONSTRAINT ck_products_stock_conservation CHECK (stock_available + stock_reserved = stock_total)`
   - `is_active boolean NOT NULL DEFAULT true`, `updated_at timestamptz NOT NULL`
4. **`orders`**
   - `id uuid PK`, `user_id uuid NOT NULL REFERENCES users(id) ON DELETE RESTRICT`
   - `status varchar(32) NOT NULL CHECK (status IN ('Reserved', 'Packed', 'Shipped', 'Cancelled'))`
   - `currency varchar(3) NOT NULL CHECK (currency IN ('RUB', 'USD', 'EUR'))`
   - `total_amount numeric(18,2) NOT NULL CHECK (total_amount > 0)`
   - `auto_fulfill boolean NOT NULL DEFAULT false`
   - `idempotency_key varchar(128) NULL`, `request_hash varchar(64) NULL`
   - `UNIQUE (user_id, idempotency_key)` (partial index `WHERE idempotency_key IS NOT NULL`)
   - `created_at timestamptz NOT NULL`, `updated_at timestamptz NOT NULL`
5. **`order_items`**
   - `id uuid PK`, `order_id uuid NOT NULL REFERENCES orders(id) ON DELETE RESTRICT`, `product_id uuid NOT NULL REFERENCES products(id) ON DELETE RESTRICT`
   - `quantity integer NOT NULL CHECK (quantity > 0)`, `unit_price numeric(18,2) NOT NULL CHECK (unit_price > 0)`
   - `UNIQUE (order_id, product_id)`
6. **`inventory_reservations`**
   - `id uuid PK`, `order_id uuid NOT NULL REFERENCES orders(id) ON DELETE RESTRICT`, `product_id uuid NOT NULL REFERENCES products(id) ON DELETE RESTRICT`
   - `quantity integer NOT NULL CHECK (quantity > 0)`
   - `status varchar(32) NOT NULL CHECK (status IN ('Active', 'Committed', 'Released'))`
   - `UNIQUE (order_id, product_id)`, `created_at timestamptz NOT NULL`, `updated_at timestamptz NOT NULL`
7. **`outbox_messages`**
   - `id uuid PK`, `event_type varchar(100) NOT NULL`, `routing_key varchar(100) NOT NULL`, `aggregate_id uuid NOT NULL`, `payload jsonb NOT NULL`, `correlation_id varchar(64) NOT NULL`, `created_at timestamptz NOT NULL`, `published_at timestamptz NULL`, `retry_count integer NOT NULL DEFAULT 0 CHECK (retry_count >= 0)`, `last_error text NULL`
   - Индекс `ix_outbox_unpublished ON outbox_messages (created_at) WHERE published_at IS NULL`
8. **`processed_messages`**
   - `message_id uuid NOT NULL`, `consumer_name varchar(100) NOT NULL`, `processed_at timestamptz NOT NULL`, `PRIMARY KEY (message_id, consumer_name)`

### 4.2. Железные бизнес-инварианты и конкурентность

1. **Закон сохранения склада (Inventory Conservation)**:
   - Для каждого товара всегда: `stock_available >= 0`, `stock_reserved >= 0`, `stock_available + stock_reserved == stock_total`.
   - Глобально по БД: `products.stock_reserved == COALESCE(SUM(inventory_reservations.quantity WHERE status = 'Active'), 0)`.
2. **Точность расчётов**:
   - Для каждого заказа: `orders.total_amount == SUM(order_items.quantity * order_items.unit_price)`.
   - Смешивание валют в одном заказе запрещено (`422 Unprocessable Entity`, `MIXED_CURRENCIES`).
   - Дублирующиеся `product_id` в одном запросе создания заказа отклоняются с `422 Unprocessable Entity` (`DUPLICATE_ORDER_ITEMS`).
3. **Защита от Deadlock (Multi-SKU)**:
   - Любая операция, модифицирующая несколько товаров (создание заказа, отмена, отгрузка), **обязана** сортировать `product_id` по возрастанию и блокировать строки запросом `SELECT ... FROM products WHERE id = ANY(@ids) ORDER BY id ASC FOR UPDATE`.
4. **Строгая идемпотентность (`POST /api/v1/orders`)**:
   - При наличии заголовка `Idempotency-Key` внутри транзакции берётся `SELECT pg_advisory_xact_lock(hashtextextended(@scopeKey, 0))` (где `scopeKey = $"{userId}:{idempotencyKey}"`).
   - Вычисляется канонический SHA-256 `request_hash` (отсортированные по `product_id` позиции `(product_id, quantity)` + `auto_fulfill`).
   - Если заказ с `(user_id, idempotency_key)` уже существует:
     - `request_hash` совпадает → вернуть исходный заказ со статусом **`200 OK`** и заголовком `X-Idempotent-Replay: true`, без повторного резервирования;
     - `request_hash` отличается → `409 Conflict` с кодом ошибки `IDEMPOTENCY_CONFLICT`.
5. **State Machine заказа (под `SELECT ... FROM orders WHERE id = @id FOR UPDATE`)**:
   - Создание заказа: атомарно резервирует `stock_available -= qty`, `stock_reserved += qty`, создаёт `order (Reserved)`, `order_items`, `inventory_reservations (Active)` и запись `OrderCreated` (`order.created`) в `outbox_messages`.
   - `Reserved → Packed` (Worker или `Operator`/`Admin`): обновляет статус, пишет `OrderStatusChanged` (`order.status_changed`) в `outbox_messages`.
   - `Packed → Shipped` (Worker или `Operator`/`Admin`): блокирует `order`, затем `products ORDER BY id ASC FOR UPDATE`, переводит `inventory_reservations` в `Committed`, уменьшает `stock_reserved -= qty` и `stock_total -= qty`, пишет `OrderStatusChanged` (`order.status_changed`) в `outbox_messages`.
   - `Reserved | Packed → Cancelled` (владелец заказа или `Operator`/`Admin`): блокирует `order`, затем `products ORDER BY id ASC FOR UPDATE`, переводит `inventory_reservations` в `Released`, возвращает `stock_reserved -= qty`, `stock_available += qty`, пишет `OrderStatusChanged` (`order.status_changed`) в `outbox_messages`.
   - Переход `Shipped → Cancelled` или `Cancelled → Packed/Shipped` запрещён (`409 Conflict`, код `INVALID_STATE_TRANSITION`).
6. **Transactional Outbox, Post-Commit SignalR и Хореография Fulfillment**:
   - Никакие сообщения в RabbitMQ, Webhooks и SignalR не отправляются до `await tx.CommitAsync()`.
   - `OutboxPublisherService` (активен в `OrderPulse.Api`) выбирает пачки через `SELECT ... FROM outbox_messages WHERE published_at IS NULL ORDER BY created_at LIMIT 50 FOR UPDATE SKIP LOCKED`, публикует в RabbitMQ (`MessageId = outbox.Id.ToString()`, `Persistent = true`) и обновляет `published_at`.
   - **Пошаговая хореография `FulfillmentConsumer`** (очередь `orderpulse.fulfillment.queue`, подписанная на `order.*`):
     - Внутри БД-транзакции вставляет `(message_id, 'fulfillment-worker')` в `processed_messages` (если уже обработано — `BasicAck` без повторных действий).
     - Для `order.created`: если `auto_fulfill == true` и заказ в статусе `Reserved` — переводит `Reserved → Packed` и пишет `OrderStatusChanged` в `outbox_messages`.
     - Для `order.status_changed`: если `new_status == Packed` и `order.auto_fulfill == true` и заказ всё ещё `Packed` — переводит `Packed → Shipped` (списывает `stock_reserved` и `stock_total`, `Committed`) и пишет `OrderStatusChanged` в `outbox_messages`; если заказ тем временем был `Cancelled` или уже `Shipped` — переход пропускается без ошибки.
     - **Строго после коммита БД-транзакции**: отправляет уведомление через `IOrderRealtimeNotifier` (если статус/остатки изменились) и диспатчит исходящий Webhook (`order.created` / `order.status_changed`) с до 3 попытками при `5xx`/сетевых ошибках.

### 4.3. Контракты API, gRPC, SignalR, RabbitMQ и Webhooks

#### REST API (`/api/v1/*`, порт `5000`)

| Метод и путь | Роль | Назначение и ключевые статусы |
| :--- | :--- | :--- |
| `GET /health` | Public | Проверка живости API + доступности PostgreSQL и RabbitMQ (`200` / `503`) |
| `POST /api/v1/auth/register` | Public | Регистрация (`Customer`), `201` / `409` (duplicate email) / `422` |
| `POST /api/v1/auth/login` | Public | Выдача `access_token` + `refresh_token`, `200` / `401` |
| `POST /api/v1/auth/refresh` | Public | Ротация refresh-токена; при reuse уже отозванного токена — отзыв всей `family_id` + `401` |
| `POST /api/v1/auth/logout` | Auth | Отзыв текущего refresh-токена (`204`) |
| `GET /api/v1/auth/me` | Auth | Профиль текущего пользователя (`200`) |
| `GET /api/v1/products` | Public / Auth | Список активных товаров с остатками (`?limit=50&offset=0`, `ORDER BY created_at/sku`) |
| `GET /api/v1/products/{id}` | Public / Auth | Карточка товара (`200` / `404`) |
| `POST /api/v1/admin/products` | `Admin` | Создание товара (`201` / `403` / `409` duplicate SKU) |
| `PATCH /api/v1/admin/products/{id}/stock` | `Operator`, `Admin` | Пополнение/корректировка `stock_total` (`delta`), защита от `stock_available < 0` (`200` / `409`) |
| `POST /api/v1/orders` | Auth | Создание заказа с поддержкой `Idempotency-Key` и `auto_fulfill` (`201` create / `200` replay + `X-Idempotent-Replay: true` / `409` out-of-stock или idempotency conflict / `422`) |
| `GET /api/v1/orders` | Auth | Свои заказы для `Customer`, все заказы для `Operator`/`Admin` (`?limit=50&offset=0`, `ORDER BY created_at DESC`) |
| `GET /api/v1/orders/{id}` | Owner / `Operator` / `Admin` | Детали заказа с `items` (`200` / `403` чужой заказ / `404`) |
| `POST /api/v1/orders/{id}/cancel` | Owner / `Operator` / `Admin` | Отмена заказа (`200` / `409` если уже `Shipped`/`Cancelled`) |
| `POST /api/v1/orders/{id}/advance` | `Operator`, `Admin` | Ручной перевод статуса `Reserved → Packed → Shipped` (`200` / `409`) |
| `POST /api/v1/internal/realtime/notify` | Internal (`X-Internal-Secret`) | Скрытый из публичного OpenAPI эндпоинт для доставки post-commit SignalR-событий из standalone `OrderPulse.Worker` |

Все ошибки возвращаются в едином формате **RFC 7807 `ProblemDetails`** с обязательными расширениями `error_code` и `trace_id`.

#### gRPC (`protos/inventory.proto`, порт `5001`, HTTP/2 `h2c`)

- Сервис `orderpulse.inventory.v1.InventoryService`:
  - `GetStock(GetStockRequest) returns (StockResponse)` — `Auth` (JWT в gRPC metadata `authorization: Bearer ...`)
  - `ListLowStock(ListLowStockRequest) returns (ListLowStockResponse)` — `Operator` / `Admin`
  - `AdjustStock(AdjustStockRequest) returns (StockResponse)` — `Operator` / `Admin` (под `FOR UPDATE`, возвращает `StatusCode.FailedPrecondition` при попытке увести `stock_available < 0`, `StatusCode.NotFound` при несуществующем товаре, `StatusCode.PermissionDenied` для `Customer`, публикует SignalR `StockUpdated`)
  - `BatchGetStock(BatchGetStockRequest) returns (BatchGetStockResponse)` — `Auth`, используется в том числе в нагрузочном профиле NBomber.

#### SignalR Hub (`/hubs/orders`, порт `5000`)

- Авторизация по JWT (заголовок `Authorization: Bearer ...` или query `?access_token=...` для браузера — обязательно маскируется в `SecretMasker`!).
- При подключении клиент автоматически добавляется в группу `user:{userId}`, а `Operator`/`Admin` дополнительно в `role:operators`.
- События:
  - `OrderCreated(OrderEventDto)` — рассылается строго в `user:{order.UserId}` и `role:operators`.
  - `OrderStatusChanged(OrderStatusChangedEventDto)` — рассылается строго в `user:{order.UserId}` и `role:operators`.
  - `StockUpdated(StockUpdatedEventDto)` — рассылается всем подключённым клиентам (`Clients.All`), чтобы каталог товаров мгновенно обновлялся в реальном времени.

#### RabbitMQ топология (`RabbitMQ.Client` v7 async)

- Основной exchange: `orderpulse.events` (`type: topic`, `durable: true`)
- Dead-letter exchange: `orderpulse.dlx` (`type: direct`, `durable: true`)
- Очередь fulfillment: `orderpulse.fulfillment.queue` (bind `order.*`, аргументы `x-dead-letter-exchange: orderpulse.dlx`, `x-dead-letter-routing-key: fulfillment.dead`)
- Очередь DLQ: `orderpulse.fulfillment.dlq` (bind `fulfillment.dead`)
- Невалидный poison-message уходит в `BasicNackAsync(requeue: false)` → попадает в `orderpulse.fulfillment.dlq`.

#### Исходящие Webhooks

- Если задан `Webhooks:TargetUrl`, после коммита события отправляется `POST {TargetUrl}` с заголовками:
  - `X-OrderPulse-Event`: `order.created` / `order.status_changed`
  - `X-OrderPulse-Delivery`: `<message_id>`
  - `X-OrderPulse-Signature`: `sha256=<HMAC_SHA256(body, Webhooks:SigningSecret)>`
- Ретраи при `5xx` / сетевых ошибках (до 3 попыток с короткой задержкой).

#### Безопасность SUT и Авто-миграции

- Пароли хешируются через `BCrypt.Net-Next` внутри `Task.Run(...)`. `Security:BcryptWorkFactor`: `11` в `Production`, `4` в `Testing`/`CI`.
- **Production Startup Guard**: если `ASPNETCORE_ENVIRONMENT=Production`, приложение обязано упасть при старте (fail-fast), если:
  - `Jwt:SecretKey` короче 32 байт или содержит дефолтный плейсхолдер;
  - `Security:BcryptWorkFactor < 10`;
  - `Security:InternalApiSecret` пустой, короче 16 символов или равен дефолтному плейсхолдеру;
  - `Webhooks:SigningSecret` пустой при включённом `Webhooks:TargetUrl`.
- При `Database:AutoMigrate=true` (в `docker-compose.yml` и `TestHarness`) `OrderPulse.Api` на старте под PostgreSQL advisory lock применяет `MigrateAsync()` и идемпотентно создаёт bootstrap-администратора и оператора из env (`BOOTSTRAP_ADMIN_EMAIL`, `BOOTSTRAP_ADMIN_PASSWORD`, `BOOTSTRAP_OPERATOR_EMAIL`, `BOOTSTRAP_OPERATOR_PASSWORD`).

#### Встроенный мини-UI (`src/OrderPulse.Api/wwwroot/`)

Быстрое статическое веб-приложение (чистый HTML/CSS/ES-модули + локальный `wwwroot/lib/signalr.min.js`, без npm):
- **Экран авторизации/регистрации**: `data-testid="email-input"`, `data-testid="password-input"`, `data-testid="login-submit"`, `data-testid="register-tab"`, `data-testid="auth-error"`.
- **Каталог и корзина**: карточки товаров `data-testid="product-card-{sku}"`, отображение `data-testid="product-available-{sku}"`, кнопка `data-testid="add-to-cart-{sku}"`, чекбокс `data-testid="auto-fulfill-toggle"`, кнопка `data-testid="checkout-submit"`.
- **Мои заказы (с live-статусами через SignalR)**: список `data-testid="order-row-{orderId}"`, бейдж статуса `data-testid="order-status-{orderId}"` (обновляется в реальном времени без перезагрузки страницы), кнопка `data-testid="cancel-order-{orderId}"`.
- **Панель оператора/админа** (видна только для `Operator`/`Admin`): `data-testid="admin-panel"`, форма создания товара, `data-testid="stock-delta-{sku}"`, `data-testid="stock-apply-{sku}"`, `data-testid="advance-order-{orderId}"`.

---

## 5. Спецификация QA-фреймворка (`OrderPulse.QaFramework`)

> [!WARNING]
> **Строгое правило:** `OrderPulse.QaFramework.csproj` **не имеет** ссылок на `src/*`. Все DTO, enum-ы и SQL-запросы независимы.

### Модули фреймворка

1. **`Security/SecretMasker.cs` + `CurlBuilder.cs`**:
   - Константа `MaskPlaceholder = "***REDACTED***"`.
   - Рекурсивная маскировка `JsonNode` (ключи, содержащие `password`, `passwd`, `secret`, `token`, `authorization`, `cookie`, `set_cookie`, `api_key`, `signature`, `private_key`, `jwt`, кроме безопасного `token_type`).
   - Regex-маскировка строк: JWT (`(?<![A-Za-z0-9_-])eyJ[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}\.[A-Za-z0-9_-]{5,}(?![A-Za-z0-9_-])`), `Bearer ...`, `Basic ...`, `sha256=[0-9a-fA-F]{64}` в заголовках подписи, URL userinfo (`://user:pass@`), query-параметры (`access_token=`, `token=`, `password=`, `secret=`, `api_key=`), inline `key=value` и динамически зарегистрированные секреты (`RegisterSecret(secret)`).
   - `BuildMaskedCurl(HttpRequestMessage, body, secrets)` — валидная copy-paste `curl` команда с маскировкой заголовков, URL и тела.
2. **`Http/ResilientHttpRequester.cs`**:
   - Каждый запрос оформляется как `AllureApi.Step($"HTTP {method} {maskedUrl}", ...)` с вложениями `Request cURL` и `Response {statusCode}` (masked JSON с `elapsed_ms`, `headers`, `body`).
   - **Умные ретраи**: повторяются при `HttpRequestException` / `502, 503, 504` с экспоненциальным backoff **только** для `GET/HEAD/OPTIONS/PUT/DELETE` или `POST` с непустым заголовком `Idempotency-Key`. Обычный `POST` без `Idempotency-Key` **никогда** не ретраится.
   - `SendAsync(...)` → `UnexpectedStatusException`; `SendAndValidateAsync<TResponse>(...)` → `FluentValidation` → `ContractValidationException` (все тексты ошибок проходят через `SecretMasker`).
3. **`Api/OrderPulseApiClient.cs`**:
   - Типизированный фасад (`Auth`, `Products`, `Orders`, `Admin`, `Health`), иммутабельный `WithToken(string accessToken)` (безопасно для `Task.WhenAll`) и `RawAsync(...)`.
4. **`OpenApi/OpenApiContractValidator.cs`**:
   - Загружает живой `/swagger/v1/swagger.json`, парсит через `NJsonSchema` / `Microsoft.OpenApi.Readers`, валидирует реальные JSON-ответы эндпоинтов против схемы и проверяет отсутствие `500` на граничных payload-ах.
5. **`Grpc/InventoryGrpcClient.cs`**:
   - Типизированный клиент поверх `GrpcChannel` (HTTP/2 cleartext), Allure-шаги с маскировкой `authorization`.
6. **`Realtime/OrderSignalRClient.cs`**:
   - Обёртка над `HubConnection` с потокобезопасным `Channel<RealtimeEnvelope>` и `WaitForEventAsync<T>(predicate, timeout)` без `Task.Delay`.
7. **`Db/OrderDbVerifier.cs`**:
   - Прямые проверки через `Npgsql` + `Dapper`: `GetProductStockAsync`, `GetOrderSnapshotAsync`, `AssertProductConservationAsync`, `AssertOrderTotalMatchesItemsAsync`, `WaitForOutboxPublishedAsync`, `WaitForMessageProcessedAsync`, `VerifyGlobalIntegrityAsync`.
8. **`RabbitMq/RabbitMqInspector.cs`**:
   - Проверка топологии, публикация дубликатов/poison-сообщений и проверка попадания в `orderpulse.fulfillment.dlq`.
9. **`Webhooks/WebhookMockServer.cs`**:
   - Обёртка над `WireMock.Net` (`Scenario` `503 → 200`), `WaitForWebhookAsync(predicate, timeout)` и проверка HMAC-SHA256 `X-OrderPulse-Signature`.
10. **`Ui/PlaywrightSession.cs` + `Ui/Pages/*`**:
    - Chromium (`PW_HEADED=1` для отладки), изолированный `IBrowserContext` на тест.
    - При падении теста в Allure прикрепляются `failure-screenshot.png` и маскированный `browser-console.log`, а `playwright-trace.zip` сохраняется в отдельную локальную папку `playwright-traces/` (вне публичного `allure-results`).
    - Page Objects строго на `GetByTestId(...)` и auto-waiting `Expect(...)`.
11. **`Data/SeededDataGenerator.cs`**:
    - Детерминированный `Bogus` на базе `Hash(TEST_SEED, testUniqueName)`.

### Dual-mode Test Harness (`tests/OrderPulse.TestHarness`)

- **Режим 1 (по умолчанию, `TEST_BASE_URL` не задан)**: поднимает через `Testcontainers` `postgres:16-alpine` и `rabbitmq:3.13-management-alpine`, запускает `WireMockServer`, стартует **реальный Kestrel** (`OrderPulse.Api` с `Fulfillment:EmbeddedConsumer=true`) на двух свободных TCP-портах (`127.0.0.1:0` для `Http1` и `Http2`).
- **Режим 2 (External SUT, задан `TEST_BASE_URL`)**: подключается к внешнему стеку (`docker compose` или нативно запущенным сервисам в CI).

---

## 6. Матрица 7 слоёв тестирования

| Слой | Проект | Docker нужен? | Что проверяет |
| :--- | :--- | :---: | :--- |
| **1. Unit (QA Framework & SUT Guards)** | `OrderPulse.Tests.Unit` + `OrderPulse.Api.UnitTests` | **Нет** | `SecretMasker`, `CurlBuilder`, `ResilientHttpRequester` на `WireMock.Net` (ретраи `GET` 503, запрет ретрая `POST` без `Idempotency-Key`, разрешение ретрая `POST` с `Idempotency-Key`, исключения без утечек), `SeededDataGenerator`, архитектурный тест отсутствия ссылок `QaFramework` на `src/*`, `ProductionStartupGuard`. |
| **2. Database & Migrations** | `OrderPulse.Tests.Database` | Да | Все `CHECK`-ограничения, `ON DELETE RESTRICT`, partial unique `(user_id, idempotency_key)` и `sku`, `ROLLBACK` транзакции, обратимость миграций EF Core (`Up → Down → Up`) и отсутствие незафиксированных изменений модели (`HasPendingModelChanges`). |
| **3. API, Contract, gRPC & Webhooks** | `OrderPulse.Tests.Api` | Да | `/health`; Auth lifecycle + **refresh token reuse detection**; RBAC (`Customer` / `Operator` / `Admin`, чужой заказ `403`, защита internal endpoint); CRUD товаров и заказов (`422` mixed currency / duplicate SKU); **OpenAPI Contract Validation** + boundary fuzzing без `500`; **gRPC `InventoryService`**; **Webhooks** (HMAC + ретрай `503 → 200`). |
| **4. Concurrency & Race Conditions** | `OrderPulse.Tests.Concurrency` | Да | 5 сценариев `Task.WhenAll`: Oversell Race (3 из 20), Idempotency Race (1 `201` + 19 `200` replay, 1 заказ в БД), Multi-SKU Anti-Deadlock (`[A,B]` vs `[B,A]`), Cancel vs Ship Race (1 `200`, 1 `409`), Concurrent SignalR Stream (10 заказов → 10 post-commit событий). |
| **5. End-to-End (Backend + Playwright UI)** | `OrderPulse.Tests.E2E` | Да | **Backend Async E2E** (`auto_fulfill=true` → Outbox → RabbitMQ → Worker → `Reserved → Packed → Shipped` → SignalR → Webhook → DB verification) + **Idempotent Consumer & DLQ**. **Playwright UI E2E**: 1) покупка 2 товаров с `auto_fulfill` и live-статусом `Shipped` без reload; 2) заказ без `auto_fulfill` → отмена в UI → live-возврат остатка; 3) RBAC в UI + пополнение склада админом с live-обновлением; 4) негативный логин без утечек. |
| **6. Load Testing & Post-Load Reconcile** | `OrderPulse.LoadTests` | Да | Смешанный профиль **NBomber** (`GET /products`, `POST /orders` с уникальными и повторными `Idempotency-Key` на предзаготовленном запасе SKU и пуле токенов, gRPC `BatchGetStock`) 15–20 сек. Жёсткие SLA: `FailRatio <= 0.01`, `P95 <= 800ms`, затем `OrderPulse.CiTools reconcile`. |
| **7. CI Tools & Security Audit** | `OrderPulse.CiTools` | Нет / Да | Команды: `audit-allure` (включая скан `.zip`), `reconcile`, `allure-meta`, `ci-summary`, `check-coverage` (мердж Cobertura XML и проверка `>= 85%` line coverage для `OrderPulse.QaFramework`), `install-browsers`. |

---

## 7. Инфраструктура, Docker и локальные команды

### Docker Compose (`docker-compose.yml`)

- `postgres` (`postgres:16-alpine`) с healthcheck `pg_isready` и томом `orderpulse_pgdata`
- `rabbitmq` (`rabbitmq:3.13-management-alpine`) с healthcheck `rabbitmq-diagnostics -q ping`
- `orderpulse-api` (`docker/Dockerfile.api`, Debian `aspnet:8.0` с установленным `curl` и `USER $APP_UID`, `ASPNETCORE_HTTP_PORTS=""`, порты `5000` и `5001`, healthcheck `curl -fsS http://127.0.0.1:5000/health`, `Database__AutoMigrate=true`, `Fulfillment__EmbeddedConsumer=false`)
- `orderpulse-worker` (`docker/Dockerfile.worker`, `USER $APP_UID`, `depends_on` healthy postgres, rabbitmq, orderpulse-api, доставка SignalR через `POST http://orderpulse-api:5000/api/v1/internal/realtime/notify`)

### Команды для `README.md` (Windows PowerShell 5.1+)

```powershell
# 1. Подготовка и сборка
Copy-Item .env.example .env
dotnet restore --locked-mode
dotnet build --no-restore

# 2. Установка браузера Playwright (кроссплатформенно, без требования pwsh)
dotnet run --project tools/OrderPulse.CiTools -- install-browsers

# 3. Быстрые офлайн unit-тесты (Docker не нужен)
dotnet test tests/OrderPulse.Tests.Unit --no-build --settings allure.runsettings
dotnet test tests/OrderPulse.Api.UnitTests --no-build --settings allure.runsettings

# 4. Полный прогон всех слоёв через Testcontainers (Docker Desktop запущен)
$env:TEST_SEED = "20261226"
dotnet test --no-build --settings allure.runsettings

# 5. Docker Compose стек + NBomber нагрузка + глобальная сверка БД
docker compose up -d --build --wait
Invoke-RestMethod http://127.0.0.1:5000/health
dotnet run --project tests/OrderPulse.LoadTests -- --base-url http://127.0.0.1:5000 --grpc-url http://127.0.0.1:5001 --duration 15
dotnet run --project tools/OrderPulse.CiTools -- reconcile

# 6. Форматирование, покрытие и аудит секретов в Allure
dotnet format --verify-no-changes
dotnet run --project tools/OrderPulse.CiTools -- check-coverage TestResults --assembly OrderPulse.QaFramework --min-line 85
dotnet run --project tools/OrderPulse.CiTools -- audit-allure allure-results
```

---

## 8. CI/CD пайплайн (`.github/workflows/ci.yml`)

1. **`quality-and-unit`** (`ubuntu-latest`):
   - `actions/setup-dotnet@v4` (`8.0.x`, кэш по `**/packages.lock.json`)
   - `dotnet restore --locked-mode`
   - `dotnet format --verify-no-changes`
   - `dotnet build --no-restore --configuration Release` (`TreatWarningsAsErrors=true`)
   - Прогон `OrderPulse.Tests.Unit` и `OrderPulse.Api.UnitTests` с `--settings allure.runsettings --collect:"XPlat Code Coverage"`
   - `OrderPulse.CiTools audit-allure allure-results-unit`
   - Загрузка `allure-results-unit` и `coverage-unit`

2. **`integration-e2e-and-load`** (`ubuntu-latest`, `needs: quality-and-unit`):
   - Установка системных зависимостей и Chromium (`OrderPulse.CiTools install-browsers --with-deps`)
   - Разрешение `TEST_SEED`
   - Прогон `Tests.Database`, `Tests.Api`, `Tests.Concurrency`, `Tests.E2E` (через Testcontainers + Kestrel + WireMock) со сбором покрытия и `allure-results-integration`
   - Скачивание `coverage-unit` + проверка `OrderPulse.CiTools check-coverage` (`OrderPulse.QaFramework >= 85%` line coverage)
   - Поднятие `docker compose up -d --build --wait` → проверка кросс-процессного стека (`API + Worker`), прогон `OrderPulse.LoadTests` (NBomber SLA: `p95 <= 800ms`, `fail_ratio <= 0.01`) + `OrderPulse.CiTools reconcile`
   - `OrderPulse.CiTools audit-allure allure-results-integration --secret-env BOOTSTRAP_ADMIN_PASSWORD --secret-env BOOTSTRAP_OPERATOR_PASSWORD`
   - `OrderPulse.CiTools ci-summary` → `$GITHUB_STEP_SUMMARY`
   - Загрузка `allure-results-integration`

3. **`build-allure-report`** (`needs: [quality-and-unit, integration-e2e-and-load]`, `main`):
   - Скачивание `allure-results-*`, финальный `audit-allure`
   - Подтягивание `history/*.json` с GitHub Pages (с graceful fallback на `404` при первом деплое)
   - `OrderPulse.CiTools allure-meta allure-results`
   - Скачивание `Allure CLI` с обязательной проверкой **SHA-256** → `allure generate --clean -o allure-report` → `upload-pages-artifact`

4. **`deploy-allure-pages`** (`needs: build-allure-report`, `environment: github-pages`):
   - `actions/deploy-pages@v5`

---

## 9. Поэтапный план реализации (M1–M7) и чеклист самоаудита

- **M1 — Каркас Solution & Build Hygiene**: конфиги сборки, `.sln`, проекты, `protos/inventory.proto`, `dotnet build`.
- **M2 — SUT Backend & Mini-UI**: EF Core + обратимая миграция, Auth + Guard, Products/Orders (`FOR UPDATE`, advisory lock), Outbox + RabbitMQ v7 + DLQ + `processed_messages`, `InternalRealtime` + SignalR, gRPC, Webhooks, `wwwroot/`.
- **M3 — QA-фреймворк, `CiTools` и Unit-тесты**: все модули `OrderPulse.QaFramework`, `OrderPulse.CiTools`, зелёные `OrderPulse.Tests.Unit` и `OrderPulse.Api.UnitTests`.
- **M4 — TestHarness + Layers 2 & 3**: `OrderPulse.TestHarness` (dual-mode), зелёные `Tests.Database` и `Tests.Api`.
- **M5 — Layers 4 & 5**: 5 concurrency-тестов, Backend Async E2E + DLQ, 4 Playwright UI E2E сценария.
- **M6 — Layer 6 + Docker Compose**: `Dockerfile.api`, `Dockerfile.worker`, `docker-compose.yml`, `OrderPulse.LoadTests` (NBomber) + `reconcile`.
- **M7 — CI/CD, кроссплатформенные Lockfiles, Документация и Финальный Самоаудит**: синхронизация и проверка `packages.lock.json` в Linux SDK-контейнере, `.github/workflows/ci.yml`, `README.md`, полный прогон всех проверок.

### Чеклист финального самоаудита (Definition of Done)

- [ ] `OrderPulse.QaFramework` не имеет `<ProjectReference>` ни на один проект из `src/` (подтверждено автотестом).
- [ ] `dotnet restore --locked-mode` (на Windows и в Linux-контейнере), `dotnet build --no-restore` (0 warnings с `TreatWarningsAsErrors=true`), `dotnet format --verify-no-changes` проходят чисто.
- [ ] В коде SUT и QA нет `float`/`double` для денежных сумм — только `decimal` и `NUMERIC(18, 2)`.
- [ ] В тестах нет слепых `Task.Delay(...)` / `Thread.Sleep(...)` для ожидания асинхронных событий или UI.
- [ ] Миграции EF Core полностью обратимы (`Up → Down → Up` без ошибок) и `HasPendingModelChanges() == false`.
- [ ] Покрытие `OrderPulse.QaFramework` >= 85% line coverage (без учёта сгенерированного protobuf-кода).
- [ ] `OrderPulse.CiTools audit-allure` возвращает `0 secret leaks` (включая сканирование `.zip` вложений, проверку `access_token`, JWT, паролей и HMAC-подписей).
- [ ] Все 5 concurrency-тестов проходят стабильно без deadlock-ов и нарушений `stock_available + stock_reserved == stock_total`.
- [ ] `docker compose up -d --build --wait` поднимает весь стек с healthy-статусами и non-root контейнерами, NBomber проходит SLA (`p95 <= 800ms`, `fail_ratio <= 1%`), и последующий `reconcile` подтверждает 0 расхождений в PostgreSQL.
