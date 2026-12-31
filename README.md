# OrderPulse

[![CI](https://github.com/SufferHuj/OrderPulse/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/SufferHuj/OrderPulse/actions/workflows/ci.yml)
[![Allure Report](https://img.shields.io/badge/Allure-Report-FF6C37)](https://sufferhuj.github.io/OrderPulse/)
[![.NET 8](https://img.shields.io/badge/.NET-8-512BD4?logo=dotnet&logoColor=white)](global.json)

**English** · [Русский](#ru)

OrderPulse is an order and inventory service with a C# test automation framework built on .NET 8 and xUnit. The tests check that concurrent orders cannot reserve more stock than is available and that retrying an order with the same idempotency key does not create a duplicate.

The API saves orders and outgoing events in one PostgreSQL transaction. A worker processes events from RabbitMQ. Tests verify the resulting database records, SignalR updates and webhook deliveries.

## Test suites

| Suite | What it checks |
| --- | --- |
| [Framework unit tests](tests/OrderPulse.Tests.Unit/) | Project dependencies, HTTP retries, masking, test data and timeouts |
| [Service unit tests](tests/OrderPulse.Api.UnitTests/) | Startup configuration, fulfillment and notification failures |
| [Database](tests/OrderPulse.Tests.Database/) | Constraints, stock balances and reversible EF Core migrations |
| [API](tests/OrderPulse.Tests.Api/) | Authentication, permissions, REST and OpenAPI contracts, gRPC and webhooks |
| [Concurrency](tests/OrderPulse.Tests.Concurrency/) | Competing reservations, duplicate requests and order state transitions |
| [End to end](tests/OrderPulse.Tests.E2E/) | Playwright storefront flows, asynchronous fulfillment, SignalR and dead-letter handling |
| [Load](tests/OrderPulse.LoadTests/) | Response times and error rates under mixed REST and gRPC traffic |

## Project structure

The QA framework has its own API models. Only the test harness needs the application to start Kestrel and run migrations for integration tests. The same suites can target a running instance.

```text
src/
  OrderPulse.Api/           ASP.NET Core, EF Core, REST, gRPC, SignalR and storefront
  OrderPulse.Fulfillment/   Transactional outbox, RabbitMQ and notifications
  OrderPulse.Worker/        Standalone fulfillment process
tests/
  OrderPulse.QaFramework/   Clients, data generators, assertions and reporting
  OrderPulse.TestHarness/   Testcontainers, Kestrel, WireMock and migrations
  OrderPulse.Tests.*/       Framework and integration tests
  OrderPulse.Api.UnitTests/ Service unit tests
  OrderPulse.LoadTests/     NBomber scenarios
protos/                     Shared gRPC contract
tools/OrderPulse.CiTools/   Coverage, Allure audit and database reconciliation
```

## Quick start

From the repository root, use the [.NET 8 SDK](global.json) to build the solution and run both unit suites. Docker is optional for this step.

```sh
dotnet restore OrderPulse.sln --locked-mode
dotnet build OrderPulse.sln -c Release --no-restore
dotnet test tests/OrderPulse.Tests.Unit -c Release --no-build --settings allure.runsettings
dotnet test tests/OrderPulse.Api.UnitTests -c Release --no-build --settings allure.runsettings
```

## Running tests

Start Docker and leave `TEST_BASE_URL` unset. Testcontainers starts PostgreSQL and RabbitMQ, and the harness runs the API with an embedded consumer. On Linux, add `--with-deps` after `install-browsers` to install Chromium system dependencies.

```sh
dotnet run --project tools/OrderPulse.CiTools -c Release --no-build -- install-browsers
dotnet test OrderPulse.sln -c Release --no-build --settings allure.runsettings
```

Set `TEST_SEED` to reproduce generated data. To run a single suite, replace `OrderPulse.sln` in the test command with its project directory.

<details>
<summary>Separate worker and load tests</summary>

Use a disposable local stack with the [example configuration](.env.example). The load test creates accounts and orders. The final command stops the stack and preserves its data.

```sh
docker compose --env-file .env.example up -d --build --wait
dotnet run --project tests/OrderPulse.LoadTests -c Release --no-build -- --duration 15
dotnet run --project tools/OrderPulse.CiTools -c Release --no-build -- reconcile
docker compose --env-file .env.example down
```

To run the backend suite against the stack, set `TEST_BASE_URL=http://127.0.0.1:5000` before running `OrderPulse.Tests.E2E` with `--filter FullyQualifiedName~BackendAsyncPipelineAndDlqTests`. See [TestSettings](tests/OrderPulse.QaFramework/Config/TestSettings.cs) for overrides.

</details>

## CI and reports

[GitHub Actions](.github/workflows/ci.yml) checks formatting, locked dependencies and migration consistency. It runs the suites, checks framework coverage and load thresholds, then reconciles orders and stock in PostgreSQL.

CI scans Allure results for secrets before uploading them. Runs on `main` publish the [Allure report](https://sufferhuj.github.io/OrderPulse/). Raw Playwright traces may contain credentials and stay outside the public report.

---

<a id="ru"></a>

[English](#orderpulse) · **Русский**

OrderPulse — сервис управления заказами и складскими остатками с фреймворком автоматизированного тестирования на C#, .NET 8 и xUnit. Тесты проверяют, что при одновременном оформлении заказов нельзя зарезервировать больше товара, чем есть на складе, а повтор запроса с тем же ключом идемпотентности не создаёт второй заказ.

API сохраняет заказ и событие для отправки в одной транзакции PostgreSQL. Фоновый обработчик получает события из RabbitMQ. Тесты сверяют записи в базе данных, обновления через SignalR и доставку вебхуков.

## Что проверяется

| Набор | Проверки |
| --- | --- |
| [Модульные тесты фреймворка](tests/OrderPulse.Tests.Unit/) | Зависимости проектов, повторные HTTP-запросы, маскирование, генерация данных и таймауты |
| [Модульные тесты сервиса](tests/OrderPulse.Api.UnitTests/) | Конфигурация запуска, обработка заказов и сбои при отправке уведомлений |
| [База данных](tests/OrderPulse.Tests.Database/) | Ограничения, складские остатки и обратимость миграций EF Core |
| [API](tests/OrderPulse.Tests.Api/) | Аутентификация, права доступа, контракты REST и OpenAPI, gRPC и вебхуки |
| [Конкурентные запросы](tests/OrderPulse.Tests.Concurrency/) | Одновременное резервирование, дубли запросов и смена статусов заказа |
| [Сквозные тесты](tests/OrderPulse.Tests.E2E/) | Интерфейс магазина в Playwright, асинхронная обработка заказов, SignalR и очередь недоставленных сообщений |
| [Нагрузка](tests/OrderPulse.LoadTests/) | Время ответа и доля ошибок при смешанной нагрузке на REST и gRPC |

## Структура проекта

У тестового фреймворка собственные модели API. В интеграционных тестах только TestHarness подключает приложение для запуска Kestrel и проверки миграций. Тесты также могут работать с уже запущенным стендом.

```text
src/
  OrderPulse.Api/           ASP.NET Core, EF Core, REST, gRPC, SignalR и витрина магазина
  OrderPulse.Fulfillment/   Transactional Outbox, RabbitMQ и уведомления
  OrderPulse.Worker/        Отдельный процесс обработки заказов
tests/
  OrderPulse.QaFramework/   Клиенты, генераторы данных, проверки и отчёты
  OrderPulse.TestHarness/   Testcontainers, Kestrel, WireMock и миграции
  OrderPulse.Tests.*/       Тесты фреймворка и интеграционные тесты
  OrderPulse.Api.UnitTests/ Модульные тесты сервиса
  OrderPulse.LoadTests/     Нагрузочные сценарии NBomber
protos/                     Общий контракт gRPC
tools/OrderPulse.CiTools/   Покрытие, аудит Allure и сверка данных в БД
```

## Быстрый старт

Для сборки и запуска обоих наборов модульных тестов достаточно [.NET 8 SDK](global.json). Выполняйте команды из корня репозитория.

```sh
dotnet restore OrderPulse.sln --locked-mode
dotnet build OrderPulse.sln -c Release --no-restore
dotnet test tests/OrderPulse.Tests.Unit -c Release --no-build --settings allure.runsettings
dotnet test tests/OrderPulse.Api.UnitTests -c Release --no-build --settings allure.runsettings
```

## Запуск тестов

Запустите Docker и убедитесь, что переменная `TEST_BASE_URL` не задана. Testcontainers запустит PostgreSQL и RabbitMQ, а TestHarness — API со встроенным обработчиком событий. На Linux добавьте `--with-deps` после `install-browsers`, чтобы установить системные зависимости Chromium.

```sh
dotnet run --project tools/OrderPulse.CiTools -c Release --no-build -- install-browsers
dotnet test OrderPulse.sln -c Release --no-build --settings allure.runsettings
```

Для воспроизведения тестовых данных задайте `TEST_SEED`. Чтобы запустить один набор, замените `OrderPulse.sln` в команде тестирования на путь к его каталогу.

<details>
<summary>Отдельный процесс обработки заказов и нагрузочные тесты</summary>

Используйте отдельный локальный стенд с [тестовой конфигурацией](.env.example). Нагрузочный тест создаёт пользователей и заказы. Последняя команда останавливает стенд и сохраняет данные.

```sh
docker compose --env-file .env.example up -d --build --wait
dotnet run --project tests/OrderPulse.LoadTests -c Release --no-build -- --duration 15
dotnet run --project tools/OrderPulse.CiTools -c Release --no-build -- reconcile
docker compose --env-file .env.example down
```

Чтобы проверить обработку заказов на этом стенде, задайте `TEST_BASE_URL=http://127.0.0.1:5000` и запустите `OrderPulse.Tests.E2E` с фильтром `--filter FullyQualifiedName~BackendAsyncPipelineAndDlqTests`. Остальные параметры описаны в [TestSettings](tests/OrderPulse.QaFramework/Config/TestSettings.cs).

</details>

## CI и отчёты

[GitHub Actions](.github/workflows/ci.yml) проверяет форматирование, зафиксированные версии зависимостей и соответствие миграций модели данных. Затем запускает тесты, проверяет покрытие фреймворка и показатели нагрузки, сверяет заказы и остатки в PostgreSQL.

Перед загрузкой результатов CI проверяет файлы Allure на наличие секретов. После запуска в `main` публикуется [отчёт Allure](https://sufferhuj.github.io/OrderPulse/). Исходные трассировки Playwright могут содержать учётные данные, поэтому в публичный отчёт они не входят.
