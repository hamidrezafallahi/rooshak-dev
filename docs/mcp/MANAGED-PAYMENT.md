# R-MCP-06C1 — Managed payment lifecycle and Zarinpal contract

## Scope and activation
Core and strict provider adapter implemented, not yet reachable from any HTTP or MCP payment entrypoint. Existing managed order/payment mutation fences remain; legacy storefront IPaymentGateway and payment flow unchanged. Existing checkout flags remain default off; do not enable managed checkout commit for real customers until 06C2 and release gates. No actual provider call. Two shop migrations must be applied in order before new backend launch, even when flags off: 20261213070000_CustomerCheckoutOperations, 20261213080000_ManagedCheckoutPayment. The latter adds nullable metadata, unique attempt/payment/provider identifiers and Payment FK Restrict to existing CheckoutOperations (Payment table singular); no data migration or second payment aggregate. Preserve ledger on rollback.

## Provider contract
Official references checked 2026-12-13:
- https://www.zarinpal.com/docs/paymentGateway/connectToGateway
- https://www.zarinpal.com/docs/paymentGateway/moreFeatures/currency
- https://www.zarinpal.com/docs/paymentGateway/sandBox

Store uses toman. Convert exactly x10 to integer IRR (reject zero/negative, nonintegral rial, above conservative Int32 ceiling; actual merchant amount limits remain to be verified). Request sends currency IRR explicitly; verify uses the exact persisted integer rial. Production origin payment.zarinpal.com; sandbox origin sandbox.zarinpal.com. Sandbox UUID merchant and S authority, production A authority. Fixed request/verify/StartPay paths. No arbitrary callback: construct exact HTTPS trusted storefront callback using operation UUID. Persist attempt UUID and send as metadata.order_id for reconciliation (not provider idempotency guarantee). Merchant identity SHA256 binds gateway profile and merchant UUID; unique authority/ref scoped to this identity. No credentials in ledger; no card/PAN/hash in logs or outputs. No auto redirect/retry of provider request. Bound response size and timeout; positive code 100 on request plus valid authority, code 100 or 101 on verify plus valid nonzero numeric ref_id and HTTP success/valid JSON. All other results unknown rather than assume payment failed. Official 101 indicates already verified, but a missing reference remains unknown.

## Lifecycle
Begin requires active owned customer, committed unexpired reservation, exact immutable order quote, active configured online method, no existing payment, valid exact amount. One serializable transaction creates existing Payment entity and stores starting + attempt UUID + IRR amount + merchant hash. Dispatch=true only from winning committed Begin; duplicate returns stored state with Dispatch=false; unknown commit must not dispatch. No retry with a new attempt. Adapter must be invoked once by trusted orchestrator, using this exact claim. RecordRequest persists authority or unknown. A stored authority can be reused for customer handoff only while committed and unexpired. Unknown without authority is a manual/provider inquiry case; cannot safely create a new provider request.

ReadVerification matches owned active customer, exact persisted authority, merchant, amount, order and pending Payment, never trusts callback Status as success. Repeated verification of a known authority can reconcile lost result; positive verified reference commits Payment.Success, Order.Paid and checkout paid state together; no new cart cleared. Same reference replay returns same result; different reference conflicts. Expiry sees pending Payment and marks reconcile_required without returning inventory or coupon; verified result may settle that exact reservation later. Paid order cannot expire. Do not automatically release stock on uncertain provider response. No automated reconciliation/refund of unknown/no-authority in this phase.

## 06C2 remaining
Wire orchestration with fresh DI scopes around each committed DB phase; network outside transaction. Dispatch only on successful new claim; capture known provider result with bounded post-response persistence. Strict server-owned configuration, sandbox first, explicit human signed start and trusted handoff URL, callback read-only display + explicit verification action with exact authority. Operator reconciliation for missing authority, timeout/crash and provider 101 without reference. Add managed payment status safe projection and full human/API integration tests; legacy payment fences must remain until controlled replacement. Verify actual merchant currency/limits and sandbox, no production activation by default. Existing mixed legacy writer and REST ownership/release blockers remain.

## Tests
Disposable PostgreSQL tests extend CustomerCartTests with both committed migration DDLs and review SQL, concurrent claim and settlement, owner/merchant/authority isolation, unknown no redispatch, expiry/reconciliation, and exact receipt. Synthetic HttpMessageHandler tests exercise adapter protocol without network. No production or real sandbox call, no browser integration or full historical migration replay; CI pending.

