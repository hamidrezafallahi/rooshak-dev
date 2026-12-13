# Rooshak MCP roadmap — 2026-12-12
One coordinated draft PR, feature/rooshak-mcp. Base 34e20f63f9cd21de4987ece83810c7644c408881. No production authorization. Status counts phases, not effort.
| Phase | Gate | Status |
|---|---|---|
| R-MCP-00 | Source inventory, handler/DTO and security review, Luca/Studio comparison | Initial inventory recorded; deeper checks outstanding |
| R-MCP-01 | SDK foundation, isolated tests, protocol discovery/call, limits, errors/audit | Initial SDK transport and wire acceptance passed (8 tests); bounded request cancellation and correlation added, pending CI; full ingress deferred to isolated runtime gate |
| R-MCP-02 | Public read projections, visibility, pagination and real calls | 02A and 02B CI accepted; 14 public tools |
| R-MCP-03A | Resource-bound workload OAuth, persisted grants, client lifecycle | Authored; CI and migration validation pending |
| R-MCP-03B | Customer PKCE, consent, persisted customer grants and ownership boundary | Next after 03A green |
| R-MCP-04 | Customer profile/addresses/orders/support ownership | Planned; ownership audit prerequisite |
| R-MCP-05 | Offer-aware cart, server pricing and optimistic concurrency | Planned |
| R-MCP-06 | Preview, human approval, checkout, payment handoff, receipt/reconciliation | Planned; transaction hardening prerequisite |
| R-MCP-07 | Frozen Studio profile, draft/revision/status/approval/assets | Planned; identity and publication perimeter prerequisite |
| R-MCP-08 | Public SEO and authorized read reports | Planned |
| R-MCP-09 | Individually justified advanced/admin capabilities | Planned; default deny |
| R-MCP-10 | Real clients, isolated PostgreSQL and cross-runtime wire | Planned |
| R-MCP-11 | Scoped acceptance, regression, documented release review | Planned |
Next: verify exact-head R-MCP-03A identity PostgreSQL CI and existing MCP regression, then 03B customer OAuth. PR #7 was already merged externally; continuation on a new draft PR from master a418769084145649dc53ffc915f173ae518448b4. No merge/deploy. Full ingress and transaction gates remain.

R-MCP-03A accepted: exact code HEAD ebb208016e424309a2b06f3513b55716d1a83b6f, all three CI green. PR #8 observed merged. R-MCP-03B authored; pending exact-head customer OAuth and public/legacy regression CI. Next after acceptance: R-MCP-04 customer operations.

03B accepted on ac7ee4fbece372ae880895014840e49fcd23564f (all three CI green), PR #9 observed merged. 04 scoped customer read tools and ownership projections authored, CI pending. Next: R-MCP-05 shopping cart once accepted. Existing legacy REST read ownership findings are separate release blockers; do not activate production MCP before review/remediation.

04 accepted at e30101c65781189a548532606feb47761316b264, three green CI; PR #10 observed merged. 05 implemented bounded cart reads, quote/coupon previews and controlled single-item mutations. Exact-head CI pending. Next R-MCP-06 checkout/transactions after 05 acceptance, first reconcile legacy price/ownership/checkout transaction rules. Production and legacy cross-path concurrency remain gated.

05 accepted at ebf948cb094f2566acf445366219664e785e1aed, all three CI green; PR #11 observed merged. 06 split into 06A checkout quote and explicit read consent, 06B independent human approval + atomic order/reservation, 06C payment initiation/reconciliation. 06A authored, exact CI pending. No new order/payment mutation in 06A.

06A accepted at 053c2fbcb117cc237b41f18623279a135aadd9aa, PR #12 observed merged. 06B1 shared atomic reservation/order creation for existing human checkout, no MCP write exposed, CI pending. 06B2 remains required: durable approval/receipt, grant-bound browser confirmation and expiry coordination; 06C payment attempt lifecycle. Do not mark 06B complete until 06B2 validated.

06B1 accepted at 0c7c116dc570dddf27ef6b535722027b3a10e230, PR #13 observed merged. 06B2 authored: independent signed browser decision, durable idempotency and receipt, reservation expiry, scoped prepare/status only; CI and staging pending. Next 06C payment attempt lifecycle and provider reconciliation; no real checkout activation before 06C and final legacy security/staging gates.

06B2 accepted at ec7159052b9c03241e3b15398dd4ba4d634410ec; PR #14 observed merged. 06C split: 06C1 durable managed payment state + strict Zarinpal adapter + synthetic relational/HTTP tests (authored; CI pending); 06C2 independent human payment handoff, callback, fresh-scope dispatch/verify orchestration and controlled reconciliation/activation. No new MCP payment tool or active payment endpoint in 06C1. Do not mark 06C complete before 06C2 and staging acceptance.

06C1 accepted at cf2b515f4019c9cdc5c745c178459092f26d8a5e; PR #15 merged. 06C2 implements independent human payment page, signed sandbox-only start/verify, safe callback, fresh-scope dispatch and known-authority reconciliation. CI pending. Next R-MCP-07 Studio content integration after green CI. Actual sandbox/production/browser acceptance and unresolved provider inquiry are release gates, not claimed complete.

06C2 verified exact-head CI and PR #16 merge. 07A contract alignment and 07B/C implementation authored (default-off protected four tools, ledger, v2 signed destination, legacy fences); CI pending. 07D isolated real Studio Node acceptance remains before closing 07 or starting 08. Financial release gates unchanged.

07A/B/C accepted at 5a217b336afdfe4a601646f266be7a41adae12e8 (three green CI). 07D cross-runtime gate authored, pending exact-head execution. Remain in 07 until mandatory real Node worker/TLS OAuth/MCP/PostgreSQL evidence passes. Next 08 after 07 acceptance, no production activation.

07 accepted: PR #17 merged externally as ac614dd1c50fe1dd41eb21c1cf93d2ec613e8198; exact head f4d83890ee33e8b300ece1722d2fa9382c547e0b all four green (including mandatory real Studio wire). 08 authored protected SEO reports, no live analytics source identified; public metadata unchanged. CI pending; next 09 after acceptance. No production activation.

08 accepted on 9916415d6ac5ec7888531c28c8679826635fdca8 (all four green); PR #18 remains unmerged. 09 authored dependent read-only admin profiles for catalog, inventory, pricing, discounts and aggregate orders, no mutations; CI pending. No production activation; next 10 after acceptance. Sensitive writes remain separately gated, not silently enabled.

09 accepted exact head 9cc94f2c698b5d11bf25a248e58f81b5615618d7, four green 49104950802/49104950737/49104950752/49104950768. #18 merged; #19 still draft at start. 10 authored dependent independent Python TLS JSON-RPC client in existing real Studio/PG CI, plus customer reconnect and admin denial regression and connection guide. Pending exact-head CI. Next 11 final acceptance/release readiness only after mandatory wire evidence. No production authorization.

10 accepted exact head c16b94c412691194fa34867e8a62760dba8ffbbe, all four green 49106168862/49106168849/49106168839/49106168854. 11 authored final readiness check, no-push real Docker candidate, migration/staging/rollback handoff and explicit release blockers. PR #20 remained open at start. Candidate CI pending; close the implementation roadmap only after exact-head success, not as production activation. See RELEASE-READINESS.md.
