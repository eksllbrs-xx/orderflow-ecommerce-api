# Architecture Decision Records

## ADR-001: A payment-gateway simulator instead of a real provider

**Context.** Real payment providers need an account, and some need a business registration or charge fees. The project must be free to build and run for anyone who clones it. The engineering that matters is the same with any provider: create a payment session, receive signed and possibly duplicated webhooks, handle refunds.

**Decision.** `OrderFlow.FakePay` is a small ASP.NET Core service in this repository that behaves like a hosted-checkout provider:
- `POST /v1/payments` creates a payment and returns a checkout URL. There is one payment per merchant reference (the order id), so the shop can safely retry this call
- `GET /pay/{id}` is a minimal hosted payment page with Pay and Decline buttons, and `POST /v1/payments/{id}/simulate` does the same without a browser. A payment can't be completed after its `expiresAt`
- it sends webhooks signed with HMAC-SHA256 (`t=<unix time>,v1=<hex signature>` over `"<t>.<body>"`), the same scheme Stripe uses, and retries them until it gets a 2xx
- it can be configured to deliver every webhook twice, to prove that the shop handles duplicates
- `POST /v1/payments/{id}/refund` refunds a payment

The merchant endpoints need the API key (`Authorization: Bearer …`). The API talks to FakePay through an `IPaymentGateway` interface, so a real provider would be one new class.

**Consequences.** No money moves and no third-party account is needed. FakePay keeps payments in memory, so they are lost when it restarts; that is acceptable for a simulator. It does not reproduce provider-specific details such as 3-D Secure or disputes.

## ADR-002: Reserve stock with conditional UPDATEs

**Context.** "Read stock, check it, write stock − n" is a race condition: two buyers can both read 1 and both buy.

**Options.** (1) Optimistic concurrency on the product row with retries. (2) `SELECT … FOR UPDATE` then update. (3) A single conditional `UPDATE … SET StockOnHand = StockOnHand - @q WHERE Id = @id AND StockOnHand >= @q`.

**Decision.** Option 3, one statement per order line inside one transaction, lines processed in a fixed order (by product id) so two orders can't deadlock by locking the same rows in opposite order. If any statement updates zero rows, the transaction rolls back and the API returns `409` with the SKUs that are short.

**Consequences.** The database does the check and the write as one atomic step: no retries, no long-held locks. Stock is reserved at checkout, not at "add to cart". An unpaid order holds its stock until it is paid, cancelled or expires.

Admin stock adjustments (deliveries, write-offs) use the same kind of statement: `SET StockOnHand = StockOnHand + @delta WHERE … AND StockOnHand + @delta >= 0`. Editing a product's name or price saves only the changed columns, so it never overwrites stock either. A `CHECK (StockOnHand >= 0)` constraint backs this up in the database.

**Verified.** Each check was broken on purpose to confirm the test notices:
- Stock adjustments: a test sends 20 simultaneous "+5" adjustments and expects exactly 100. With the atomic statement replaced by read-then-write, it ended at **20**: 16 of the 20 deliveries were lost.
- Checkout: 10 customers race for 3 items and the test expects exactly 3 orders and stock 0. With the reservation replaced by read-check-write, **all 10** checkouts succeeded.
- Lock order: 20 customers check out the same two products, half with them in the cart in each order. With lines processed in random order instead of by product id, MySQL reported `Deadlock found when trying to get lock` and the test failed in 3 of 3 runs. With the fixed order it passes.

## ADR-003: Idempotency keys for checkout

**Context.** Clients retry when a response is lost. Without protection, a retried checkout creates a second order and reserves stock twice.

**Decision.** `POST /api/checkout` requires an `Idempotency-Key` header (1–100 characters, chosen by the client, typically a UUID). Keys are stored per user with a SHA-256 hash of the request body.
- The key row is inserted **before** the work is done, with no response yet. The primary key `(UserId, Key)` makes concurrent duplicates fail fast with `409 Request in progress`.
- When the work finishes, the response (status + body) is saved on the key row, and repeats get exactly that response.
- Same key with a different body returns `422`. Keys expire after 24 hours (`Checkout:IdempotencyKeyHours`).
- If the work fails (an empty cart, not enough stock, an exception), the key row is deleted, so the client can retry with the same key.
- A key row that never got a response (the process died mid-request) is treated as abandoned after 5 minutes (`Checkout:AbandonedKeyMinutes`) and can be claimed again.
- The checkout's own writes (stock, order, emptied cart) and the saved response commit in **one transaction**, so there is never an order without its stored response or the reverse.
- The response is stored as `longtext`, not MySQL `json`: MySQL rewrites `json` values (key order, spacing), and a replay should be byte-identical. A test caught this.

