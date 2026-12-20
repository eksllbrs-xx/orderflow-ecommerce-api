# OrderFlow — Architecture

## 1. System overview

```mermaid
flowchart LR
    Client[API client] -->|HTTPS + JWT| Api
    subgraph Api[OrderFlow.Api · ASP.NET Core 10]
        EP[Endpoints<br/>auth · products · cart · checkout · orders · webhooks]
        BG[Background worker<br/>expire unpaid orders]
        CACHE[HybridCache]
        DATA[EF Core DbContext]
    end
    EP --> DOM[OrderFlow.Domain<br/>order state machine · money · stock rules]
    EP --> CACHE --> REDIS[(Redis 7)]
    EP --> DATA --> DB[(MySQL 8.4)]
    BG --> DATA
    EP -->|create payment / refund| PAY[OrderFlow.FakePay<br/>payment gateway simulator]
    PAY -->|signed webhooks, retried| EP
```

Three deployable parts, all in Docker Compose: the **API**, **FakePay** and the databases (**MySQL**, **Redis**).

## 2. Project structure

```
OrderFlow.slnx
src/
  OrderFlow.Domain/          # pure C#: Product, Cart, Order (state machine), Money
  OrderFlow.Api/
    Features/                # vertical slices: Auth, Products, Cart, Checkout, Orders, Payments
    Data/                    # DbContext, EF configurations, migrations, seeding
    Infrastructure/          # JWT, caching, idempotency, webhook signatures, health checks
  OrderFlow.FakePay/         # stand-alone payment gateway simulator (its own small API)
tests/
  OrderFlow.UnitTests/         # domain rules, signature verification
  OrderFlow.IntegrationTests/  # API + FakePay in-process, real MySQL and Redis via Testcontainers
docs/
```

## 3. Database design (MySQL)

```mermaid
erDiagram
    USERS ||--o{ CART_ITEMS : has
    PRODUCTS ||--o{ CART_ITEMS : "in"
    USERS ||--o{ ORDERS : places
    ORDERS ||--|{ ORDER_LINES : contains
    ORDERS ||--o{ ORDER_HISTORY : "changes recorded"
    USERS ||--o{ IDEMPOTENCY_KEYS : sends

    USERS { guid Id PK; string Email UK; string PasswordHash; string FullName; string Role }
    PRODUCTS { guid Id PK; string Sku UK; string Name; string Category; decimal Price; int StockOnHand; bool IsActive; datetime UpdatedUtc }
    CART_ITEMS { guid UserId PK,FK; guid ProductId PK,FK; int Quantity }
    ORDERS { guid Id PK; guid CustomerId FK; string Status; decimal Total; string PaymentId UK; string CheckoutUrl; datetime LatePaymentRefundedUtc; string Carrier; string TrackingNumber; datetime CreatedUtc; datetime ExpiresUtc; int Version }
    ORDER_LINES { guid OrderId PK,FK; guid ProductId PK; string Sku; string Name; decimal UnitPrice; int Quantity }
    ORDER_HISTORY { long Id PK; guid OrderId FK; string From; string To; string Actor; datetime AtUtc }
    IDEMPOTENCY_KEYS { guid UserId PK; string Key PK; string RequestHash; int StatusCode; longtext ResponseBody; string Location; datetime CreatedUtc }
    PROCESSED_WEBHOOKS { string EventId PK; string Type; string Outcome; datetime ReceivedUtc }
```

`products.StockOnHand` also has a `CHECK (StockOnHand >= 0)` constraint as a last line of defence.

## 4. The four hard problems

