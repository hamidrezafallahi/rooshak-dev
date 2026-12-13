# R-MCP-11 — Final acceptance and release readiness

## Decision and exact evidence

Status: implementation acceptance candidate; **NOT authorized for production MCP activation**. R-MCP-10 exact head c16b94c412691194fa34867e8a62760dba8ffbbe passed four actual CI runs: 49106168862 (identity, customer, cart, payment and article regressions), 49106168849 (public foundation), 49106168839 (frontend typecheck), 49106168854 (actual Studio and independent wire). PR #20 was still open at start; 11 depends on that tested head, targets master for existing PR workflows, and must be reviewed after #20. No merge, registry push or VPS deploy executed by this task.

The following is evidence of isolated code-level acceptance, not evidence that the site has enabled MCP in production.

| Capability | Evidence / boundary |
|---|---|
| Public | 14 read tools, public projection and metadata, actual C# SDK and Python TLS client |
| Customer | Real OpenIddict PKCE + consent fixture, scope/owner isolation, profile/address/order reads; customer cart bounded mutation with revision; checkout preview and human approval/receipt, no agent confirmation tool |
| Payment | Synthetic PostgreSQL lifecycle and fake HTTP provider; sandbox-only managed Zarinpal adapter; no actual merchant call or live financial acceptance; unknown attempts remain held |
| Studio | Exact four-tool content-article-mcp-v1, signed v2 approval bound to resource/destination/revision, durable receipt, actual pinned Node worker and independent TLS probe; no legacy Content REST fallback |
| SEO | Four protected read reports using existing SeoOpsService; no actual traffic/visit/conversion provider, explicit not_supported |
| Administrative | Five independent read scopes, bounded projections, existing domain price; no broad admin roles, PII, sensitive writes or financial operations |
| Client compatibility | C# SDK, Python stdlib JSON-RPC, actual Studio TypeScript worker. No certification of commercial desktop clients or live proxy/browser integration |

Latest accepted historical gates: 07D 49101017809, 08 49102238896, 09 49104950752, 10 49106168854. R-MCP-11 adds a mandatory PR-only local production-image candidate workflow (no registry push/deploy) and database readiness check. Until exact-head candidate and required regression CI pass, final code acceptance is pending. Do not equate phase count with production readiness.

## Docker / deployment review

Reviewed both actual production Dockerfiles, development compose, .env.example, .dockerignore, gitignore, existing PR/main workflows and full API Program. Production images use non-root users. The production backend Dockerfile defaults to ASPNETCORE_ENVIRONMENT=Production. The original R-MCP-11 startup guards rejected all Production activation. R-MCP-ALIGN-01 replaces that absolute block with the explicit AgentInterface:ProductionEnabled operator gate in both MCP and service identity hosting; all individual resource flags are still required. Do not bypass the guard by relabeling the live website as Staging. All optional capability flags are default off; explicit false defaults added to .env.example. Legacy human storefront remains supported. Optional legacy automation seed password in template is now blank rather than a fixed password; this is not a migration or deletion of existing accounts.

Existing /health was liveness-only and startup tolerates migration/database failure. Added /health/ready: verifies shop database connectivity and no pending EF migrations, and the separate identity DB if registered. Default response contains only Healthy/Unhealthy; no schema/connection details. Existing /health remains liveness; backend production Docker health check and development compose use readiness. It is not a full data integrity or schema drift audit, and does not prove provider or MCP health. External infrastructure must use the readiness endpoint when deciding traffic/cutover. No changes to the external deployment repository or VPS were made. Its current compose healthcheck overrides, reverse-proxy rules, Docker image labels and actual database state remain unverified.

New .github/workflows/mcp-release-candidate.yml builds the actual production Dockerfiles once on the exact PR head, with synthetic frontend origin, no registry login or push. Containers run on an isolated internal Docker network with disposable PostgreSQL, no published host ports or real credentials. It verifies non-root images, actual API startup migration history, empty operation ledgers, a normal blog slug read, MCP paths unavailable with all flags disabled, frontend health, liveness vs readiness during database outage, and production flag activation fails closed. It does not activate or test a live website. Existing C# and cross-runtime gates are preserved. No new schema migration in 11.