**Consequences.** Retries are safe for clients that follow the standard pattern (the IETF `Idempotency-Key` HTTP header draft). Keys older than their lifetime are deleted by the same background worker that expires orders; a test checks that a 25-hour-old key goes and a 2-hour-old one stays.

**Verified.** Tests cover: a repeat returns the same body and `Location` with `Idempotent-Replayed: true` and reserves stock once; 10 simultaneous requests with one key create one order (the others get the replay or `409`); a different body gets `422`; a missing key gets `400`; a key is reusable after a failed checkout; two customers can use the same key string.

## ADR-004: Webhook security and exactly-once effects

**Decision.**
- **Authenticity:** HMAC-SHA256 over `"<timestamp>.<raw body>"` with a shared secret, compared in constant time (`CryptographicOperations.FixedTimeEquals`). Timestamps older than 5 minutes are rejected to limit replay.
- **At-most-once effects:** the event id is inserted into `processed_webhooks` in the **same transaction** as the order change. A duplicate delivery hits the primary key, changes nothing and still returns `200`, so the gateway stops retrying.
- **Races with expiry:** orders carry a `Version` concurrency token. If the expiry worker and a "payment succeeded" webhook race, one loses: the worker skips the order, and the webhook is applied again to the fresh state. A payment that arrives after expiry triggers an automatic refund (FR-12). The refund call happens inside the transaction: if it fails, nothing is saved, the webhook gets a `503`, and FakePay retries it later. Refunds are idempotent at the gateway.
- **Wrong amounts:** a "succeeded" event whose amount or currency doesn't match the order is recorded but doesn't mark the order paid.
- **A payment just after the window:** if a success arrives after `ExpiresUtc` but before the worker has expired the order, the stock is still reserved, so the payment is accepted.

**Consequences.** The order state machine would also reject most repeats on its own (an order can only become `Paid` once). The `processed_webhooks` table still matters: it makes "at most once" explicit for every event type, including ones whose effect isn't guarded by a status, and it records what was done with each event.

**Verified.**
- Signatures: a missing, wrong-secret, more-than-5-minutes-old, tampered or malformed signature gets `401`; unit tests check the parser and the time window. FakePay's own signatures verify with the API's checker.
- Duplicates: with FakePay set to deliver every webhook twice, the first delivery is answered `paid` and the second `duplicate`, both with `200`. The order has one `Paid` history entry and `processed_webhooks` has one row. The same was seen in Docker Compose.
- Retries: with the first 3 deliveries failing, FakePay's 4th attempt marks the order paid.
- Late payment: with webhooks held back until after the order expired, the payment is refunded at FakePay, the order stays `Expired` and the stock is returned once.
- Race: 12 paid orders, webhooks released at the same moment the expiry runs. Every order ends either `Paid` or `Expired` with its payment refunded, and the stock matches. In 4 runs the split was 11 paid and 1 refunded each time, so both paths ran. With the `Version` concurrency token removed, this test (and the simultaneous-cancel test) failed in 3 of 3 runs.

## ADR-005: HybridCache (memory + Redis) for product reads

**Context.** Product pages are read far more often than they change.

**Decision.** .NET's `HybridCache` with Redis as the shared second level. Product detail and list pages are cached for 60 seconds and tagged `products`. Every product write removes that tag. HybridCache also prevents a "stampede": many simultaneous misses for the same key cause one database query, not many.

**Consequences.**
- Stock numbers on product pages can be up to 60 seconds old *if they change outside the API, or through checkout and cancellation*. Admin edits and stock adjustments clear the cache straight away. Checkout and cancel deliberately don't: every order would otherwise empty the catalog cache, removing most of its benefit. That's acceptable because checkout always checks stock in the database (ADR-002).
- Each API instance also keeps entries in its own memory. With several instances, an invalidation reaches the others' memory only when that copy expires, so memory entries last 10 seconds (`Cache:LocalSeconds`) and Redis entries 60.
- HybridCache treats an entry stamped at the very instant of a tag invalidation as invalidated. This errs on the safe side. It showed up in the tests, whose clock was frozen, and made every entry stale until the test clock was allowed to tick.

**Verified.**
- Five repeated reads of a product and a list page cause 3 queries, not 15.
- 50 simultaneous misses on one product cause 1 query.
- A second API instance with an empty memory cache reads the product from Redis with 0 MySQL queries.
- One test checks that each write (update, stock adjustment, create) is visible immediately. Removing the invalidation from any one of the three makes it fail.