| Problem | Mechanism | Where it is proven |
|---|---|---|
| Overselling | `UPDATE products SET StockOnHand = StockOnHand - @q WHERE Id = @id AND StockOnHand >= @q` for every line, in one transaction. Zero rows updated means "insufficient stock" and everything rolls back (ADR-002). | Race test: 10 buyers, 3 items |
| Retried checkout | `Idempotency-Key` header. The key row is inserted **first**, so its primary key decides which concurrent request does the work. The finished response is stored and replayed (ADR-003). | Duplicate and concurrent-same-key tests |
| Duplicate or late webhooks | HMAC signature with timestamp; event id stored in `processed_webhooks` in the same transaction as the order change; order `Version` concurrency token (ADR-004). | Duplicate-delivery, bad-signature, paid-after-expiry tests |
| Two changes to one order at once | Each status change starts with `SELECT … FOR UPDATE` on the order row, so concurrent changes queue instead of deadlocking (ADR-009). | Simultaneous cancels and refunds, ship-versus-refund race |
| Abandoned checkouts | Background worker expires `PendingPayment` orders after 15 minutes and returns their stock. | Fake-clock tests, including the worker's own timer |

## 5. Payment flow

```mermaid
sequenceDiagram
    participant C as Customer
    participant A as OrderFlow.Api
    participant P as FakePay
    C->>A: POST /api/checkout (Idempotency-Key)
    A->>A: reserve stock + create order (PendingPayment), one transaction
    A-->>C: 201 {order}
    C->>A: POST /api/orders/{id}/payment
    A->>P: POST /v1/payments {reference = orderId, amount, expiresAt}
    P-->>A: {paymentId, checkoutUrl} (same payment if the reference is known)
    A-->>C: 200 {paymentId, checkoutUrl}
    C->>P: pay on the hosted page /pay/{id} (or POST /v1/payments/{id}/simulate)
    P->>A: POST /api/payments/webhook (signed, retried until 2xx)
    A->>A: verify signature, record event id, order → Paid (or PaymentFailed + stock back)
    Note over A,P: If the order expired first, the shop calls POST /v1/payments/{id}/refund instead (FR-12)
```

The payment session is a separate call from checkout (ADR-008), so checkout never waits on the gateway while holding locks.

## 6. API sketch

| Method | Path | Role | Purpose |
|---|---|---|---|
| POST | `/api/auth/register` · `/login` | public | Customer sign-up, sign in |
| GET | `/api/products?search&category&sort&page` · `/api/products/{id}` | public | Catalog (cached) |
| POST · PUT | `/api/products` · `/api/products/{id}` | admin | Manage products |
| POST | `/api/products/{id}/stock` | admin | Adjust stock (+/−) |
| GET · PUT · DELETE | `/api/cart` · `/api/cart/items/{productId}` | customer | Cart |
| POST | `/api/checkout` | customer | Cart → order (Idempotency-Key required) |
| POST | `/api/orders/{id}/payment` | customer (own, unpaid) | Start paying: gateway checkout URL (safe to repeat) |
| GET | `/api/orders` · `/api/orders/{id}` · `/api/orders/{id}/history` | customer (own) / admin | Orders |
| POST | `/api/orders/{id}/cancel` | customer (own, unpaid) / admin | Cancel |
| POST | `/api/orders/{id}/ship` · `/deliver` · `/refund` | admin | Ship (carrier + tracking number), deliver, or refund a paid, unshipped order |
| POST | `/api/payments/webhook` | FakePay (signature) | Payment results |
| GET | `/api/admin/reports/summary` · `/sales-by-day` · `/top-products` · `/orders-by-status` · `/low-stock` | admin | Sales reports for a date range (ADR-010) |
| GET | `/health` · `/health/ready` | public | Liveness / readiness |

## 7. Development plan

| Step | Milestone | Done when |
|---|---|---|
| 1 | **Skeleton** | Solution builds; API and FakePay run in Compose with MySQL and Redis; health checks; CI green |
| 2 | **Auth & catalog** | Register / login, admin seeding, product CRUD, search and paging, HybridCache with invalidation |
| 3 | **Cart & checkout** | Cart, atomic stock reservation, idempotent checkout, race tests |
| 4 | **Payments** | FakePay sessions, signed webhooks with retries, dedupe, order state machine, expiry worker |
| 5 | **Fulfilment & docs** | Ship / deliver / refund, order history, README, review (done) |
