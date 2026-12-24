# PayPal integration plan

## Running the integration

Apply the PaymentProviderReferences migration before enabling PayPal. Set the environment values below, enable PayPal and restart the API. The adapter currently accepts USD, EUR, GBP, CAD and AUD. Keep VaultEnabled false until the merchant and client support hosted fields. For checkout include userData.customerRef and a customer name with the example payload. Keep the transaction ID associated with the authenticated customer on the merchant server.

The new SDK methods extend HttpTransport. Use GetGatewaysAsync for available providers. For a redirect, navigate to the returned URL. On return call CompletePaymentAsync with transactionId and customerRef from the merchant session. A pending result requires polling the existing transaction status route or waiting for notification. A verified approval webhook and the reconciliation worker can also capture an approved order. Never fulfill a pending payment.

For hosted_fields, load the PayPal JS SDK with the returned clientId and components=card-fields. Use [the browser helper](./paypal-card-fields.js) with the Add Card response, DOM selectors and an authenticated merchant callback that calls CompleteCardAsync with the setup orderId and server-side customerRef. The helper returns a submit function to run after customer consent. The payment server exchanges the stored setup token. Keep signed SDK calls on the merchant server.

New signed HTTP routes
- GET /api/v1/payment-gateways
- POST /api/v1/payments/transactions/complete with transactionId and customerRef
- POST /api/v1/payments/card-setups/complete with orderId and customerRef

The remainder describes the design and acceptance criteria. Verified event references are saved for background processing. Pending refunds with a provider reference are polled every five minutes. Sandbox acceptance is outstanding.

 Keep PayHere as the default. Enable PayPal explicitly per environment and select it with `provider: "paypal"`. Start with a single merchant receiving its own payments. A platform collecting for several sellers needs a separate onboarding design.

## Gateway selection

The server controls which providers accept new checkouts and card setups. The caller can choose among them using the existing optional `provider` field. Configure the default with the existing PaymentGateway__Provider setting. Add PaymentGateway__EnabledProviders as an array for new operations. Keep provider credentials and adapter availability separate from this policy.

| Mode | EnabledProviders | Provider (default) |
|---|---|---|
| PayHere only | ["payhere"] | payhere |
| PayPal only | ["paypal"] | paypal |
| Both | ["payhere","paypal"] | payhere or paypal |

For both, set PaymentGateway__EnabledProviders__0=payhere and PaymentGateway__EnabledProviders__1=paypal. PayPal__Enabled controls whether the adapter is configured. Require every enabled provider to be configured and the default to be enabled at startup. Preserve existing deployments when the list is absent by allowing all registered providers.

- For new checkout and Add Card, honor an explicit enabled provider. If omitted, use the server default. Reject unknown, disabled or incompatible selections before contacting a gateway. Never silently switch on failure. Return the actual provider in the response.
- For saved cards use the issuing provider, reject conflicts and enforce the new-payment policy. Keep retries on the original provider. Refunds, capture, webhooks and reconciliation must continue on their original gateway even after it stops accepting new payments. Retain the adapter and credentials while that work remains.
- Expose an authenticated GET /api/v1/payment-gateways and SDK equivalent listing enabled providers, default, supported currencies and card capabilities for checkout selection. This describes configuration, not real-time uptime. Enforce the same rules on the server over HTTP and RabbitMQ.
- Test all three modes, omitted and explicit selections, invalid defaults, disabled providers, saved-card conflicts and refunds after a default change.

## 1. Merchant setup

