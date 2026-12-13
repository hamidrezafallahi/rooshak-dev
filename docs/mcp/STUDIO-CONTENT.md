# R-MCP-07 — Studio content integration
Status: application, transport and legacy fences authored; exact-head CI and real Node Studio cross-runtime acceptance pending. No production authorization.

## Contract alignment
Reviewed Rooshak master 16128afc1b39c7257a8aab269c8904d141a78caf; Luca master 8a210f992b4b5b56c865ad62f0a9866ca4cd1e9a; Studio master acca2e546cdae3c4d9c3a4c854fd51e38eb0fefa. Studio mcp-profile.ts/content-v2.ts/approval.ts still use the frozen four-tool content-article-mcp-v1 profile, content-article-v2 payload and content-approval-v2 RSA canonical message. Luca has opt-in extensions, but adding them to this profile would break Studio's exact discovery allowlist. No changes to Studio or Luca.

Rooshak Blog has separate Persian/English title, intro, content, conclusion, excerpt, metadata, unique slug, author, thumbnail and tag relations. Draft = inactive Blog; publish = active Blog. Use Blog.Create, SetActive and existing IBlogContentQualityService; strict HTML subset, no arbitrary URLs/attributes, no media/tags in v1. Missing optional English remains empty rather than generating an unapproved translation. No separate REST content API, no new Blog table. Public destination is exact configured HTTPS origin + /fa/blog/{slug} as used by the real Next.js route.

## Endpoint and scope
- /mcp/service with existing OpenIddict client_credentials and exact resource. Read: articles.read, draft: additional articles.draft.write, publish: additional articles.publish. Discovery and invocation use existing persisted scope checks, audience and allowlist. No admin/customer tools.
- With ContentIntegration:Enabled=false (default), previous service_identity_health probe remains. With true, only four standard profile tools, filtered by scope. Studio expects all four when signed authority configured; otherwise three with read+draft.
- content_health {} ; create_article_draft {request:{idempotency_key,input}} ; publish_article {request:{idempotency_key,article_id,input}} ; get_operation_status {request:{operation_key}}.
- Structured content envelope: profile, status_code, payload, client_id, resource; errors 403/404/409/422/503. Receipts match current Studio fields. A 404 or unknown outcome never authorizes blind resend. No automatic network/write retries.
- 1 MiB request cap on enabled protected article endpoint only; public/customer remain 32 KiB. Existing transport TLS host/origin/deadline and environment guard unchanged.

## State and approval
Migration 20261213090000_ArticleIntegrationLedger adds ArticleIntegrationLinks with unique BlogId, client/draft key, client/publish key, client/external ID/revision, client/approval ID; resource immutable per receipt, FK restrict. Blob and ledger in one PostgreSQL serializable transaction; author configured by operator (active content role). Source hash from Studio is bound with server normalized snapshot and immutable intent. Exact current stored snapshot, imported draft version, client/resource, destination, operation key, IDs, key ID, approver, policy and expiry signed with RSA PKCS#1 SHA256; no v1 signature or site-admin publication fallback. Reverify immediately before publication; one receipt, no re-publication by replay. Cross-database permission revocation and mutable operator config remain an in-flight boundary, not a distributed transaction.

Managed Blog edit, delete, activate and tag changes through existing handlers are denied regardless of content feature flag. Admin/SuperAdmin can deactivate an active managed article; no reactivation via legacy route. Ordinary blog management retained. Anonymous/customer list, ID and slug-list reads cannot opt into inactive drafts; authorized human content staff can review them. Immutable v1 does not support editing/replacing an imported article in place; revision lifecycle/media not part of Studio v1; use fresh intent and available slug or design separately approved replacement in a later extension. Do not remove ledger on rollback while managed articles exist.

## Staging configuration (no real values)
- ServiceIdentity:Enabled, AgentInterface:ServiceEnabled, exact ServiceIdentity:Issuer, existing dedicated identity DB/certificates, ServiceIdentity:WorkloadMcpClients:{client}=true.
- ContentIntegration:Enabled=true only after migration, with ContentIntegration:Authors:{client} set to actual active author.
- ContentIntegration:PublicBaseUrl is the actual HTTPS storefront origin (no path).
- ContentIntegration:PublishEnabled and ContentIntegration:DelegatedApprovalEnabled default false; enable only in isolated staging after review. ContentIntegration:ApprovalAuthorities:{client}:KeyId and :PublicKeyPem provisioned separately from OAuth secret. Server never receives private signing key. Studio authority binds same resource and public origin.
- Apply shop migration before deploying backend even when flag false, because legacy mutation guards query ledger. Backup and preserve ledger. Production flags still blocked by existing host guard. No real article published.

## Evidence and remaining gates
Synthetic relational test applies committed DDL on disposable PostgreSQL; checks draft+idempotency+foreign binding, ordinary public ID visibility, legacy mutation fences, real RSA wrong destination/audience/expiry/revision, disabled publication, success and replay receipt. Existing actual OAuth SDK test extended for read-only scoped content discovery. Tests authored, not yet run here. Verify exact CI; then 07D Studio Node connector on real isolated server with real identity and shop DB, scope/discovery, schema and envelope validation, negative and positive publication and operation status. No actual browser, live network, staging, deployment or cross-runtime claims.
