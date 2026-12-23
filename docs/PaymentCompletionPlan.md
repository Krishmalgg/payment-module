# Payment Module: Completion Plan

Status date: 2026-12-05
Scope: the payment service in `src/PaymentModule.*` and what it needs from the main server.

Written for: the developers who finish and ship the payment module.

---

## 1. Where we are

### Working (verified in logs)

| Area | Evidence |
|---|---|
| Checkout (`POST /api/v1/payments/initiate`, PayHere form) | Order `D100F738…` created, form returned |
| PayHere webhook → status update | `D100F738…` got `status_code=2`, `SignatureValid=true`, PENDING → COMPLETED at 21:20:01 |
| Outbox → RabbitMQ | Message `main.notifications.status.requests` published and confirmed at 21:20:01 |
| Reconciliation (pull-based backup) | Searches return 200 after the token fix (uncommitted) |
| Refund | Reported working by the team |

### Written but not verified end to end

| Area | Code | Gap |
|---|---|---|
| Add card (`POST /api/v1/payments/add-card`) | `AddCardCommandHandler`, `CardSetupWebhookHandler` activates the card | No successful run in logs |
| Pay with a saved card | `CreatePaymentIntentCommandHandler.ResolvePaymentMethodTokenAsync` → PayHere charge → `/webhooks/payhere/instant-payment` | No successful run in logs |
| List stored cards (`GET /api/v1/payments/stored-cards/{userId}`) | Exists | Confirm it returns only `ACTIVE` cards |

### Missing

| Item | Notes |
|---|---|
| Remove a saved card | No endpoint, no domain method. `StoredCard` has only `Activate` and `MarkAsFailed`. |
| Wallet top-up | No code. `SecureDbContext` has a comment saying the Wallet entity "no longer exists". |
| Wallet refund | No code. |
| Refund webhook handler | `WebhookEventType.Refund` exists, but no `IWebhookEventHandler` is registered for it. Refund notifications are ignored. |
| Payment status lookup endpoint | Frontend has no way to read a transaction's state. |
| Real success and cancel handling | `GET /payments/success` and `/cancel` only echo the input. |
| Main server RabbitMQ consumer | The queue `main.notifications.status.requests` has 0 consumers and 156 waiting messages. This is outside this repo. |

### Known bugs and risks

| # | Problem | Where | Impact |
|---|---|---|---|
| B1 | "Payment is Pending" is treated as "no record". An order left pending for 60 minutes is closed as FAILED, and FAILED is sent to the main server. | `PayHereAdapter.GetTransactionStatus` | Wrong status sent to main server if the customer pays later |
| B2 | An unsigned webhook for an existing order marks the transaction SUSPICIOUS. Later notifications for that order are ignored. The webhook route skips S2S checks. | `PaymentWebhookHandler` | Anyone who knows an order ID can freeze a payment |
| B3 | The request logger writes the full `x-api-key` and `x-signature` headers to the log. | `RequestHeaderLoggingMiddleware` | Key exposure |
| B4 | The main server logs the Supabase refresh token from the cookie in plain text. | Main server | Session hijack risk |
| B5 | The body logger writes full payloads, including email, name and address. | `RequestBodyLoggingMiddleware` | Personal data in logs |
| B6 | Secrets are committed in `appsettings.json` (encryption key, HMAC secrets, API keys). | `src/PaymentModule.Api/appsettings.json` | Secrets in git history |
| B7 | ngrok URL changes on restart, so PayHere notify URLs break. | `appsettings.json` | Webhooks stop arriving |
| B8 | The token fix is uncommitted. | Working tree | Not yet in git |

---

## 2. Phases

Each phase has a goal, tasks, and a "done when" check. Finish a phase before starting the next, except where tasks are marked as parallel.

### Phase 1: Close the payment loop (checkout, refund, status to main server)

**Goal:** every payment type we already have reaches the main server correctly.

Tasks:
- [ ] Commit the PayHere token fix (B8). Use the commit message drafted for `PayHereAdapter.cs`.
- [ ] Set up a static ngrok domain so the notify URL stops changing (B7). Move the public base URL into one config value, and build the three PayHere notify URLs from it.
- [ ] Main server: add a RabbitMQ consumer for `main.notifications.status.requests`. Drain the 156 waiting messages. Do not purge the queue.
- [ ] Fix B1: treat PayHere "Payment is Pending" as "still in progress". Leave the order PENDING and let reconciliation check again later.
- [ ] Implement the refund webhook handler (`IWebhookEventHandler` for `WebhookEventType.Refund`), so asynchronous refund results update the refund record.
- [ ] Add an end-to-end check for: checkout → webhook → outbox → main server, and refund → main server.

**Done when:** a new checkout and a new refund both show the final status in the main server's database, and the RabbitMQ queue stays near 0 with at least one consumer.

### Phase 2: Security and safety

**Goal:** remove the risks in section 1 before adding new features.

