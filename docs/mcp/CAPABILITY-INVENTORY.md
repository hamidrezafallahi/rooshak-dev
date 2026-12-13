# Initial capability inventory (source audit, not permission to expose)
Baseline 34e20f63f9cd21de4987ece83810c7644c408881. Recursive tree: 1479 paths. Controllers, key command/query DTOs and selected handlers inspected; not a line-by-line audit of every file. For names not directly verified, source family is a candidate; inspect exact signatures before implementation. All business tools below are planned, not registered.
| Proposed tool(s) | Existing application seam | Boundary / prerequisite |
|---|---|---|
| get_store_info | SiteContentQueries; initial constant pilot only | anonymous; no internal diagnostics |
| search_products | SearchProductsByNameQuery / GetAllProductsQuery; ProductQueryHandler | public safe projection, cap pagination |
| get_product_details | GetProductByIdQuery | explicit active/nondeleted gate; detail query starts with !IsDeleted |
| compare_products | same bounded details query + offer pricing | public, bounded IDs |
| list_categories, list_brands | CategoryQuery / BrandQuery and corresponding handlers | active/nondeleted, public DTO |
| get_product_specifications | GetProductSpecialsByIdQuery, ProductSpecificationQuery | public visibility |
| get_product_availability, list_product_offers | GetProductOffersByProductIdQuery; ProductOffers.GetFinalPrice, inventory | offer-level active/stock/price; no internal supplier data |
| list_public_offers | GetDiscountedProductsQuery, SpecialOfferQuery, ProductOfferDiscountQuery | active and date-valid |
| list_product_images | ProductImagesQuery | safe public URLs only |
| search_articles, get_article | GetBlogsQuery, GetBlogBySlugQuery; BlogQueryHandlers | active/nondeleted; never raw GetBlogByIdQuery or IncludeInactive |
| get_faq, list_shipping_methods, list_payment_methods | FaqQuery, ShippingMethodQuery, PaymentMethodQuery | public display fields only, no payment configuration |
| get_page_metadata, get_sitemap_info | SeoSettingQuery, Next app sitemap.xml/route.ts and robots.ts | public canonical fields only |
| get_my_profile, update_my_preferences | GetUserByIdQuery / UpdateUserProfileCommand, IdentityManagerCommands | customer.profile.read/write; dedicated safe projection and allowed fields; existing UsersController update restricted to staff |
| list_my_addresses, get_my_address, add/update/delete/set_default_address | GetUserAddressByUserQuery, GetUserAddressByIdQuery, Add/Update/Delete/SetDefaultUserAddressCommand | customer.addresses.read/write; owner from verified principal; address controller lacks declarative authorization on listed methods |
| list_my_orders, get_my_order, get_my_order_status | GetOrdersByUserIdQuery, GetOrderWithItemsQuery | customer.orders.read; ownership checks |
| get_my_cart | CartQuery, CardQueryHandler | customer.cart.read; server identity |
| add/update/remove_cart_item, clear_my_cart | AddOrUpdateCartItemCommand, DecreaseCartItemCommand, SyncCartCommand, ClearCartCommand | customer.cart.write; offer ID + product ID; revision/lock and confirmation for clear |
| validate_discount_code, preview_cart_total, calculate_shipping | DiscountCodeQuery, ProductOffers.GetFinalPrice, CheckoutCartCommand, ShippingMethodQuery | customer.cart.read; trusted server calculation, no checkout mutation |
| create_checkout_session, confirm_checkout, get_checkout_receipt | CheckoutCartCommand / OrderCommandHandler / OrderRepository | customer.checkout.write; explicit user confirmation, idempotency, exact preview and address ownership; current request accepts ShippingCost |
| request_payment, get_payment_status | RequestPaymentCommand, VerifyPaymentCommand, PaymentQueryHandlers, ZarinpalPaymentGateway | customer.payment scopes; secure website handoff; provider verification; no raw payment data |
| request_order_cancellation | CancelOrderCommand | customer.orders.cancel; ownership, allowed states, explicit human confirmation |
| request_return | no demonstrated dedicated return workflow | NOT SUPPORTED until confirmed |
| submit_product_review, customer_support | CommentCommands, RateCommands, ContactRequestCommands | dedicated ownership/eligibility and moderation; review exact handler signatures |
| content_health, discover_article_schema | Blog domain/quality service | articles.read; frozen Studio v1 only four named tools; schema extension separate |
| create_article_draft, update_article_draft, validate_article | CreateBlogCommand, UpdateBlogCommand, ValidateBlogContentCommand, BlogContentQualityService | articles.draft.write; private drafts, immutable revision, client-to-author binding; no caller AuthorId |
| publish_article, get_operation_status, get_owned_article_status, get_published_url | ActiveBlogCommand, BlogQueryHandlers | articles.publish/read; NEW durable linkage/ledger + independent signed exact revision/destination approval, reconciliation; guard existing activation path |
| list_allowed_article_tags, manage_article_assets | BlogTagCommand/Query, TagQuery, IUploaderService | separate opt-in article extension, explicit allowed tags, bounded media and private staging |
| get_admin_seo_inventory, audit_article_metadata, list_article_refresh_candidates, suggest_article_internal_links | ISeoOpsService via SeoOpsController (snapshot/meta-audit/refresh-candidates/internal-links) | explicit admin.seo.read; no raw credentials or unrelated private data |
| get_admin_analytics_summary | no analytics service proven in source inventory | NOT SUPPORTED until confirmed |
| update_seo_metadata | SeoSettingCommands, UpdateBlogCommand | separate narrowly scoped mutation; preview, approval if consequential |
| admin product/inventory/pricing/discount/order operations | ProductCommands, ProductOfferCommands, DiscountCommands, OrderCommands | default deny; individual justification, existing roles plus explicit scopes and approval |
| backup, seed, Excel bulk data, roles, password reset, unrestricted CRUD, shell/SQL/HTTP | existing admin APIs where applicable | EXCLUDED from MCP baseline |
## Evidence / blockers
- ProductOffers holds ProductId, SupplierId, BasePrice, Inventory, VariantName/Value. GetFinalPrice(now) and CanFulfill-style inventory logic must be audited for discount consistency with cart/checkout. Never let a model specify trusted price.
- CheckoutCartCommand has ShippingCost, DiscountAmount and DiscountCode; handler passes request.ShippingCost to repository, recomputes discounts. AddOrderItemCommand has UnitPrice; discount commands have CurrentUserId. These are review blockers, not proof of exploitation.
- Controllers Carts/Orders have broad [Authorize]; AddressController has commented authorization and relies on handler outcomes. Payments has several mutation routes with no visible method-level authorization. RequestPayment and VerifyPayment handlers do check order ownership. Audit all underlying handlers and REST call paths before enabling related tools.
- Blog create supports IsDraft and AI pipeline; handler sets inactive, uses unit-of-work transaction; ActiveBlogCommand changes active state. No durable external-revision approval ledger identified yet. Verify remaining paths and prevent legacy activation bypass.
- Existing CatalogApiKeyAuthenticationHandler reads ContentAutomation:ApiKey and maps a user principal. Not an OAuth workload or approval mechanism. Do not reuse as MCP identity.
- Full remaining inspection: repository filters, handler ownership/role checks, migrations/snapshot, full frontend action payloads, actual Studio connector HEAD and contract schemas, all CI triggers/proxy routing and isolated runtime. No real network payment or production tests.

02B implemented (CI pending): public offer availability and in-stock list use IProductOfferRepository and existing ProductOffers.GetFinalPrice with shared corrected active discount selection, public seller projection and explicit stored toman. Compare 2–5 public products, stock status only; price/spec tools separate. Public SEO metadata uses ISeoSettingRepository.ResolveAsync on supported visible public paths. No private supplier data or notes, remote fetch, mutation, or checkout promise. Remaining checkout/order consistency reviewed in R-MCP-05/06; protected identity in R-MCP-03. See TOOL-REFERENCE.md.

08 authored: four protected SEO report tools listed above now use existing ISeoOpsService, independent admin.seo.read scope and explicit client gate. No get_admin_analytics_summary (no live source), no network health tool or SEO mutation. Public metadata unchanged; exact-head CI pending.

09 authored: list_admin_products, list_admin_low_stock, get_admin_offer_price, list_admin_discounts, get_admin_order_summary. Existing repository projections/domain pricing, bounded and separate grants. Existing rich DTOs not exposed. Admin writes excluded until justified shared approval/concurrency and payment/fulfillment gates; no bulk export/PII. CI pending.
