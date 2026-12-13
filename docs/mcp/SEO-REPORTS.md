# R-MCP-08 — SEO inventory and read-only reports

## Scope and evidence
PR #17 merged externally as ac614dd1c50fe1dd41eb21c1cf93d2ec613e8198. Its exact head f4d83890ee33e8b300ece1722d2fa9382c547e0b passed 49101017809 (real Studio cross-runtime), 49101017745, 49101017748, 49101017773. This gate adds no migration or separate data service. No production authorization.

Existing anonymous get_page_metadata (public visible paths and canonical overrides, not rendered page SEO) stays unchanged, as do the existing Next sitemap.xml, robots.txt and llms.txt. Public 14-tool inventory and Studio four-tool profile must stay unchanged. No new public fetch tool.

## Protected profile
Same resource /mcp/service, dedicated confidential client with admin.seo.read only. Grant that scope through existing operator provisioning CLI, enable ServiceIdentity/AgentInterface in permitted Development/Staging, mark the client in ServiceIdentity:WorkloadMcpClients and explicitly set SeoMcp:Enabled=true and SeoMcp:Clients:<client>=true. Default false. No mixed SEO/article token, no implicit articles.read requirement for SEO. Discovery and call both recheck explicit flags, current persisted grants, exact resource and token scope. No role claim elevation or customer/admin human JWT use. Keep the existing Studio client and credentials separate.

| Tool | Input | Result |
|---|---|---|
| get_admin_seo_inventory | staleDays 7–730 (90 default) | Aggregate counts: active/inactive blogs, active products/categories/brands, weak metadata (including inactive), stale active articles. No draft identifiers or content. |
| audit_article_metadata | take 1–30 | Published articles with existing metadata issues. |
| list_article_refresh_candidates | staleDays 7–730, take 1–30 | Published stale articles based on stored update/create age. |
| suggest_article_internal_links | blogId positive, take 1–20 | Published source only; existing service scoring and public-visible targets. No mutation. |

Envelope profile seo-ops-mcp-v1, status_code, payload; 422 invalid bounds, 404 missing/private article; denied tool hidden and invocation guarded. Counts reflect stored active flags (not traffic or guaranteed storefront visibility). Existing SEO inventory internally scans blog metadata; response bounded, query optimization remains a scale consideration. No raw HTML, draft details, user data, orders, financial data, credentials, admin settings or arbitrary URLs. The existing human SEO REST interface remains unchanged (including its existing health probe and draft link suggestions). The network health probe is deliberately not exposed via MCP, avoiding extra egress, internal URL disclosure and long-running probes.

## Analytics availability
No live visit/session/event/conversion or Search Console data service was found in the repository source inventory. The static Google PageSpeed report is not telemetry. Inventory result explicitly declares trafficAnalytics=not_supported; no fake zeros or invented reports. No get_admin_analytics_summary until an actual authorized source exists. No new analytics collector in this scope.

## Validation
Actual OpenIddict PostgreSQL + MCP SDK tests with actual SeoOpsService and synthetic EF InMemory shop rows: isolated scope and mixed token denial, exact frozen Studio discovery, all four report calls, private/deleted article exclusion, hidden product link exclusion, strict bounds, disabled/removed/revoked access, no remote health/network call or mutation. Existing cross-runtime CI still runs because security/hosting code changed. CI pending. Production deployment, live analytics and scale benchmarks not claimed.