## ADR-006: Simple JWT auth

**Context.** The author's ClinicBook project already shows a full token design (rotating refresh tokens, reuse detection, lockout). Repeating it here would add code without adding new evidence.

**Decision.** Register / login with hashed passwords and a 60-minute JWT access token. Roles: `Customer`, `Admin`, with the first admin seeded from configuration.

**Consequences.** Smaller auth surface. Refresh tokens are listed as a known gap rather than half-implemented. Token lifetimes are checked against the app's `TimeProvider`, the same clock that issues them; a test moves that clock 61 minutes ahead and sees the token rejected.

## ADR-007: Same base stack as ClinicBook

.NET 10 LTS, EF Core 10 with Oracle's `MySql.EntityFrameworkCore` provider, MySQL 8.4, xUnit v3 with Testcontainers, Serilog, RFC 9457 ProblemDetails, OpenAPI with Scalar. All are free and open source. Integration tests run the API and FakePay in-process with `WebApplicationFactory`, wired to each other through in-memory HTTP handlers, so tests need no network ports.

## ADR-008: Start the payment with its own call, not inside checkout

**Context.** The first plan (FR-10) had checkout call FakePay and return the checkout URL. Doing that inside the checkout transaction would keep the product rows locked while waiting on the gateway. Doing it after the commit leaves a window where the order exists, the call fails or the process dies, and the stored idempotent response has no payment in it.

**Decision.** Checkout stays one database transaction and returns the order. `POST /api/orders/{id}/payment` then creates the payment session, outside any transaction, and stores the payment id on the order. FakePay keeps one payment per reference (the order id), and the endpoint returns the stored session if there is one, so repeating the call, or racing two calls, yields the same payment. The gateway's `expiresAt` is the order's own expiry.

**Consequences.** Clients make two calls instead of one, which is also how many hosted-checkout providers work (create the order, then the payment). If the gateway is down, the order simply stays unpaid (the endpoint answers `503`) and the customer can try again until the order expires.

**Verified.** Five parallel first requests produce one payment at FakePay and the same id on the order. With a wrong gateway API key the endpoint returns `503` and the order stays `PendingPayment` without a payment id.

## ADR-009: Lock the order row before changing its status

**Context.** Every status change inserts a row into `order_status_changes` and updates the order's `Status` and `Version`. In InnoDB, the insert takes a shared lock on the parent order row (the foreign-key check), and the update then needs an exclusive lock on the same row. When two requests change one order at the same time, each holds the shared lock and waits for the other. MySQL resolves the deadlock by failing one transaction. The `Version` concurrency token kept the data correct, but the losing requests got a `500`. The simultaneous-cancel test did not notice, because it only checked that exactly one cancel succeeded and that the stock was right. Once it also checked the other responses, it failed in 3 of 3 runs, with 7–8 of the 10 cancels answered `500`.

**Decision.** Every path that changes an order's status (cancel, expiry, payment webhooks, ship, deliver, refund) starts its transaction with `SELECT … FOR UPDATE` on the order row, before reading the order. Concurrent changes now queue on that lock. The next one reads the order after the first has committed, so it sees the new status: the state machine answers `400`, or a webhook is acknowledged as having nothing to do. The `Version` token stays as a second guard.

**Consequences.** Changes to the same order run one after another. Changes to different orders don't block each other. The lock is held only for the transaction. The admin refund is the exception: it keeps the lock while it calls the gateway, so that a ship request can't slip in between the refund and the status change. The FakePay call is short, and a gateway timeout is a `503` with nothing saved. One gap remains: if FakePay refunds and the database then fails before the commit, the order stays `Paid` with its payment refunded. FakePay's `payment.refunded` webhook is acknowledged but not acted on yet, so that case needs a manual check. Reconciling the order from that webhook is listed as a next step.

**Verified.** With the lock, the simultaneous-cancel test (every losing cancel must get a `409` or `400`), 8 simultaneous admin refunds, 5 rounds of ship-versus-refund and the expiry-versus-payment race all passed in 3 of 3 runs. Without it, the cancel test failed in 3 of 3 runs.

## ADR-010: Sales reports from the order history, in the shop's time zone

