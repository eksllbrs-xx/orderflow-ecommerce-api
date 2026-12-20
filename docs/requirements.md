# OrderFlow — Requirements

## 1. Problem

A small online shop needs a backend that takes orders and payments **without ever overselling stock or charging a customer twice**. The hard parts of e-commerce aren't the product pages. They're the failure cases:

- Two customers buy the last item at the same moment
- A customer's connection drops after "Pay" and the app retries the request
- The payment provider sends the same webhook twice, or late, or the order expired in the meantime
- A customer reserves stock and never pays

OrderFlow handles each of these explicitly, and every case is covered by an automated test.

**No paid services are needed.** Payments go through **FakePay**, a small payment-gateway simulator in this repository. It behaves like a real provider: payment sessions, signed webhooks, retries, duplicate deliveries and refunds. Everything runs locally with Docker.

## 2. Users and roles

| Role | Who | Can |
|---|---|---|
| **Customer** | Shopper | Register, browse products, manage a cart, check out, pay, see own orders, cancel an unpaid order |
| **Admin** | Shop staff | Manage products and stock, see all orders, ship / deliver, refund |
| **Payment gateway** | FakePay (system) | Notify the shop about payment results through signed webhooks |

## 3. Functional requirements

### Accounts
- FR-1 Customers register and sign in with email + password and receive a JWT access token. The first admin is seeded from configuration.

### Catalog
- FR-2 Admins create, update and deactivate products: SKU (unique), name, description, category, price (PHP, 2 decimals), stock on hand.
- FR-3 Anyone can list active products with search (name/SKU), category filter, sorting and paging, and view one product.
- FR-4 Product reads are cached (Redis + in-memory) and invalidated when a product changes. The stock shown on product pages may be a few seconds old; checkout always uses the database.

### Cart
- FR-5 Customers add, change and remove cart items. Quantities must be 1–99, and only active products can be added.

### Checkout and stock
- FR-6 Checkout turns the cart into an order with **price snapshots**. Later price changes don't affect existing orders.
- FR-7 Checkout **reserves stock atomically**. If any line has insufficient stock, nothing is reserved and the response is `409` naming the SKUs.
- FR-8 Checkout requires an **`Idempotency-Key`** header:
  - Repeating the same request with the same key returns the original response and creates nothing new.
  - Reusing a key with a different request body returns `422`.
  - Two simultaneous requests with the same key create exactly one order.
- FR-9 An unpaid order **expires after 15 minutes** (configurable). A background worker releases its stock.

### Payments
- FR-10 For an unpaid order, the customer starts a payment session at FakePay and gets its checkout URL. Asking again returns the same session. (Originally part of checkout itself; moved to its own call, see ADR-008.)
- FR-11 FakePay reports results by webhook. The shop:
  - accepts a webhook only with a valid HMAC-SHA256 signature and a timestamp no more than 5 minutes old
  - processes each webhook event **at most once**, even if it is delivered twice
  - marks the order **Paid** on success, or **PaymentFailed** on failure, which releases the stock
- FR-12 If a payment succeeds after its order has already expired, the shop refunds it automatically.

### Orders
- FR-13 Order states: `PendingPayment → Paid → Shipped → Delivered`. `PendingPayment` can also become `Cancelled` (by the customer), `Expired` or `PaymentFailed`. `Paid` can become `Refunded` (by an admin). Any other transition is rejected with `400`.
  - **Ship** (admin): a `Paid` order is handed to a carrier; the carrier name and tracking number are required and shown to the customer.
  - **Deliver** (admin): a `Shipped` order becomes `Delivered`.
  - **Refund** (admin): a `Paid` order that has not shipped is refunded at the gateway, and its stock is returned. If the gateway fails, nothing changes.
- FR-14 Customers see only their own orders, and admins see all, with status filter and paging.
- FR-15 Every order status change is recorded with time and actor (order history).

### Reports (added for the OrderFlow Insights dashboard)
- FR-16 Admins can read sales reports for a range of calendar days in the shop's time zone (`Asia/Manila` by default): a summary with the previous period for comparison, sales by day (days without sales included), top products by net sales or units, orders by status, and low-stock products with their last 30 days of sales. A sale counts on the day the order became `Paid`, a refund on the day it became `Refunded`. Ranges are at most 366 days.
- FR-17 A command-line tool fills a **local** database with generated demo data (products, customers and 120 days of orders) so the reports have something to show. It refuses to run without an explicit flag, against a non-local host, or twice on the same database.

## 4. Non-functional requirements

| ID | Area | Requirement |
|---|---|---|
| NFR-1 | Correctness | Stock never goes below zero, proven by a test that races more buyers than there are items |
| NFR-2 | Reliability | Idempotent checkout and webhook handling, proven by duplicate and concurrent request tests |
| NFR-3 | Security | Hashed passwords, JWT with role policies, signed webhooks with constant-time comparison, no secrets in the repo |
| NFR-4 | Performance | Product reads served from cache; cache hit/miss behaviour covered by tests |
| NFR-5 | API quality | RFC 9457 ProblemDetails for every error, OpenAPI document and interactive docs |
| NFR-6 | Testing | Unit tests for domain rules; integration tests against real MySQL and Redis (Testcontainers), with FakePay running in-process |
| NFR-7 | Operability | Structured logging, `/health` and `/health/ready` (MySQL + Redis), configuration through environment variables |
| NFR-8 | Cost | Runs entirely on free, open-source software. No accounts or paid services needed to build, test or run it |

## 5. Out of scope (v1)

A real payment provider, shipping-rate calculation, taxes and discounts, product images and file upload, multiple currencies, a frontend, emails.
