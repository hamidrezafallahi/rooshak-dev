# Rooshak MCP roadmap — 2026-12-12
One coordinated draft PR, feature/rooshak-mcp. Base 34e20f63f9cd21de4987ece83810c7644c408881. No production authorization. Status counts phases, not effort.
| Phase | Gate | Status |
|---|---|---|
| R-MCP-00 | Source inventory, handler/DTO and security review, Luca/Studio comparison | Initial inventory recorded; deeper checks outstanding |
| R-MCP-01 | SDK foundation, isolated tests, protocol discovery/call, limits, errors/audit | Initial SDK transport and wire acceptance passed (8 tests); bounded request cancellation and correlation added, pending CI; full ingress deferred to isolated runtime gate |
| R-MCP-02 | Public read projections, visibility, pagination and real calls | 02A catalog/content read tools authored; pending CI; 02B offer/pricing/availability/comparison and metadata pending |
| R-MCP-03 | Resource-bound OAuth, persisted grants, revocation, per-tool scopes | Planned |
| R-MCP-04 | Customer profile/addresses/orders/support ownership | Planned; ownership audit prerequisite |
| R-MCP-05 | Offer-aware cart, server pricing and optimistic concurrency | Planned |
| R-MCP-06 | Preview, human approval, checkout, payment handoff, receipt/reconciliation | Planned; transaction hardening prerequisite |
| R-MCP-07 | Frozen Studio profile, draft/revision/status/approval/assets | Planned; identity and publication perimeter prerequisite |
| R-MCP-08 | Public SEO and authorized read reports | Planned |
| R-MCP-09 | Individually justified advanced/admin capabilities | Planned; default deny |
| R-MCP-10 | Real clients, isolated PostgreSQL and cross-runtime wire | Planned |
| R-MCP-11 | Scoped acceptance, regression, documented release review | Planned |
Next: verify exact-head CI for R-MCP-02A, fix targeted failures only; R-MCP-02B review current price/discount eligibility and public supplier projection, implement offers/availability/comparison and metadata. Domain audits continue just-in-time before protected phases. Full-host TLS/proxy/chunked-body/protocol cancellation acceptance remains an isolated runtime gate, not implied by TestServer. Never merge/publish/deploy without owner approval.