**Important:** .github/workflows/main.yml on push to master automatically pushes SHA-tagged changed backend/frontend images and SSH-deploys to /opt/shop on the VPS. Merging this or an outstanding backend PR is therefore a release action, not merely code housekeeping. Review/authorize the image publication and deployment before merge. Do not merge automatically. No change to this existing automation in 11.

## Migration preflight and rollback

Shop (AppDbContext), in this order on the existing shop DB, are mandatory even when MCP flags are disabled because legacy mutation guards query the ledgers:
- 20261213070000_CustomerCheckoutOperations
- 20261213080000_ManagedCheckoutPayment
- 20261213090000_ArticleIntegrationLedger

Dedicated identity (ServiceIdentityDbContext), on a different database only:
- 20261211081706_InitialServiceIdentity

Existing 07D and 10 wire CI applied all committed migrations on isolated fresh databases; identity snapshot check is strict. Shop's legacy platform-dependent seeded EntityConfig snapshot warning is suppressed in existing infrastructure. Full live upgrade history/schema parity is not asserted. Do not treat EnsureCreated or an empty-DB replay as proof that an existing legacy production database can migrate. Before authorizing release: back up shop and identity databases separately, verify restoration in an isolated copy, record applied migration IDs and review SQL and current table shape. If production is still pre-ledger, explicitly plan/apply the three shop migrations before exposing the new API; existing startup auto-migration can apply them, but readiness must be healthy and history verified before routing. Never baseline an unknown schema blindly. No sample seed/truncate scripts during migration or release. Generate idempotent review SQL from the exact candidate using explicit local/isolated connection strings (never a live default):

```bash
dotnet ef migrations script --idempotent --context AppDbContext \
  --project BackEnd/Infrastructure/Infrastructure.csproj \
  --startup-project BackEnd/Api/Api.csproj --output shop-review.sql
dotnet ef migrations script --idempotent --context ServiceIdentityDbContext \
  --project BackEnd/Infrastructure/Infrastructure.csproj \
  --startup-project BackEnd/Api/Api.csproj --output identity-review.sql
```

Record image SHA, database backup identifiers, migration history and readiness result. On failure stop rollout and route back only after verifying previous image compatibility with additive schema and existing ledgers. Do not drop checkout/article tables or roll back migration history while operations, reservations, imported articles or receipts exist. For uncertain payments stop starts, keep reconciliation/expiry available for outstanding reservations, and follow MANAGED-PAYMENT.md. Restore only with explicit data-loss/reconciliation decision; never auto-reseed or truncate.

## Staging-only Studio handoff

The actual pinned Studio worker source was verified at acca2e546cdae3c4d9c3a4c854fd51e38eb0fefa. No modification of Studio or Luca; no claim that the latest Studio master currently contains a deployed Rooshak connection. The owner must supply an isolated staging origin and approve provisioning. Do not point an agent to production yet.

