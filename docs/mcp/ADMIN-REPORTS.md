# R-MCP-09 — Advanced administrative capabilities (read-only baseline)

08 exact head 9916415d6ac5ec7888531c28c8679826635fdca8 passed all four checks 49102238983/49102238951/49102238896/49102238903. PR #18 remains open at development start. 09 branch is based on that verified head, not an unauthorized master merge. The dependent PR targets master for existing PR workflows; it includes 08 commits until #18 merges. Review/merge 18 first and refresh 09 before any merge decision.

## Capability inventory and explicit decisions
Existing legacy product/offer/discount queries use offset paging without stable ordering or return rich admin DTOs; offer detail can include supplier/user data, GetOpenOrdersQuery reads all orders/items/shipping addresses, GetOrderWithItemsQuery includes address and user ID. Reuse existing repositories and domain pricing via narrow bounded MediatR queries, not raw legacy DTOs, not duplicated business logic or a new database. No REST controller behavior changes.

| Scope | Tool | Data boundary |
|---|---|---|
| admin.catalog.read | list_admin_products | Nondeleted catalog with active/inactive flag, IDs/name/slug/category/brand; optional inactiveOnly; exclusive afterId, take 1–30 |
| admin.inventory.read | list_admin_low_stock | Nondeleted offer IDs/product IDs/variant/quantity/active flag; maxInventory 0–1000; no price or supplier data |
| admin.pricing.read | get_admin_offer_price | One nondeleted offer; stored base and actual domain GetFinalPrice / GetActiveDiscount; toman, observation time, no reservation or checkout quote |
| admin.discounts.read | list_admin_discounts | Product offer discount definitions, including inactive/expired; no coupon codes or user-specific discounts |
| admin.orders.read | get_admin_order_summary | Count of stored nondeleted orders grouped by current status, creation period 1–90 days; no order IDs, customer details, revenue, payments or tracking data |

Scope is independent (one exact scope per token), same /mcp/service audience, current stored grant plus existing workload allowlist and explicit AdminMcp:Enabled and AdminMcp:Clients:<client>:<scope>=true, default off. Separate dedicated operator-controlled clients recommended. Explicit provisioning of the relevant scope; do not broaden Studio clients. Existing SEO and Studio profiles unchanged. Both discovery and execution reauthorize. Entry is OR of live authorized profiles, not an authentication bypass. Envelope admin-read-mcp-v1, status_code, payload. Invalid bounds 422, missing price record 404. No migrations, credentials, egress, shell/SQL, unrestricted CRUD, bulk export or admin role impersonation.

## Mutations intentionally NOT supported
Do not expose catalog activation/deletion, inventory adjustment, base price/discount creation/update, order confirm/cancel/ship/deliver, refunds, payment verification or tracking updates. Existing human REST operations remain unchanged. Actual fulfillment/payment gates, shared legacy/managed writer concurrency, and independent human approval for exact requested state/actor/expiry/receipt are not validated for these operations. Human approval is mandatory before implementing any future sensitive write; no MCP write stub or approval bypass. Existing admin/order ownership remediation findings and release gates remain.

## Validation
New actual OAuth PostgreSQL + MCP SDK test, actual MediatR and repository projections against synthetic in-memory shop rows, no production data. Five single-scope inventories, mixed-token denial, separate frozen Studio four-tool discovery, cross-tool and publish denial, live disable/revocation, deterministic cursor and input limits, deleted/inactive distinction, actual domain price with inactive/deleted discount exclusion, date-bounded order aggregation, absence of supplier/customer information and no state change. Mandatory existing identity/backend and Studio cross-runtime regression CI. Exact-head results pending. No production authorization.
