# OrderFlow — E-Commerce Orders & Payments API

![CI](https://github.com/eksllbrs-xx/orderflow-ecommerce-api/actions/workflows/ci.yml/badge.svg)
![.NET](https://img.shields.io/badge/.NET-10%20LTS-512BD4?logo=dotnet&logoColor=white)
![MySQL](https://img.shields.io/badge/MySQL-8.4-4479A1?logo=mysql&logoColor=white)
![Redis](https://img.shields.io/badge/Redis-8-DC382D?logo=redis&logoColor=white)
![License](https://img.shields.io/badge/license-MIT-green)

A REST API for an online shop, built with **ASP.NET Core 10**, **MySQL** and **Redis**. It focuses on the parts of e-commerce that go wrong in production: **overselling stock, double-charging on retries, and duplicate or late payment webhooks.**

Payments go through **FakePay**, a payment-gateway simulator included in this repository. It has signed webhooks, retries, duplicate deliveries and refunds, so the whole system runs locally **with no third-party account or subscription**.

> **Project status:  all five planned steps done.** Accounts, the product catalog and its cache, the cart, stock reservation and idempotent checkout, payments through the bundled FakePay simulator with signed webhooks, order expiry, cancellation, shipping, delivery and admin refunds, health checks, Docker Compose and CI. Known gaps are listed under [possible next steps](#possible-next-steps).

## What it demonstrates

| Problem | Approach | Design note |
|---|---|---|
| Two buyers, one item left | Atomic conditional `UPDATE` reserves stock; zero rows updated → `409` | [ADR-002](docs/decisions.md#adr-002-reserve-stock-with-conditional-updates) |
| Client retries a checkout | `Idempotency-Key` header; the original response is replayed | [ADR-003](docs/decisions.md#adr-003-idempotency-keys-for-checkout) |
| Webhook delivered twice, forged, or late | HMAC signature + timestamp, event dedupe in the same transaction, refund if paid after expiry | [ADR-004](docs/decisions.md#adr-004-webhook-security-and-exactly-once-effects) |
| Two admins change one order at once | The order row is locked first (`SELECT … FOR UPDATE`), so changes queue instead of deadlocking; a version token is the second guard | [ADR-009](docs/decisions.md#adr-009-lock-the-order-row-before-changing-its-status) |
| Customer never pays | Background worker expires the order and returns the stock | [requirements](docs/requirements.md) (FR-9) |
| Calling a slow gateway | The payment session is its own call, outside the checkout transaction, and safe to repeat | [ADR-008](docs/decisions.md#adr-008-start-the-payment-with-its-own-call-not-inside-checkout) |
| "How much did we sell this week?" | Admin reports as single SQL aggregates over the order history, counted in Manila days | [ADR-010](docs/decisions.md#adr-010-sales-reports-from-the-order-history-in-the-shops-time-zone) |
| Heavy product traffic | HybridCache (memory + Redis) with tag invalidation | [ADR-005](docs/decisions.md#adr-005-hybridcache-memory--redis-for-product-reads) |

## Features

- Customer sign-up and sign-in with hashed passwords and JWT access tokens; the first admin is seeded from configuration; per-IP rate limit on `/api/auth/*`, which also works behind a trusted reverse proxy without letting clients fake their address; the same error for an unknown email and a wrong password
- Product catalog: create, update, deactivate; search by name or SKU, category filter, sorting, paging; prices in PHP with at most two decimals; unique SKUs
- **Atomic stock adjustments**: 20 simultaneous deliveries all count (a read-then-write version lost 16 of them in a test)
- **Product cache**: memory + Redis via HybridCache. Repeat reads skip MySQL, 50 simultaneous misses cause one query, a second API instance reads from Redis, and every admin change clears the cache. All of this is shown by tests
- **Cart and checkout**: checkout reserves stock for every line in one transaction, saves the prices paid, and empties the cart. If any line is short, nothing is reserved and the response lists the short SKUs
- **No overselling**: 10 buyers racing for 3 items get exactly 3 orders. A read-check-write version sold all 10 in the same test. Lines are locked in product-id order; processing them in random order produced MySQL deadlocks in the test
- **Idempotent checkout**: a retried request with the same `Idempotency-Key` gets the original response back (`Idempotent-Replayed: true`) and never a second order, even with 10 copies sent at once
- **Payments without a paid provider**: `POST /api/orders/{id}/payment` gets a checkout URL from FakePay, a simulator in this repository with a small hosted payment page. Repeating the call returns the same payment
- **Signed webhooks, applied at most once**: HMAC-SHA256 with a 5-minute timestamp window, checked in constant time. Each event id is recorded in the same transaction as the order change, so a webhook delivered twice is applied once. FakePay retries failed deliveries, and can be set to send every webhook twice
- **Expiry and late payments**: a background worker expires unpaid orders after 15 minutes and returns their stock. A payment that arrives after that is refunded automatically. When webhooks and the expiry run race for the same orders, every order ends either paid or expired-and-refunded and the stock adds up; with the order's concurrency token removed, the test fails
- **Cancellation**: a customer can cancel an unpaid order; the stock goes back exactly once, even with 10 simultaneous cancels, and every status change is recorded with who made it
- **Fulfilment**: an admin ships a paid order with a carrier and tracking number (the customer sees both), then marks it delivered. An admin can also refund a paid order that hasn't shipped: the payment is refunded at FakePay and the stock goes back. If FakePay is down, the refund answers `503` and nothing changes
- **Concurrent changes to one order**: 8 admins refunding the same order at once produce one refund and return the stock once; when "ship" and "refund" race, exactly one wins and the payment and stock match the winner. Writing these tests exposed MySQL deadlocks that returned `500` to the losing requests; locking the order row first fixed them ([ADR-009](docs/decisions.md#adr-009-lock-the-order-row-before-changing-its-status))
- **Sales reports for admins**: summary with the previous period, sales by day, top products, orders by status and low stock, for any range of Manila calendar days. A sale counts on the day it was paid and a refund on the day it was refunded, so past days never change. Each report is one SQL query; tests check the figures by hand, including orders a minute either side of Manila midnight. These reports feed the [OrderFlow Insights](https://github.com/eksllbrs-xx/orderflow-insights) dashboard
- **Demo data**: a command-line tool fills a local database with 120 days of generated orders through the domain model, and refuses to touch anything but a local database

More: [requirements](docs/requirements.md) · [architecture, ERD and payment flow](docs/architecture.md) · [design decisions](docs/decisions.md)

## Tech stack

| Layer | Technology |
|---|---|
| API | ASP.NET Core 10 minimal APIs, OpenAPI, Scalar docs UI |
| Data | EF Core 10, MySQL 8.4 (`MySql.EntityFrameworkCore`) |
| Cache | HybridCache with Redis |
| Payments | FakePay, an ASP.NET Core gateway simulator (this repo) |
| Logging & errors | Serilog, RFC 9457 ProblemDetails |
| Testing | xUnit v3, WebApplicationFactory, Testcontainers (real MySQL and Redis) |
| DevOps | Docker, Docker Compose, GitHub Actions |

Everything is free and open source.

## Project structure

```
src/
  OrderFlow.Domain/            # business rules: order state machine, stock, money
  OrderFlow.Api/               # the shop API
  OrderFlow.FakePay/           # payment gateway simulator
tools/
  OrderFlow.DemoData/          # generates demo data for a local database
tests/
  OrderFlow.UnitTests/         # fast domain tests
  OrderFlow.IntegrationTests/  # API + FakePay in-process against real MySQL and Redis
docs/                          # requirements, architecture, decision records
```

## API

| Method | Path | Access | Description |
|---|---|---|---|
| POST | `/api/auth/register` | public | Create a customer account → `201` / `409` email taken / `400` validation |
| POST | `/api/auth/login` | public | Email + password → access token |
| GET | `/api/auth/me` | signed in | The current user |
| GET | `/api/products?search&category&sort&page&pageSize` | public | Active products (cached); `sort` = `Name`, `PriceAsc`, `PriceDesc`, `Newest`; admins can add `includeInactive=true` |
| GET | `/api/products/{id}` | public | One product (cached) |
| POST · PUT | `/api/products` · `/api/products/{id}` | admin | Create (`409` on duplicate SKU) / update or deactivate |
| POST | `/api/products/{id}/stock-adjustments` | admin | Add or remove stock (`409` if it would go below zero) |
| GET | `/api/cart` | customer | Cart lines with current prices, an `available` flag per line, subtotal |
| PUT · DELETE | `/api/cart/items/{productId}` | customer | Set a line's quantity (1–99) / remove it; `DELETE /api/cart` empties the cart |
| POST | `/api/checkout` | customer | Place an order from the cart. Needs an `Idempotency-Key` header → `201` / `409` with `unavailableSkus` / `422` key reused for a different request |
| GET | `/api/orders?status&page&pageSize` | signed in | Customers see their own orders, admins see all |
| GET | `/api/orders/{id}` · `/api/orders/{id}/history` | signed in | One order / its status changes with who made them (`404` for other customers' orders) |
| POST | `/api/orders/{id}/cancel` | signed in | Cancel an unpaid order and return its stock |
| POST | `/api/orders/{id}/payment` | customer | Start paying: returns FakePay's `checkoutUrl` (same session if called again) / `409` if not awaiting payment / `503` if the gateway is down |
| POST | `/api/orders/{id}/ship` | admin | Body `{ "carrier", "trackingNumber" }`. `Paid` → `Shipped` |
| POST | `/api/orders/{id}/deliver` | admin | `Shipped` → `Delivered` |
| POST | `/api/orders/{id}/refund` | admin | `Paid` → `Refunded`: refunds the payment at FakePay and returns the stock / `503` if the gateway is down (nothing changes) |
| POST | `/api/payments/webhook` | FakePay | Payment results. Needs a valid `FakePay-Signature` header, otherwise `401` |
| GET | `/api/admin/reports/summary?from&to` | admin | Gross sales, refunds, net sales, paid and refunded orders, average order value; the same for the previous period of equal length |
| GET | `/api/admin/reports/sales-by-day?from&to` | admin | One row per day, days without sales included |
| GET | `/api/admin/reports/top-products?from&to&by&limit` | admin | Best sellers by `NetSales` (default) or `Units`, with each one's share of net sales; `limit` 1–50 (10) |
| GET | `/api/admin/reports/orders-by-status?from&to` | admin | Orders created in the range, by current status |
| GET | `/api/admin/reports/low-stock?threshold` | admin | Active products with stock ≤ `threshold` (5), with units sold in the last 30 days |
| GET | `/health` · `/health/ready` | public | Liveness / readiness (MySQL + Redis, and MySQL knows the shop's time zone) |

Report ranges are calendar days in the shop's time zone, both inclusive (`from=2026-12-01&to=2026-12-07`); without them a report covers the last 30 days. A range longer than 366 days, or with `from` after `to`, is a `400`.

A status change the order's state machine doesn't allow (for example, refunding a shipped order) is a `400`. If two requests change the same order at once, the second sees the result of the first.

All errors use [RFC 9457 ProblemDetails](https://www.rfc-editor.org/rfc/rfc9457). Interactive docs are at `/scalar` in Development: sign in, then use **Authorize** with the `accessToken`.

## Getting started

### Option A — Docker Compose

Requires Docker.

```bash
git clone https://github.com/eksllbrs-xx/orderflow-ecommerce-api.git
cd orderflow-ecommerce-api
cp .env.example .env        # then change the passwords and the JWT signing key in .env
docker compose up --build
```

- API: http://localhost:8080 · interactive docs: http://localhost:8080/scalar
- Readiness (checks MySQL, its time-zone tables, and Redis): http://localhost:8080/health/ready
- FakePay: http://localhost:8090/health

To try a payment: sign up and sign in through `/scalar`, add a product to the cart (create one as the seeded admin first), `POST /api/checkout` with an `Idempotency-Key`, then `POST /api/orders/{id}/payment` and open the returned `checkoutUrl`. Clicking **Pay** on FakePay's page marks the order `Paid` within a moment. Then, as the admin, `POST /api/orders/{id}/ship` with a carrier and tracking number, and `POST /api/orders/{id}/deliver`, or `POST /api/orders/{id}/refund` instead of shipping. Set `FAKEPAY_DUPLICATE_DELIVERIES=true` in `.env` to see the API log every second delivery as a repeat.

### Demo data for the reports

To see the reports with some history, fill the **local** database with generated demo data once the API has started (it applies the migrations):

```bash
export ConnectionStrings__OrderFlowDb="Server=127.0.0.1;Port=3306;Database=orderflow;User=orderflow;Password=<MYSQL_PASSWORD from .env>"
dotnet run --project tools/OrderFlow.DemoData -- --yes-write-demo-data
```

It writes 12 products (SKUs `DEMO-…`), 60 customers (`…@demo.invalid`, who can't sign in) and about 1,400 orders over 120 days, always the same for the same `--seed`. It refuses to run without the flag, against a host other than localhost (unless named with `--allow-host`), or a second time on the same database.

### Option B — run with the .NET SDK

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download), plus MySQL 8 and Redis (for example `docker compose up mysql redis`). Run FakePay and the API in two terminals, with the same API key and webhook secret in both:

```bash
cd src/OrderFlow.FakePay
dotnet user-secrets init
dotnet user-secrets set "FakePay:ApiKey" "<random value, e.g. openssl rand -hex 32>"
dotnet user-secrets set "FakePay:WebhookSecret" "<another random value>"
dotnet user-secrets set "FakePay:WebhookUrl" "http://localhost:5135/api/payments/webhook"
dotnet user-secrets set "FakePay:PublicBaseUrl" "http://localhost:5261"
dotnet run --launch-profile http    # http://localhost:5261
```

```bash
cd src/OrderFlow.Api
dotnet user-secrets init
dotnet user-secrets set "ConnectionStrings:OrderFlowDb" "Server=localhost;Port=3306;Database=orderflow;User=orderflow;Password=<your password>"
dotnet user-secrets set "ConnectionStrings:Redis" "localhost:6379"
dotnet user-secrets set "Jwt:SigningKey" "$(openssl rand -base64 48)"
dotnet user-secrets set "SeedAdmin:Email" "admin@orderflow.local"
dotnet user-secrets set "SeedAdmin:Password" "<a long admin password>"
dotnet user-secrets set "Payments:BaseUrl" "http://localhost:5261"
dotnet user-secrets set "Payments:ApiKey" "<the FakePay API key>"
dotnet user-secrets set "Payments:WebhookSecret" "<the FakePay webhook secret>"
dotnet run --launch-profile http    # http://localhost:5135
```

### Configuration

| Setting | Environment variable | Description |
|---|---|---|
| `ConnectionStrings:OrderFlowDb` | `ConnectionStrings__OrderFlowDb` | MySQL connection string (required) |
| `ConnectionStrings:Redis` | `ConnectionStrings__Redis` | Redis connection string (required) |
| `Jwt:SigningKey` | `Jwt__SigningKey` | HMAC key, ≥ 32 bytes (required) |
| `Jwt:AccessTokenMinutes` | `Jwt__AccessTokenMinutes` | Access-token lifetime (60) |
| `SeedAdmin:Email` / `SeedAdmin:Password` | `SeedAdmin__…` | First admin account, created if missing |
| `Auth:RateLimitPermitLimit` / `Auth:RateLimitWindowSeconds` | `Auth__…` | Auth rate limit per IP (10 per 60 s) |
| `ForwardedHeaders:TrustedProxies` | `ForwardedHeaders__TrustedProxies__0`, `__1`, … | IP addresses of reverse proxies whose `X-Forwarded-For` is believed, so the rate limit sees each client's real address (none: the header is ignored). [ADR-011](docs/decisions.md#adr-011-trust-x-forwarded-for-only-from-configured-proxies) |
| `Cache:ProductSeconds` / `Cache:LocalSeconds` | `Cache__…` | How long product reads stay in Redis / in memory (60 s / 10 s) |
| `Cache:InstanceName` | `Cache__InstanceName` | Redis key prefix (`orderflow:`) |
| `Checkout:PaymentWindowMinutes` | `Checkout__PaymentWindowMinutes` | How long an unpaid order holds its stock (15) |
| `Checkout:IdempotencyKeyHours` / `Checkout:AbandonedKeyMinutes` | `Checkout__…` | Idempotency key lifetime (24 h) / when an unfinished key can be reclaimed (5 min) |
| `Checkout:ExpiryScanSeconds` / `Checkout:ExpiryWorkerEnabled` | `Checkout__…` | How often the worker looks for expired orders (30 s) / turn it off |
| `Payments:BaseUrl` / `Payments:ApiKey` / `Payments:WebhookSecret` | `Payments__…` | Where FakePay is, its API key, and the shared webhook secret (all required) |
| `Payments:WebhookToleranceSeconds` | `Payments__WebhookToleranceSeconds` | Reject webhooks signed longer ago than this (300) |
| `FakePay:ApiKey` / `FakePay:WebhookSecret` | `FakePay__…` | FakePay's side of the same two secrets (required) |
| `FakePay:WebhookUrl` / `FakePay:PublicBaseUrl` | `FakePay__…` | Where FakePay sends webhooks / its address in checkout URLs (required) |
| `FakePay:DuplicateDeliveries` / `FakePay:RetryDelaysSeconds` | `FakePay__…` | Send every webhook twice (off) / retry schedule (`1,5,30,120,600`) |
| `Reports:TimeZone` | `Reports__TimeZone` | IANA time zone whose calendar days the reports use (`Asia/Manila`) |
| `Database:MigrateOnStartup` | `Database__MigrateOnStartup` | Apply EF migrations at startup (on in Development) |
| `Serilog:MinimumLevel:Default` | `Serilog__MinimumLevel__Default` | Log level (default `Information`) |

Secrets are never committed. Use `.env` (git-ignored) for Docker, and user-secrets or environment variables otherwise.

## Running the tests

```bash
dotnet test
```

The integration tests start disposable MySQL and Redis containers through Testcontainers, so **Docker must be running**. FakePay runs in memory next to the API in each test, wired so that its webhooks reach the API, and both share a fake clock that tests move forward to trigger expiry. Current suite: **192 tests** (84 unit + 108 integration). They cover the order state machine and order rules, product and cart rules, sign-up and sign-in, roles, rate limiting (also behind a trusted proxy), catalog search and paging, concurrent stock adjustments, the cart, checkout races and lock ordering, the sales reports (figures checked by hand, time-zone edges, validation, access) and demo data, idempotency keys, cancellation, shipping, delivery and refunds (including a failing gateway and concurrent admins), order visibility, payment sessions, webhook signatures, duplicate and retried deliveries, expiry (including the worker's own timer), late-payment refunds, the expiry-versus-payment race, the FakePay simulator itself, the cache (hits, stampede, invalidation, a second instance reading from Redis) and health checks. A SQL-counting interceptor in the tests shows exactly when MySQL is queried.

## Roadmap

- [x] Requirements, architecture and decision records
- [x] Skeleton: API + FakePay, health checks, Docker Compose, CI
- [x] Accounts and product catalog with caching
- [x] Cart, stock reservation and idempotent checkout
- [x] Payments: FakePay sessions, signed webhooks, order expiry
- [x] Fulfilment, refunds and order history
- [x] Sales reports for the OrderFlow Insights dashboard, with demo data

### Possible next steps

Not built, on purpose, to keep the scope to one project's worth of work:

- Refresh tokens ([ADR-006](docs/decisions.md#adr-006-simple-jwt-auth))
- Partial refunds and refunds after delivery (returns)
- Customer emails, for example a shipping notice with the tracking number
- Act on FakePay's `payment.refunded` webhook, so an order is corrected if the database fails right after a refund ([ADR-009](docs/decisions.md#adr-009-lock-the-order-row-before-changing-its-status))

## License

[MIT](LICENSE) © 2026 Erika Llabres