1. Prepare separate shop and identity DBs; apply committed migrations; mount distinct signing/encryption RSA PFX certificates read-only, inject their passwords and existing JWT key through secret management. Identity/issuer setup and CLI lifecycle: SERVICE-IDENTITY.md. Configure exact HTTPS origin behind trusted proxy, not a path or internal HTTP URL. Do not expose backend port publicly; proxy must overwrite forwarding headers from the public edge and forward canonical Host, Proto and intended client IP; verify that only trusted ingress reaches the backend. Existing private-network forwarding trust and ingress rate limiter need real environment review.
2. In isolated Staging only set ServiceIdentity__Enabled=true, AgentInterface__ServiceEnabled=true, ServiceIdentity__Issuer=https://<staging-api>/api/service-identity/, ConnectionStrings__ServiceIdentity to the dedicated DB, ServiceIdentity__WorkloadMcpClients__<client>=true. ContentIntegration__Enabled=true, ContentIntegration__Authors__<client> to an active actual ContentEditor/Admin author per contract, ContentIntegration__PublicBaseUrl=https://<staging-storefront>/. Public and customer routes are separately optional, not prerequisites for Studio.
3. Provision confidential client using existing operator CLI create, with explicit articles.read, articles.draft.write, articles.publish only as approved. Store credential in Studio secret vault; never add it to prompts, Git, frontend NEXT_PUBLIC or shared logs. Configure Studio destination service MCP resource and exact issuer metadata; use site public origin separately for the destination URL. Start with publish and delegation disabled; verify discovery and health first. With read+draft+publish scopes and content enabled the exact tool list must be four. Do not grant SEO/admin scopes to Studio.
4. Approval authority key remains private in Studio. Rooshak gets only the RSA public PEM and matching key ID via ContentIntegration__ApprovalAuthorities__<client>__PublicKeyPem / __KeyId. Enable ContentIntegration__DelegatedApprovalEnabled and __PublishEnabled only after independent staging review and explicit authorization for synthetic publication. Verify matching URL and signature policy, draft remains inactive before approval, exactly one publication/receipt after approval, public readback and reconciliation by original operation key after uncertain response. No real article published by R-MCP-11.
5. For Customer OAuth/checkout, separately configure consent origin, frontend server-only secrets, exact redirect, and human approval/expiry settings as documented in CUSTOMER-OAUTH.md, CUSTOMER-CHECKOUT-APPROVAL.md, MANAGED-PAYMENT.md. Keep cart writes, checkout commit and payment starts off until their additional gates below pass. No commercial MCP desktop client certification; see CLIENT-COMPATIBILITY.md.

## R-MCP-ALIGN-01 — controlled Production configuration (not an activation runbook authorization)

