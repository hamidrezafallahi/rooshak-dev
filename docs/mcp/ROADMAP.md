# Rooshak MCP roadmap — 2026-12-12
One coordinated draft PR, feature/rooshak-mcp. Base 34e20f63f9cd21de4987ece83810c7644c408881. No production authorization. Status counts phases, not effort.
| Phase | Gate | Status |
|---|---|---|
| R-MCP-00 | Source inventory, handler/DTO and security review, Luca/Studio comparison | Initial inventory recorded; deeper checks outstanding |
| R-MCP-01 | SDK foundation, isolated tests, protocol discovery/call, limits, errors/audit | Initial transport slice CI accepted (7 tests); R-MCP-01A SDK wire test authored, pending CI |
| R-MCP-02 | Public read projections, visibility, pagination and real calls | Planned; blocked on public projection review |
| R-MCP-03 | Resource-bound OAuth, persisted grants, revocation, per-tool scopes | Planned |
| R-MCP-04 | Customer profile/addresses/orders/support ownership | Planned; ownership audit prerequisite |
| R-MCP-05 | Offer-aware cart, server pricing and optimistic concurrency | Planned |
| R-MCP-06 | Preview, human approval, checkout, payment handoff, receipt/reconciliation | Planned; transaction hardening prerequisite |
| R-MCP-07 | Frozen Studio profile, draft/revision/status/approval/assets | Planned; identity and publication perimeter prerequisite |
| R-MCP-08 | Public SEO and authorized read reports | Planned |
| R-MCP-09 | Individually justified advanced/admin capabilities | Planned; default deny |
| R-MCP-10 | Real clients, isolated PostgreSQL and cross-runtime wire | Planned |
| R-MCP-11 | Scoped acceptance, regression, documented release review | Planned |
Next R-MCP-01A: verify exact-head CI for authored SDK list/call test, complete remaining targeted R-MCP-00 inspection; add server-side cancellation/timeout, protocol error and trusted host/forwarded-header tests before R-MCP-02. Do not advance on red CI. Never merge/publish/deploy without owner approval.