1. Sign in to the [Developer Dashboard](https://developer.paypal.com/dashboard/). Under Testing Tools → Sandbox Accounts, identify the Business seller and a separate Personal buyer. Use test funds only.
2. Under Apps & Credentials → Sandbox, create or select a REST app linked to the seller. Copy its client ID and secret into backend environment variables or a secret manager. Record the seller's merchant ID for payee checks. See [REST setup](https://developer.paypal.com/api/rest/).
3. Register a public HTTPS listener on that app at `https://<api-host>/api/v1/webhooks/paypal`. Copy the resulting webhook ID. Configure the browser return and cancel destinations separately. Use a stable HTTPS tunnel for local testing.
4. Check the real business country, ability to receive payments, and settlement currency before committing to launch. Start sandbox tests in USD. LKR is absent from the [REST currency list](https://developer.paypal.com/api/rest/reference/currency-codes/). Reject unsupported requests before creating an order. Never relabel an LKR amount as USD.
5. For standalone Add Card, confirm country eligibility and Advanced Credit and Debit Card Payments approval. Enable Accept payments and Vault in the app settings. Test [hosted Card Fields](https://developer.paypal.com/sdk/js/v5/save-without-purchase/cards/) separately. Keep card features off if unavailable. Saving a PayPal wallet is a separate product decision.

Proposed .NET environment variables, pending implementation

```dotenv
PayPal__Enabled=false
PayPal__Environment=Sandbox
PayPal__ClientId=<sandbox-app-client-id>
PayPal__ClientSecret=<sandbox-app-secret>
PayPal__MerchantId=<sandbox-seller-merchant-id>
PayPal__WebhookId=<sandbox-app-webhook-id>
PayPal__ReturnUrl=https://<app-host>/payments/paypal/return
PayPal__CancelUrl=https://<app-host>/payments/paypal/cancel
PayPal__VaultEnabled=false
```

Use the backend process environment. Verify any local .env loader before relying on it. Keep secrets and access tokens out of Git, SDK messages, browser responses and logs. Only the public client ID may be needed by the browser SDK. Switch Enabled on after configuring the sandbox.

## 2. Backend and SDK contract

The backend references PaymentModule.Contracts 2.0.0. Review changes together with `E:\projects\payment-module-sdk\src\PaymentModule.Contracts` and `PaymentModule.Client`. Preserve the existing provider, action, url and fields properties and PayHere form_post behavior.

Example checkout business payload, inside the existing transport envelope

```json
{"provider":"paypal","orderId":"SHOP-104","amount":25.50,"currency":"USD","idempotencyKey":"shop-104-a"}
```

Corresponding PayPal Orders v2 body, built only by the backend adapter

```json
{
  "intent":"CAPTURE",
  "purchase_units":[{"custom_id":"<transaction-id>","amount":{"currency_code":"USD","value":"25.50"}}],
  "payment_source":{"paypal":{"experience_context":{
    "return_url":"https://shop.example/payments/paypal/return",
    "cancel_url":"https://shop.example/payments/paypal/cancel"
  }}}
}
```

Return action `redirect` and the PayPal approval URL. Keep provider JSON private. Audit validators and HTTP/RabbitMQ mappings for PayHere-only assumptions. Add a neutral approval-completion command keyed by transaction ID and a card setup completion command keyed by setup ID. Bind both to the authenticated owner. Use an explicit new action for hosted card fields with documented public fields. Ensure older clients cannot select unsupported actions. Preserve existing refund JSON including `refund_id` and optional `amount`. Add serialization fixtures, version the packages together and update backend references using a local package feed for testing.

## 3. Implementation sequence

1. Register PayPalOptions, an HTTP client and PayPalAdapter implementing IPaymentGateway alongside PayHereAdapter in Program.cs. Reuse PaymentGatewayResolver. Validate enabled configuration, select fixed sandbox/live API hosts, cache OAuth client-credentials tokens until shortly before expiry, redact logs and bound retries.
2. Add a migration for a separate indexed provider order ID. Keep the local order ID, transaction ID and provider order ID distinct. Reserve ProviderRefId for the capture ID used by ProcessRefundCommandHandler. Store each provider refund ID separately. Persist operation keys before outbound calls. Use distinct stable PayPal-Request-Id values for each supported create, capture and refund operation, including retries.
3. Create one [Orders v2](https://developer.paypal.com/docs/api/orders/v2/) order per attempt. Persist the ID and approval link before responding. On return, have the merchant backend request completion. A verified CHECKOUT.ORDER.APPROVED event can trigger the same guarded capture path if the browser closes. Look up the stored order, verify ownership, payee, amount, currency and transaction reference. Serialize concurrent capture attempts. POST /v2/checkout/orders/{id}/capture. Only a verified completed capture marks payment successful. Handle pending, declined, additional payer action and cancellation without assuming a browser redirect proves payment.
4. Reuse WebhooksController and ProcessWebhookCommandHandler. Verify the event with PayPal's [signature verification API](https://developer.paypal.com/api/rest/webhooks/rest/) using the configured webhook ID, transmission headers and original event. Persist verified events with a unique provider/event ID and retry failed processing. Subscribe to approval, capture completed/pending/declined/reversed and refund completed (PAYMENT.CAPTURE.REFUNDED), pending and failed [events](https://developer.paypal.com/api/rest/webhooks/event-names/). Prevent stale updates and duplicate notifications. Route reversals for review.
5. Update ReconciliationService and GetPaymentStatusQuery, which currently pass the local order ID. Resolve the stored PayPal order ID before querying PayPal. Recover missed approvals and captures, distinguish unavailable from missing, and reconcile unknown outcomes before retrying. Reuse the existing settlement and notification handlers.
6. Enable SupportsPartialRefunds. Pass the stable local refund ID through the gateway port and update other implementations and tests. Use [Payments v2](https://developer.paypal.com/docs/api/payments/v2/) POST /v2/payments/captures/{capture_id}/refund. Send {} for an initial full refund or an explicit amount such as {"amount":{"currency_code":"USD","value":"5.00"}} for a partial. For a full request after partials calculate the remaining balance under lock. Count pending reservations, reject over-refunds, match events by provider and refund ID, and reconcile ambiguous results before releasing funds for another refund.
7. Add Card requires frontend work. Create a v3 vault setup token server-side, persist its association with the customer and setup attempt, collect consent and card details through PayPal Card Fields, then exchange the approved setup token for a payment token on the server. Never collect raw card numbers or CVV. Store the protected token and masked display details. Reuse the pending setup on retry. For saved-card payments enforce provider and customer ownership, use the vault ID in Orders v2 and support additional authentication.

## 4. Release checks

- Run backend and SDK builds, PayHere regression tests, transport contract tests and mocked PayPal API tests. Verify disabled configuration, unsupported currency, wrong merchant, forged events, duplicate or delayed events, timeouts and concurrent capture/refund requests.
- Sandbox acceptance includes approval, cancellation, missed return, full refund on a fresh capture, then a separate USD 25.50 capture with refunds of 5.00 and 20.50. Reject a further 0.01. Check database balances and one notification per transition. Test hosted card setup and reuse separately with eligible credentials.
- For live use, verify the Business account and product approvals, provision a separate Live app and webhook, replace all sandbox values and verify HTTPS destinations. Release checkout and refunds first. Enable vaulting after its own acceptance checks. To roll back, stop new PayPal attempts while keeping webhooks, reconciliation and existing refunds available.