Compared Rooshak base `34f87eda43b4cd99e01d4d9390184cfe0167aed3` with [Luca master `68da93a3ecef22eadcab4208d7441670b53528ba`](https://github.com/hamidrezafallahi/luca-dev/tree/68da93a3ecef22eadcab4208d7441670b53528ba) and its reference baseline. Both host registrations now require Development/Staging or explicit Production opt-in. Custom environments remain rejected. The opt-in alone maps no resources and does not enable OAuth or any write. Restart is required for startup flags; do not treat config reload as activation or revocation. No domain, migration, payment or tool-schema changes. Existing release/deployment workflow is unchanged.

For a future owner-authorized Studio connection, first perform the isolated staging handoff above, then approve release/ingress/database readiness separately. In Production keep ASPNETCORE_ENVIRONMENT=Production and explicitly set the following only in operator-managed runtime configuration (never commit credentials):

```dotenv
AgentInterface__ProductionEnabled=true
ServiceIdentity__Enabled=true
AgentInterface__ServiceEnabled=true
AgentInterface__Enabled=false
AgentInterface__CustomerEnabled=false
ContentIntegration__Enabled=true
ContentIntegration__PublishEnabled=false
ContentIntegration__DelegatedApprovalEnabled=false
SeoMcp__Enabled=false
AdminMcp__Enabled=false
ServiceIdentity__Issuer=https://<canonical-api-origin>/api/service-identity/
ServiceIdentity__WorkloadMcpClients__<client>=true
ContentIntegration__PublicBaseUrl=https://<canonical-storefront-origin>/
ContentIntegration__Authors__<client>=<active-author-id>
```

Inject the separate identity DB connection and distinct current RSA PFX signing/encryption paths/passwords as secrets. Provision the confidential client through the existing CLI with exact `/mcp/service` resource and `articles.read` initially; add `articles.draft.write` and `articles.publish` only after review. Studio must use the exact HTTPS resource, issuer metadata `/.well-known/oauth-authorization-server/api/service-identity/`, token endpoint `/api/service-identity/token`, `content-article-mcp-v1`, `content-article-v2`, and its per-site secret vault. Read-only onboarding is not a successful write-profile acceptance. For the frozen four-tool writer profile, provision all three article scopes, verify its exact discovery, install only the matching RSA public approval key and KeyId in Rooshak, and enable Publish/DelegatedApproval only under separate owner approval. Keep the private key in Studio; no REST fallback. Validate signed destination/revision and reconcile by original operation key. Do not configure SEO/admin scopes on the Studio client. The customer cart write, checkout approval/commit/expiry and managed payment start/reconciliation flags remain independently default-off; the payment adapter remains sandbox-only. Preserve existing outstanding-operation reconciliation procedures when disabling a previously used profile.

Optional Luca differences are not adoption requirements: extended owned article reads/revisions/publication lifecycle are not implemented as the Luca extension profile (Rooshak frozen Studio remains four tools); bounded media/tag assets are not in Rooshak v1; analytics summary requires a real telemetry source (current SEO explicitly reports not_supported); Luca `clear_my_cart` human-confirmation flow is not a required Rooshak cart tool. Defer these unless a real consumer needs a separately reviewed contract. Do not equalize tool counts or remove Rooshak checkout/payment capabilities.

Acceptance for this change requires the existing Production-disabled Docker guard, isolated public SDK discovery and transport denial with explicit opt-in, real protected OAuth/SDK on disposable PostgreSQL using temporary distinct certificates, and existing relevant CI. No local or live execution is implied by these authored checks; record exact-head PR CI separately.

## Open release gates and exclusions

| Gate | State / required evidence |
|---|---|
| Exact R-MCP-11 CI | Pending candidate + existing regressions, review failures before acceptance |
| Actual VPS / external production compose and proxy | Not inspected/changed; authorized staging ingress test for TLS, forwarded header trust, chunked/oversized requests, rate limit, timeout, auth challenge, SSE buffering and real origin |
| Existing shop database upgrade | Requires backup/restore rehearsal on current schema/history; live DB not accessed |
| Browser consent/checkout/callback | Real browser session, cookie/CSRF/origin/redirect and user flow still unverified in deployed staging |
| Financial provider | Existing sandbox-only adapter requires actual merchant sandbox connectivity and amount/currency/limits, provider inquiry for unknown authority, exact settlement and expiry/fulfillment integration. No production merchant enablement |
| Legacy REST ownership and mixed writers | Existing documented address/cart/order/item/payment authorization and mixed legacy price/stock/checkout concurrency findings require separate remediation and validation before real customer mutations. No claim of whole-site security |
| Production MCP activation | Code permits explicit operator opt-in after R-MCP-ALIGN-01; default remains blocked. Requires owner-approved release, operational acceptance and scoped configuration; no actual activation authorized |
| Analytics, sensitive admin writes, article replacement/media | Deliberate capability exclusions, not silently implemented; no telemetry source, approval/concurrency or compatible media/revision contract |

Review surviving tests, migrations, docs and fixtures as maintained regression assets. Recursive tracked tree audit found no TRX, build output, private-key files or temporary log artifacts. Existing seed SQL exists in backend and database directories; not removed because runtime Dockerfile copies backend seeds for the existing admin feature and the other directory is used by existing seed scripts. Do not run these during release. Python cache ignored; tests excluded from backend Docker context without deleting test source. Existing historical progress docs contain authored/pending entries; latest append-only evidence and this release document supersede historical status, not the underlying gates.

## Acceptance recommendation

When exact candidate CI is green, close the implementation roadmap as **code-level accepted / release candidate**, with the explicit exclusions and operational blockers above. It is ready for authorized isolated staging setup and Studio connection testing, not for unreviewed production activation. No further generic MCP development phase remains in the baseline; remaining work is owner-controlled operational acceptance and separately justified capability/remediation tasks.