Tasks:
- [ ] Fix B2: when a webhook fails signature verification, record it as a suspicious notification but do not change the transaction. Only a verified webhook may change status.
- [ ] Fix B3: mask `x-api-key`, `x-signature`, and any `Authorization` or cookie header in the header logger. Log names only, never values.
- [ ] Fix B5: remove email, name, address and card fields from the body logger. Keep the order ID and status.
- [ ] Fix B4 (main server): stop logging the refresh token. Rotate any token that was logged.
- [ ] Fix B6: move the encryption key, HMAC secrets and API keys out of `appsettings.json` into user secrets or environment variables. Rotate every value that was committed.
- [ ] Remove the `Console.WriteLine` debug output from the controllers and consumers.

**Done when:** a grep of the logs for the API key, a refresh token or an email address returns nothing, and an unsigned webhook can no longer change a transaction.

### Phase 3: Saved cards

**Goal:** a user can add a card, pay with it, list it, and remove it.

Tasks:
- [ ] Verify add-card end to end with PayHere sandbox: `add-card` → PayHere preapproval → `/webhooks/payhere/add-card` → card ACTIVE.
- [ ] Verify paying with a saved card: `initiate` with `paymentMethodId` → PayHere charge → `/webhooks/payhere/instant-payment` → COMPLETED.
- [ ] Verify `GET /stored-cards/{userId}` returns only ACTIVE cards and never returns the raw token.
- [ ] Add `DELETE /api/v1/payments/stored-cards/{cardId}`. It marks the card REMOVED (soft delete, keep the row for audit), checks that the card belongs to the caller, and returns 404 for another user's card.
- [ ] Block charges against REMOVED or FAILED cards. The existing check in `ResolvePaymentMethodTokenAsync` already requires ACTIVE; add a test for it.
- [ ] Confirm with PayHere whether the preapproval token must be revoked on the provider side when a card is removed. If it must, call their API from the delete handler.
- [ ] Add tests: remove card, remove another user's card, charge a removed card.

**Done when:** add, pay, list and remove each work in sandbox, and the tests above pass.

### Phase 4: Wallet

**Goal:** top up a wallet, and refund to it.

Decisions needed before starting (see section 3):
- Does the wallet balance live in this service or in the main server?

Tasks (if the wallet lives here):
- [ ] Add a `Wallet` entity and a `WalletLedger` table. The ledger is append-only, so every credit and debit is a row.
- [ ] Wallet top-up: a checkout with purpose `WALLET_TOPUP`. On a COMPLETED webhook, add a ledger credit once. Use the transaction ID as the idempotency key.
- [ ] Wallet payment: a debit in the ledger, in the same database transaction as the order update.
- [ ] Wallet refund: either a ledger credit (refund to wallet) or a gateway refund (refund to card). Make the destination an explicit field on the refund request.
- [ ] Publish wallet balance changes to the main server through the same outbox.

Tasks (if the wallet lives in the main server):
- [ ] Define what this service sends to the main server for a top-up, and what the main server must reply with.

**Done when:** a top-up increases the balance exactly once, even if the webhook arrives twice, and a refund to wallet matches the ledger.

### Phase 5: Hardening and release

**Goal:** the module can be run and supported in production.

Tasks:
- [ ] Add `GET /api/v1/payments/{orderId}` returning the transaction's status, so the frontend can poll after checkout.
- [ ] Replace the `success` and `cancel` stubs. They should show the real status of the transaction, not echo the input.
- [ ] Check whether the transaction status change and the outbox row are saved in one database transaction. If they are saved separately, a crash between the two loses the notification. Fix it if so.
- [ ] Add alerts for: outbox messages in the DLQ, main-server queue with 0 consumers, reconciliation `queryFailed` above 0, and outbox errors.
- [ ] Remove dead code and unused config (for example the URLs under the `Webhooks` section when RabbitMQ is the only mode).
- [ ] Write a short runbook: how to restart ngrok or replace its domain, how to check the queue, how to replay DLQ messages.
- [ ] Optional, if approved: PayPal adapter (`PayPalAdapter : IPaymentGateway`). The design is in the earlier discussion: checkout as Redirect, capture on return, webhook signature verification, refund by capture ID.

**Done when:** the runbook has been followed once by someone other than its author, and the alerts fire in a test.

---

## 3. Decisions needed

1. **Wallet ownership.** Does the wallet balance live in this payment service or in the main server? This decides whether Phase 4 is built here or only specified here.
2. **PayPal.** Is PayPal in scope for this round, or after Phase 5?
3. **Card revocation.** Does PayHere require a server-side call to revoke a preapproval token when a card is removed? This changes Phase 3.

## 4. Order of work

Phases 1 and 2 come first, in that order, because they fix what is already live.
Phase 3 can run in parallel with Phase 2, because it touches different code.
Phase 4 waits for decision 1.
Phase 5 comes last.
