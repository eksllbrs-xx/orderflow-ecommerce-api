# OrderFlow — E-Commerce Orders & Payments API

![CI](https://github.com/eksllbrs-xx/orderflow-ecommerce-api/actions/workflows/ci.yml/badge.svg)
![.NET](https://img.shields.io/badge/.NET-10%20LTS-512BD4?logo=dotnet&logoColor=white)
![MySQL](https://img.shields.io/badge/MySQL-8.4-4479A1?logo=mysql&logoColor=white)
![Redis](https://img.shields.io/badge/Redis-8-DC382D?logo=redis&logoColor=white)
![License](https://img.shields.io/badge/license-MIT-green)

A REST API for an online shop, built with **ASP.NET Core 10**, **MySQL** and **Redis**. It focuses on the parts of e-commerce that go wrong in production: **overselling stock, double-charging on retries, and duplicate or late payment webhooks.**

Payments go through **FakePay**, a payment-gateway simulator included in this repository. It has signed webhooks, retries, duplicate deliveries and refunds, so the whole system runs locally **with no third-party account or subscription**.

> **Project status: 🚧 in development (step 3 of 5).** Done: accounts, the product catalog and its cache, the cart, stock reservation and idempotent checkout, order cancellation, health checks, Docker Compose and CI. Next: payments through FakePay with signed webhooks, and order expiry. See the [roadmap](#roadmap).

## What it will demonstrate

| Problem | Approach | Design note |
|---|---|---|
| Two buyers, one item left | Atomic conditional `UPDATE` reserves stock; zero rows updated → `409` | [ADR-002](docs/decisions.md#adr-002-reserve-stock-with-conditional-updates) |
| Client retries a checkout | `Idempotency-Key` header; the original response is replayed | [ADR-003](docs/decisions.md#adr-003-idempotency-keys-for-checkout) |
| Webhook delivered twice, forged, or late | HMAC signature + timestamp, event dedupe in the same transaction, refund if paid after expiry | [ADR-004](docs/decisions.md#adr-004-webhook-security-and-exactly-once-effects) |
| Customer never pays | Background worker expires the order and returns the stock | [requirements](docs/requirements.md) |
| Heavy product traffic | HybridCache (memory + Redis) with tag invalidation | [ADR-005](docs/decisions.md#adr-005-hybridcache-memory--redis-for-product-reads) |

## Done so far

- Customer sign-up and sign-in with hashed passwords and JWT access tokens; the first admin is seeded from configuration; per-IP rate limit on `/api/auth/*`; the same error for an unknown email and a wrong password
- Product catalog: create, update, deactivate; search by name or SKU, category filter, sorting, paging; prices in PHP with at most two decimals; unique SKUs
- **Atomic stock adjustments**: 20 simultaneous deliveries all count (a read-then-write version lost 16 of them in a test)
- **Product cache**: memory + Redis via HybridCache. Repeat reads skip MySQL, 50 simultaneous misses cause one query, a second API instance reads from Redis, and every admin change clears the cache. All of this is shown by tests
- **Cart and checkout**: checkout reserves stock for every line in one transaction, saves the prices paid, and empties the cart. If any line is short, nothing is reserved and the response lists the short SKUs
- **No overselling**: 10 buyers racing for 3 items get exactly 3 orders. A read-check-write version sold all 10 in the same test. Lines are locked in product-id order; processing them in random order produced MySQL deadlocks in the test
- **Idempotent checkout**: a retried request with the same `Idempotency-Key` gets the original response back (`Idempotent-Replayed: true`) and never a second order, even with 10 copies sent at once
- **Cancellation**: a customer can cancel an unpaid order; the stock goes back exactly once, even with 10 simultaneous cancels, and every status change is recorded with who made it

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
tests/
  OrderFlow.UnitTests/         # fast domain tests
  OrderFlow.IntegrationTests/  # API + FakePay in-process against real MySQL and Redis
docs/                          # requirements, architecture, decision records
```

## API (so far)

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
| GET | `/health` · `/health/ready` | public | Liveness / readiness (MySQL + Redis) |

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
- Readiness (checks MySQL and Redis): http://localhost:8080/health/ready
- FakePay: http://localhost:8090/health

### Option B — run with the .NET SDK

Requires the [.NET 10 SDK](https://dotnet.microsoft.com/download), plus MySQL 8 and Redis (for example `docker compose up mysql redis`).

```bash
cd src/OrderFlow.Api
dotnet user-secrets init
dotnet user-secrets set "ConnectionStrings:OrderFlowDb" "Server=localhost;Port=3306;Database=orderflow;User=orderflow;Password=<your password>"
dotnet user-secrets set "ConnectionStrings:Redis" "localhost:6379"
dotnet user-secrets set "Jwt:SigningKey" "$(openssl rand -base64 48)"
dotnet user-secrets set "SeedAdmin:Email" "admin@orderflow.local"
dotnet user-secrets set "SeedAdmin:Password" "<a long admin password>"
dotnet run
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
| `Cache:ProductSeconds` / `Cache:LocalSeconds` | `Cache__…` | How long product reads stay in Redis / in memory (60 s / 10 s) |
| `Cache:InstanceName` | `Cache__InstanceName` | Redis key prefix (`orderflow:`) |
| `Checkout:PaymentWindowMinutes` | `Checkout__PaymentWindowMinutes` | How long an unpaid order holds its stock (15) |
| `Checkout:IdempotencyKeyHours` / `Checkout:AbandonedKeyMinutes` | `Checkout__…` | Idempotency key lifetime (24 h) / when an unfinished key can be reclaimed (5 min) |
| `Database:MigrateOnStartup` | `Database__MigrateOnStartup` | Apply EF migrations at startup (on in Development) |
| `Serilog:MinimumLevel:Default` | `Serilog__MinimumLevel__Default` | Log level (default `Information`) |

Secrets are never committed. Use `.env` (git-ignored) for Docker, and user-secrets or environment variables otherwise.

## Running the tests

```bash
dotnet test
```

The integration tests start disposable MySQL and Redis containers through Testcontainers, so **Docker must be running**. Current suite: **90 tests** (45 unit + 45 integration). They cover the order state machine and order rules, product and cart rules, sign-up and sign-in, roles, rate limiting, catalog search and paging, concurrent stock adjustments, the cart, checkout races and lock ordering, idempotency keys, cancellation, order visibility, the cache (hits, stampede, invalidation, a second instance reading from Redis) and health checks. A SQL-counting interceptor in the tests shows exactly when MySQL is queried.

## Roadmap

- [x] Requirements, architecture and decision records
- [x] Skeleton: API + FakePay, health checks, Docker Compose, CI
- [x] Accounts and product catalog with caching
- [x] Cart, stock reservation and idempotent checkout
- [ ] Payments: FakePay sessions, signed webhooks, order expiry
- [ ] Fulfilment, refunds and order history

## License

[MIT](LICENSE) © 2026 Erika Llabres