**Context.** The [OrderFlow Insights](https://github.com/eksllbrs-xx/orderflow-insights) dashboard needs sales figures for date ranges. Adding up orders in the browser would move every order over the network and put business rules in JavaScript. Two definitions also had to be settled: *when* a sale counts, and *which day* a timestamp belongs to.

**Decision.**
- Read-only admin endpoints under `/api/admin/reports`, each answered by **one aggregate SQL query**, run on the context's connection with named parameters.
- A sale counts at the `order_history` row where the order became `Paid`, and a refund at the row where it became `Refunded`, each on its own day. So past days never change, and a refund can fall in a later period than its sale. A late payment on an expired order is not a sale.
- Days are calendar days in `Reports:TimeZone` (default `Asia/Manila`). Range limits are converted to UTC in C#, so the `WHERE` clauses compare plain timestamps and can use an index. Grouping by day uses `CONVERT_TZ` with the named zone, which handles daylight saving. That needs MySQL's time-zone tables: the official `mysql:8.4` image loads them, but some managed services don't, so `/health/ready` runs `CONVERT_TZ` and reports not ready if it returns `NULL`.
- New indexes: `order_history (To, AtUtc, OrderId)`, which covers the sales queries, and `orders (CreatedUtc)`.
- Demo data comes from `tools/OrderFlow.DemoData`. It builds orders through the domain classes with past timestamps, so every status change follows the state machine. SKUs start with `DEMO-` and emails end with `@demo.invalid`.

**Consequences.** The rules live next to the data and are tested against real MySQL with hand-computed figures, including orders a minute on either side of Manila midnight. Checked with `EXPLAIN ANALYZE` on 1,396 demo orders:
- Summary and sales by day read only the matching history rows through the covering index (961 rows for 90 days, under 4 ms).
- Top products needed a `JOIN_ORDER` hint. Without it, MySQL started from every order line ever sold and looked up each one's history, so the cost grew with the whole history. For 7 days the hint cut the rows read from 2,015 lines to 136, and the time from 10.9 ms to 0.6 ms.
- Orders by status uses the `CreatedUtc` index for short ranges. For a 90-day range, which covers most orders, MySQL rightly prefers a scan.

These numbers come from a small data set and only show that the plans are sound; they say nothing about performance at scale. Low stock sums each listed product's sales with a subquery over that product's order lines, which is fine for up to 100 listed products.

**Verified by.** `ReportTests` (23 tests) and `DemoDataTests` (2), plus `ReportRangeTests` (12 unit tests, including a 23-hour daylight-saving day in New York). In an experiment, run once and reverted, grouping by the UTC date instead of the Manila date made the sales-by-day test fail.

## ADR-011: Trust `X-Forwarded-For` only from configured proxies

**Context.** The sign-in endpoints are rate-limited per client IP address (10 requests a minute). The [OrderFlow Insights](https://github.com/eksllbrs-xx/orderflow-insights) dashboard reaches the API through its own nginx, so every admin's request arrived from nginx's address: all admins shared one limit, and one person guessing passwords could lock the others out for a minute. nginx already sends the real address in `X-Forwarded-For`, but any client can write that header too. Believing it from everyone would let an attacker send a new made-up address with every attempt and never hit the limit.

**Decision.** A new setting, `ForwardedHeaders:TrustedProxies`, lists the IP addresses of the proxies in front of the API. When it is set, ASP.NET Core's forwarded-headers middleware runs first in the pipeline and replaces the connection's address with the client address from `X-Forwarded-For`, but only for requests whose connection comes from one of those addresses, and only the last entry in the header, which is the one the proxy wrote. The loopback addresses that ASP.NET trusts by default are removed, so exactly the configured proxies are trusted. Only the client address is taken; the scheme and host are left alone, because nothing in the API builds absolute URLs from them. A value that is not an IP address stops the app at startup. When the setting is empty, the default, nothing changes: the header is ignored.

**Consequences.** Behind a proxy, each client gets its own sign-in limit, and request logs show the client's address. The proxy must have a fixed address, which is configured on both sides; in the Insights compose file the dashboard container gets a fixed address on its network. A proxy that is trusted but does not overwrite or append to the header would pass on whatever the client sent, so only proxies that behave like nginx's `$proxy_add_x_forwarded_for` should be listed.

**Verified by.** `ForwardedHeadersTests` (5 integration tests): two clients behind a trusted proxy have separate limits; a client that writes its own header through the proxy is still limited by the address the proxy saw; the header is ignored from any other address and when no proxy is configured; and an invalid setting stops startup. With the middleware removed, the separate-limits test failed. Setting `ForwardLimit` to unlimited did not make the spoofing test fail, because the middleware also stops at the first address that is not a trusted proxy; the limit of one is kept as a second guard.