## 06C2 — Human handoff, callback and reconciliation (authored; CI pending)

Implemented the orchestration and browser/API entrypoints described above. No new schema migration. No real network call in tests. No production payment activation; sandbox-only is enforced in code, even when flags are set.

### Staging operator setup
Set existing customer identity/issuer/consent origin/approval settings as previously documented, apply both checkout migrations, and configure the following *only in isolated synthetic Development/Staging*. API environment variables:

```text
AgentInterface__ManagedPaymentReconciliationEnabled=false
AgentInterface__ManagedPaymentStartEnabled=false
ManagedPayment__Profile=sandbox
ManagedPayment__MerchantId=<operator-supplied sandbox UUID>
ManagedPayment__MethodCode=<exact active online PaymentMethod.Code>
CustomerCheckout__PaymentSecret=<separate random secret at least 32 bytes>
```

Frontend server runtime (not NEXT_PUBLIC): CUSTOMER_MANAGED_PAYMENT_SECRET must match API PaymentSecret; existing CUSTOMER_OAUTH_ISSUER and CUSTOMER_OAUTH_CONSENT_ORIGIN required. Supply env through deployment configuration, never commit keys. Review `ManagedPaymentEndpoints.Settings` and configure actual sandbox merchant/limits. Enable reconciliation first; enable starts only with checkout approval/commit/expiry flags and after isolated validation. No real production profile supported by these endpoints. Keep CustomerOAuth enabled, reconciliation flag and same sandbox merchant/secret while outstanding attempts exist; pausing starts alone leaves verification available. Do not turn off expiry worker while reservations exist. Rotate secrets coordinated across API and frontend; existing short-lived forms become invalid and can be reloaded.

### Flow
Human opens order receipt and payment page. GET is read-only and shows exact decimal-string toman and integer rial. Separate explicit signed start POST uses persisted revision. DB phases use independent DI scopes and network outside DB transaction; only winning Begin dispatches one Request. Known reply is persisted with bounded idempotent database-only retry, then fresh read verifies same handoff is still allowed. No re-dispatch after unknown. StartPay URL constructed by fixed sandbox origin, checked again by storefront. Callback ignores Authority/Status and all other untrusted fields, strips query to unique operation UUID and redirects to review. Explicit signed Verify POST loads stored authority and amount, no original OAuth grant needed after committed order; only positive provider response settles. Paid replay does not contact gateway. Verify may be repeated for known authority to recover a missing result; no browser field is proof of payment. No new MCP tools.

### Controlled reconciliation runbook
When a request is stuck in starting/unknown, or the receipt says reconcile_required, **do not create a replacement attempt or mark paid/failed manually**. Customer can reopen the same receipt and use Verify if an authority is known. Operator should inspect the exact attempt using a restricted read-only shop DB session (example below), compare the original attempt UUID / metadata.order_id, merchant profile, amount and creation time with authenticated provider records. Do not publish identifiers in logs or tickets outside the support channel. If authority was never persisted (crash, timeout, lost response), a provider inquiry is required; this version has no automatic authority adoption, refund, retry, or stock release. If a valid provider reference cannot be recovered (including 101 without ref), retain reservation in reconciliation state and escalate. A dedicated verified recovery path must be reviewed before any repair or release. No arbitrary SQL update is prescribed.

```sql
BEGIN READ ONLY;
SELECT "Id", "OrderId", "State", "PaymentState", "PaymentAttemptId",
       "PaymentId", "GatewayAmount", "GatewayCurrency", "PaymentStartedUnix",
       ("GatewayAuthority" IS NOT NULL) AS has_authority,
       ("GatewayReference" IS NOT NULL) AS has_reference
FROM "CheckoutOperations"
WHERE "State" = 'reconcile_required' OR "PaymentState" IN ('starting', 'unknown')
ORDER BY "PaymentStartedUnix" NULLS LAST
LIMIT 100;
COMMIT;
```

Actual sandbox connectivity, reverse proxy, browser CSRF/redirect, merchant-specific constraints and production authorization/mixed legacy writer/managed order fulfillment gates remain pending; positive orchestration uses real disposable PostgreSQL + fake HTTP; actual auth endpoint denial cases use TestServer. CI evidence pending. Next R-MCP-07 Studio integration after CI.
