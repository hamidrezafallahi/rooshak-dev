using Application.Capabilities.Customer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using OnlineShop.Domain.Interfaces;
using Npgsql;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.ValueObjects;
using OnlineShop.Infrastructure.Persistence;
using OnlineShop.Infrastructure.Persistence.Repositories;
using OnlineShop.Infrastructure.Repositories;
using Domain.Entities;
using Infrastructure.Repository;
using System.Text.Json;
using System.Net;
using System.Text;
using Infrastructure.Services.payment;
using Xunit;

namespace Application.Tests;

public sealed class CustomerCartTests
{
    [Fact]
    public async Task PostgreSQL_cart_revision_ownership_price_and_concurrent_writes()
    {
        // Match the existing shop's AddInfrastructure configuration before any Npgsql use.
        // CI runs this test in its own testhost: Npgsql caches timestamp behavior process-wide.
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
        var connection = Environment.GetEnvironmentVariable("ROOSHAK_CART_TEST_CONNECTION")
            ?? throw new InvalidOperationException("Run the isolated cart CI database.");
        var parsed = new NpgsqlConnectionStringBuilder(connection);
        Assert.Contains(parsed.Host, new[] { "127.0.0.1", "localhost" });
        Assert.Equal("rooshak_cart_ci", parsed.Database);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options;
        int firstId, secondId, offerId, hiddenOfferId, addressId, foreignAddressId, inactiveAddressId, shippingId, inactiveShippingId, paymentId, inactivePaymentId;
        await using (var db = new AppDbContext(options))
        {
            // Dedicated disposable shop database; never use the identity or production database.
            await db.Database.EnsureCreatedAsync();
            // Exercise the actual new migration DDL against an existing disposable shop schema.
            // EnsureCreated created this one new table; remove only it, then apply its committed Up operations.
            await using (var ddl = await db.Database.BeginTransactionAsync())
            {
                await db.Database.ExecuteSqlRawAsync("DROP TABLE \"CheckoutOperations\"");
                var migration = new global::Infrastructure.Migrations.CustomerCheckoutOperations();
                var reviewSql = db.GetService<IMigrator>().GenerateScript("20261117081855_ProductImageOriginalUrl",
                    "20261213080000_ManagedCheckoutPayment", MigrationsSqlGenerationOptions.Idempotent);
                Assert.Contains("CREATE TABLE", reviewSql, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("CheckoutOperations", reviewSql);
                var sqlPath = Environment.GetEnvironmentVariable("ROOSHAK_CHECKOUT_MIGRATION_SQL_PATH");
                if (!string.IsNullOrWhiteSpace(sqlPath)) await File.WriteAllTextAsync(sqlPath, reviewSql);
                var commands = db.GetService<IMigrationsSqlGenerator>().Generate(migration.UpOperations, db.Model);
                foreach (var command in commands) await db.Database.ExecuteSqlRawAsync(command.CommandText);
                var paymentMigration = new global::Infrastructure.Migrations.ManagedCheckoutPayment();
                foreach (var command in db.GetService<IMigrationsSqlGenerator>().Generate(paymentMigration.UpOperations, db.Model))
                    await db.Database.ExecuteSqlRawAsync(command.CommandText);
                await ddl.CommitAsync();
            }
            var suffix = Guid.NewGuid().ToString("N");
            User Make(string label)
            {
                var user = User.Create(label + suffix, label + suffix + "@example.test", "09000000008", "");
                user.ChangePassword("fixture-only", 1);
                return user;
            }
            var first = Make("cart-first");
            var secondCustomer = Make("cart-second");
            db.Users.AddRange(first, secondCustomer);
            await db.SaveChangesAsync();
            firstId = first.Id; secondId = secondCustomer.Id;
            var ownAddress = UserAddress.Create(firstId, "quote-own", "09000000008", "city", "state", "1234567890", "never-return-address-pii", firstId);
            var foreignAddress = UserAddress.Create(secondId, "quote-foreign", "09000000008", "city", "state", "1234567890", "foreign-street", secondId);
            var inactiveAddress = UserAddress.Create(firstId, "quote-inactive", "09000000008", "city", "state", "1234567890", "inactive-street", firstId);
            inactiveAddress.SetActive(false, firstId);
            db.Addresses.AddRange(ownAddress, foreignAddress, inactiveAddress);
            var shippingMethod = ShippingMethod.Create("quote-shipping", "", 2, 50m, false, firstId);
            var inactiveShipping = ShippingMethod.Create("inactive-shipping", "", 2, 1m, false, firstId);
            inactiveShipping.SetActive(false, firstId);
            db.ShippingMethods.AddRange(shippingMethod, inactiveShipping);
            var paymentMethod = PaymentMethod.Create("quote-payment", "fixture", true, "never-return-gateway-config", 1, firstId);
            var inactivePayment = PaymentMethod.Create("inactive-payment", "fixture-inactive", false, null, 2, firstId);
            inactivePayment.Deactivate(firstId);
            db.PaymentMethod.AddRange(paymentMethod, inactivePayment);
            await db.SaveChangesAsync();
            addressId = ownAddress.Id; foreignAddressId = foreignAddress.Id; inactiveAddressId = inactiveAddress.Id;
            shippingId = shippingMethod.Id; inactiveShippingId = inactiveShipping.Id;
            paymentId = paymentMethod.Id; inactivePaymentId = inactivePayment.Id;
            var category = Category.Create("cart-cat-" + suffix, "", "cart-cat-" + suffix, "", false, true, null, firstId);
            var brand = Brand.Create("cart-brand-" + suffix, "", firstId);
            db.Categories.Add(category); db.Brands.Add(brand);
            await db.SaveChangesAsync();
            var product = Product.Create("cart-product-" + suffix, "", category.Id, brand.Id,
                new ProductDimensions(null, null, null, null), firstId);
            db.Products.Add(product);
            await db.SaveChangesAsync();
            var offer = ProductOffers.Create(product.Id, secondId, 1000m, 10, firstId, "size", "small");
            var hidden = ProductOffers.Create(product.Id, secondId, 100m, 10, firstId, "size", "large");
            hidden.SetActive(false, firstId);
            db.ProductOffers.AddRange(offer, hidden);
            var now = DateTime.UtcNow;
            var discount = Discount.Create("cart-discount", 10m, true, now.AddDays(-1), now.AddDays(1), 1, firstId);
            var inactive = Discount.Create("cart-inactive-discount", 99m, true, now.AddDays(-1), now.AddDays(1), 9, firstId);
            inactive.SetActive(false, firstId);
            db.Discounts.AddRange(discount, inactive);
            db.DiscountCode.AddRange(
                DiscountCode.Create("OWN-" + suffix, 10m, true, now.AddDays(-1), now.AddDays(1), firstId, 5, firstId),
                DiscountCode.Create("OTHER-" + suffix, 20m, true, now.AddDays(-1), now.AddDays(1), secondId, 5, firstId));
            await db.SaveChangesAsync();
            db.Set<ProductOfferDiscount>().AddRange(ProductOfferDiscount.Create(offer.Id, discount.Id, firstId),
                ProductOfferDiscount.Create(offer.Id, inactive.Id, firstId));
            await db.SaveChangesAsync();
            offerId = offer.Id; hiddenOfferId = hidden.Id;
        }
        CustomerCartHandler Handler(AppDbContext db) => new(new UserRepository(db), new CartRepository(db),
            new CartItemRepository(db), new ProductOfferRepository(db), new DiscountCodeRepository(db), new CustomerCartTransaction(db));
        async Task<CartResult> Read(int actor, string? code = null)
        {
            await using var db = new AppDbContext(options);
            return await Handler(db).Handle(new ReadMyCart(actor, code), CancellationToken.None);
        }
        async Task<CartResult> Change(int actor, string revision, CartChange op, int id, int quantity = 0)
        {
            await using var db = new AppDbContext(options);
            return await Handler(db).Handle(new ChangeMyCart(actor, revision, op, id, quantity), CancellationToken.None);
        }
        var empty = (await Read(firstId)).Cart!;
        Assert.Empty(empty.Items);
        Assert.False(empty.Valid);
        Assert.True(empty.Editable);
        Assert.NotEqual(empty.Revision, (await Read(secondId)).Cart!.Revision);
        Assert.Equal("offer_unavailable", (await Change(firstId, empty.Revision, CartChange.Add, hiddenOfferId, 1)).Error);
        Assert.Equal("quantity_unavailable", (await Change(firstId, empty.Revision, CartChange.Add, offerId, 11)).Error);
        Assert.Equal("invalid_request", (await Change(firstId, empty.Revision, CartChange.Add, offerId, 0)).Error);
        var added = await Change(firstId, empty.Revision, CartChange.Add, offerId, 2);
        Assert.Null(added.Error);
        var line = Assert.Single(added.Cart!.Items);
        Assert.Equal(2, line.Quantity);
        Assert.Equal(900m, line.UnitPrice);
        Assert.Equal(2000m, added.Cart.MerchandiseSubtotal);
        Assert.Equal(1800m, added.Cart.EstimatedMerchandiseTotal);
        Assert.Equal("toman", added.Cart.PriceUnit);
        Assert.Equal(added.Cart.Revision, (await Read(firstId)).Cart!.Revision);
        Assert.Equal("cart_conflict", (await Change(firstId, empty.Revision, CartChange.Add, offerId, 2)).Error);
        var second = (await Read(secondId)).Cart!;
        Assert.Equal("not_found", (await Change(secondId, second.Revision, CartChange.Remove, line.Id)).Error);
        Assert.Empty((await Read(secondId)).Cart!.Items);
        string ownCode, otherCode;
        await using (var db = new AppDbContext(options))
        {
            ownCode = await db.DiscountCode.Where(x => x.UserId == firstId).Select(x => x.Code).SingleAsync();
            otherCode = await db.DiscountCode.Where(x => x.UserId == secondId).Select(x => x.Code).SingleAsync();
        }
        var coupon = await Read(firstId, ownCode.ToLowerInvariant());
        Assert.True(coupon.CouponValid == true);
        Assert.Equal(180m, coupon.CouponDiscount);
        Assert.Equal(1620m, coupon.EstimatedAfterCoupon);
        Assert.False((await Read(firstId, otherCode)).CouponValid == true);
        Assert.False((await Read(firstId, "NONEXISTENT")).CouponValid == true);

        // Checkout preview runs against the same actual PostgreSQL cart snapshot, with no writes.
        CustomerCheckoutHandler Checkout(AppDbContext db) => new(Handler(db), new CustomerCartTransaction(db),
            new UserRepository(db), new UserAddressRepository(db), new ShippingMethodRepository(db), new PaymentMethodRepository(db), PaymentProviderResolverTests.FixtureResolver());
        async Task<CheckoutQuoteResult> Quote(string revision, int address, int shipping, int payment, string? code = null, int? actor = null)
        {
            await using var db = new AppDbContext(options);
            return await Checkout(db).Handle(new PreviewMyCheckout(actor ?? firstId, revision, address, shipping, payment, code), CancellationToken.None);
        }
        var quoteResult = await Quote(added.Cart.Revision, addressId, shippingId, paymentId, ownCode);
        Assert.Null(quoteResult.Error);
        var quote = Assert.IsType<CheckoutQuote>(quoteResult.Quote);
        Assert.Equal(2000m, quote.MerchandiseSubtotal);
        Assert.Equal(200m, quote.ProductDiscount);
        Assert.Equal(180m, quote.CouponDiscount);
        Assert.Equal(50m, quote.ShippingCost);
        Assert.Equal(1670m, quote.FinalPrice);
        Assert.Equal("toman", quote.PriceUnit);
        Assert.True(quote.RequiresCustomerConfirmation);
        Assert.Equal(64, quote.QuoteRevision.Length);
        Assert.Equal(quote.QuoteRevision, (await Quote(added.Cart.Revision, addressId, shippingId, paymentId, ownCode)).Quote!.QuoteRevision);
        Assert.DoesNotContain("never-return-address-pii", JsonSerializer.Serialize(quoteResult));
        Assert.DoesNotContain("never-return-gateway-config", JsonSerializer.Serialize(quoteResult));
        Assert.DoesNotContain(ownCode, JsonSerializer.Serialize(quoteResult));
        Assert.Equal("cart_conflict", (await Quote(empty.Revision, addressId, shippingId, paymentId)).Error);
        Assert.Equal("address_unavailable", (await Quote(added.Cart.Revision, foreignAddressId, shippingId, paymentId)).Error);
        Assert.Equal("address_unavailable", (await Quote(added.Cart.Revision, inactiveAddressId, shippingId, paymentId)).Error);
        Assert.Equal("shipping_unavailable", (await Quote(added.Cart.Revision, addressId, inactiveShippingId, paymentId)).Error);
        Assert.Equal("payment_unavailable", (await Quote(added.Cart.Revision, addressId, shippingId, inactivePaymentId)).Error);
        Assert.Equal("coupon_unavailable", (await Quote(added.Cart.Revision, addressId, shippingId, paymentId, otherCode)).Error);
        Assert.Equal("cart_invalid", (await Quote(second.Revision, foreignAddressId, shippingId, paymentId, actor: secondId)).Error);
        await using (var db = new AppDbContext(options))
        {
            var methods = await Checkout(db).Handle(new ListCheckoutPaymentMethods(firstId), CancellationToken.None);
            Assert.Null(methods.Error);
            Assert.Contains(methods.Items, m => m.Id == paymentId && m.IsOnline);
            Assert.DoesNotContain(methods.Items, m => m.Id == inactivePaymentId);
            Assert.DoesNotContain("never-return-gateway-config", JsonSerializer.Serialize(methods));
            var selectedShipping = await db.ShippingMethods.SingleAsync(s => s.Id == shippingId);
            selectedShipping.Update(null, null, null, 60m, null, firstId);
            await db.SaveChangesAsync();
        }
        var changedQuote = (await Quote(added.Cart.Revision, addressId, shippingId, paymentId, ownCode)).Quote!;
        Assert.Equal(1680m, changedQuote.FinalPrice);
        Assert.NotEqual(quote.QuoteRevision, changedQuote.QuoteRevision);
        Assert.Equal(added.Cart.Revision, (await Read(firstId)).Cart!.Revision);

        // Independent contexts, same expected revision: at most one committed write.
        var concurrent = await Task.WhenAll(
            Change(firstId, added.Cart.Revision, CartChange.SetQuantity, line.Id, 3),
            Change(firstId, added.Cart.Revision, CartChange.SetQuantity, line.Id, 4));
        Assert.Single(concurrent.Where(x => x.Error == null));
        Assert.Single(concurrent.Where(x => x.Error == "cart_conflict"));
        var latest = (await Read(firstId)).Cart!;
        Assert.Contains(Assert.Single(latest.Items).Quantity, new[] { 3, 4 });
        var removed = await Change(firstId, latest.Revision, CartChange.Remove, line.Id);
        Assert.Null(removed.Error);
        Assert.Empty(removed.Cart!.Items);
        Assert.Equal("cart_conflict", (await Change(firstId, latest.Revision, CartChange.Remove, line.Id)).Error);
        await using (var db = new AppDbContext(options))
        {
            Assert.Equal(10, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.All(await db.DiscountCode.Where(c => c.UserId == firstId || c.UserId == secondId).ToListAsync(), x => Assert.Equal(0, x.UsedCount));
            Assert.False(await db.Orders.AnyAsync(o => o.UserId == firstId || o.UserId == secondId));
            Assert.False(await db.Set<Payment>().AnyAsync(p => p.Order.UserId == firstId || p.Order.UserId == secondId));
        }

        // Shared human checkout now uses the same server-calculated quote, with atomic order/reservation.
        // Synthetic database only; no background job or gateway is called here.
        CustomerOrderCreation OrderCreation(AppDbContext db) => new(Checkout(db), new CustomerCartTransaction(db),
            new CartRepository(db), new CartItemRepository(db), new ProductOfferRepository(db),
            new DiscountCodeRepository(db), new OrderRepository(db));
        async Task<OrderCreationResult> Place(int actor, int address, string? code = null)
        {
            await using var db = new AppDbContext(options);
            return await OrderCreation(db).CreateFromHumanStorefront(actor, address, shippingId, paymentId, code, CancellationToken.None);
        }
        var freshCart = await Change(firstId, removed.Cart.Revision, CartChange.Add, offerId, 2);
        Assert.Null(freshCart.Error);
        Assert.Equal("address_unavailable", (await Place(firstId, foreignAddressId, ownCode)).Error);
        Assert.Equal("coupon_unavailable", (await Place(firstId, addressId, otherCode)).Error);
        await using (var db = new AppDbContext(options))
        {
            Assert.Equal(10, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Equal(0, (await db.DiscountCode.SingleAsync(c => c.Code == ownCode)).UsedCount);
            Assert.False(await db.Orders.AnyAsync(o => o.UserId == firstId));
        }
        // Repeat submission from same cart: one order, one reservation and one redemption.
        var duplicateOrders = await Task.WhenAll(Place(firstId, addressId, ownCode), Place(firstId, addressId, ownCode));
        var acceptedOrder = Assert.Single(duplicateOrders.Where(x => x.Error == null));
        Assert.Contains(Assert.Single(duplicateOrders.Where(x => x.Error != null)).Error, new[] { "checkout_conflict", "cart_invalid" });
        Assert.NotNull(acceptedOrder.OrderId);
        await using (var db = new AppDbContext(options))
        {
            var storedOrder = await db.Orders.Include(o => o.Items).SingleAsync(o => o.UserId == firstId);
            Assert.Equal(acceptedOrder.OrderId, storedOrder.Id);
            Assert.Equal(2000m, storedOrder.TotalPrice);
            Assert.Equal(60m, storedOrder.ShippingCost);
            Assert.Equal(380m, storedOrder.DiscountAmount);
            Assert.Equal(1680m, storedOrder.FinalPrice);
            Assert.Equal(addressId, storedOrder.ShippingAddressId);
            Assert.Equal(2, Assert.Single(storedOrder.Items).Quantity);
            Assert.Equal(8, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Equal(1, (await db.DiscountCode.SingleAsync(c => c.Code == ownCode)).UsedCount);
        }
        Assert.Empty((await Read(firstId)).Cart!.Items);
        // Two different customers may each hold five in cart, but only one may reserve from eight remaining.
        Assert.Null((await Change(firstId, (await Read(firstId)).Cart!.Revision, CartChange.Add, offerId, 5)).Error);
        Assert.Null((await Change(secondId, (await Read(secondId)).Cart!.Revision, CartChange.Add, offerId, 5)).Error);
        var competingOrders = await Task.WhenAll(Place(firstId, addressId), Place(secondId, foreignAddressId));
        Assert.Single(competingOrders.Where(x => x.Error == null));
        Assert.Contains(Assert.Single(competingOrders.Where(x => x.Error != null)).Error, new[] { "checkout_conflict", "cart_invalid" });
        await using (var db = new AppDbContext(options))
        {
            Assert.Equal(3, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Equal(2, await db.Orders.CountAsync(o => o.UserId == firstId || o.UserId == secondId));
            Assert.Equal(1, (await db.DiscountCode.SingleAsync(c => c.Code == ownCode)).UsedCount);
            Assert.False(await db.Set<Payment>().AnyAsync(p => p.Order.UserId == firstId || p.Order.UserId == secondId));
        }
        // Force a failed transaction AFTER SaveChanges to ensure it is actually rolled back.
        await using (var db = new AppDbContext(options))
        {
            var rolledBack = await new CustomerCartTransaction(db).CreateOrderAsync(async ct =>
            {
                var trackedOffer = await db.ProductOffers.SingleAsync(o => o.Id == offerId, ct);
                trackedOffer.DecreaseInventory(1, firstId);
                await db.SaveChangesAsync(ct);
                return new OrderCreationResult("synthetic_failure", null);
            }, CancellationToken.None);
            Assert.Equal("synthetic_failure", rolledBack.Error);
        }
        await using (var db = new AppDbContext(options))
            Assert.Equal(3, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);

        // Independent customer decision and durable operation replay (real PostgreSQL, synthetic data).
        var remainingCart = (await Read(firstId)).Cart!;
        foreach (var remainingLine in remainingCart.Items)
        {
            var cleared = await Change(firstId, remainingCart.Revision, CartChange.Remove, remainingLine.Id);
            Assert.Null(cleared.Error);
            remainingCart = cleared.Cart!;
        }
        var approvalCart = (await Change(firstId, remainingCart.Revision, CartChange.Add, offerId, 1)).Cart!;
        var approvalQuote = (await Quote(approvalCart.Revision, addressId, shippingId, paymentId, ownCode)).Quote!;
        Assert.Equal(870m, approvalQuote.FinalPrice);
        var binding = new CheckoutBinding(firstId, "customer-client-test", "grant-fixture", "https://shop.example.test/mcp/customer");
        CustomerCheckoutApproval Approval(AppDbContext db) => new(Checkout(db), OrderCreation(db), new CustomerCartTransaction(db),
            new CheckoutOperationRepository(db), new DiscountCodeRepository(db), new UserRepository(db), new UserAddressRepository(db));
        async Task<CheckoutOperationResult> Prepare(PrepareCheckoutRequest request, CheckoutBinding? actor = null)
        {
            await using var db = new AppDbContext(options);
            return await Approval(db).Prepare(actor ?? binding, request, CancellationToken.None);
        }
        async Task<CheckoutOperationResult> Status(Guid operationId, CheckoutBinding? actor = null)
        {
            await using var db = new AppDbContext(options);
            return await Approval(db).Status(actor ?? binding, operationId, CancellationToken.None);
        }
        async Task<CheckoutOperationResult> Decide(Guid operationId, string revision, bool approve,
            int? actor = null, Func<CheckoutBinding, CancellationToken, Task<bool>>? live = null)
        {
            await using var db = new AppDbContext(options);
            return await Approval(db).Decide(actor ?? firstId, operationId, revision, approve,
                live ?? ((b, _) => Task.FromResult(b == binding)), CancellationToken.None);
        }
        var approvalRequest = new PrepareCheckoutRequest(Guid.NewGuid(), approvalCart.Revision, approvalQuote.QuoteRevision,
            addressId, shippingId, paymentId, ownCode);
        var prepared = await Prepare(approvalRequest);
        Assert.Null(prepared.Error);
        var pendingReceipt = Assert.IsType<CheckoutReceipt>(prepared.Receipt);
        Assert.Equal("pending", pendingReceipt.State);
        Assert.Null(pendingReceipt.OrderId);
        Assert.Equal(pendingReceipt, (await Prepare(approvalRequest)).Receipt);
        Assert.Equal("idempotency_conflict", (await Prepare(approvalRequest with { ShippingAddressId = foreignAddressId })).Error);
        Assert.Equal("idempotency_conflict", (await Prepare(approvalRequest, binding with { GrantId = "other-grant" })).Error);
        Assert.Equal("not_found", (await Status(pendingReceipt.OperationId, binding with { CustomerId = secondId })).Error);
        Assert.Equal("not_found", (await Status(pendingReceipt.OperationId, binding with { ClientId = "customer-client-other" })).Error);
        Assert.Equal("not_found", (await Status(pendingReceipt.OperationId, binding with { GrantId = "other-grant" })).Error);
        Assert.Equal("not_found", (await Decide(pendingReceipt.OperationId, pendingReceipt.QuoteRevision, true, secondId)).Error);
        Assert.Equal("quote_conflict", (await Decide(pendingReceipt.OperationId, new string('a',64), true)).Error);
        await using (var db = new AppDbContext(options))
        {
            var review = await Approval(db).Review(firstId, pendingReceipt.OperationId, (b, _) => Task.FromResult(b == binding), CancellationToken.None);
            Assert.Null(review.Error);
            Assert.Equal("never-return-address-pii", review.Review!.FullAddress);
            Assert.Equal(3, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Equal(1, (await db.DiscountCode.SingleAsync(c => c.Code == ownCode)).UsedCount);
            Assert.Equal(2, await db.Orders.CountAsync(o => o.UserId == firstId || o.UserId == secondId));
            var storedOperation = await db.Set<CheckoutOperation>().SingleAsync(o => o.Id == pendingReceipt.OperationId);
            Assert.DoesNotContain(ownCode, storedOperation.QuoteJson);
            Assert.DoesNotContain("never-return-address-pii", storedOperation.QuoteJson);
        }
        Assert.Equal("denied", (await Decide(pendingReceipt.OperationId, pendingReceipt.QuoteRevision, false)).Receipt!.State);
        Assert.Equal("decision_conflict", (await Decide(pendingReceipt.OperationId, pendingReceipt.QuoteRevision, true)).Error);

        var staleRequest = approvalRequest with { IdempotencyKey = Guid.NewGuid() };
        var staleReceipt = (await Prepare(staleRequest)).Receipt!;
        await using (var db = new AppDbContext(options))
        {
            var methodToChange = await db.ShippingMethods.SingleAsync(s => s.Id == shippingId);
            methodToChange.Update(null, null, null, 61m, null, firstId);
            await db.SaveChangesAsync();
        }
        Assert.Equal("quote_conflict", (await Decide(staleReceipt.OperationId, staleReceipt.QuoteRevision, true)).Error);
        var freshQuote = (await Quote(approvalCart.Revision, addressId, shippingId, paymentId, ownCode)).Quote!;
        var commitRequest = approvalRequest with { IdempotencyKey = Guid.NewGuid(), ExpectedQuoteRevision = freshQuote.QuoteRevision };
        var ready = (await Prepare(commitRequest)).Receipt!;
        Assert.Equal("forbidden", (await Decide(ready.OperationId, ready.QuoteRevision, true, live: (_, _) => Task.FromResult(false))).Error);
        int grantChecks = 0;
        Assert.Equal("forbidden", (await Decide(ready.OperationId, ready.QuoteRevision, true, live: (_, _) => Task.FromResult(++grantChecks == 1))).Error);
        Assert.Equal(2, grantChecks);
        // The second grant check ran after order SaveChanges; rollback must remove the entire provisional order.
        await using (var db = new AppDbContext(options))
        {
            Assert.Equal(3, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Equal(1, (await db.DiscountCode.SingleAsync(c => c.Code == ownCode)).UsedCount);
            Assert.Equal(2, await db.Orders.CountAsync(o => o.UserId == firstId || o.UserId == secondId));
        }
        var decisions = await Task.WhenAll(Decide(ready.OperationId, ready.QuoteRevision, true), Decide(ready.OperationId, ready.QuoteRevision, true));
        Assert.Contains(decisions, x => x.Error == null);
        Assert.All(decisions, x => Assert.True(x.Error == null || x.Error == "checkout_conflict"));
        var committedReceipt = (await Status(ready.OperationId)).Receipt!;
        Assert.Equal("committed", committedReceipt.State);
        Assert.NotNull(committedReceipt.OrderId);
        Assert.Equal(871m, committedReceipt.FinalPrice);
        Assert.Equal(committedReceipt, (await Prepare(commitRequest)).Receipt);
        Assert.Equal(committedReceipt, (await Decide(ready.OperationId, ready.QuoteRevision, true)).Receipt);
        Assert.Equal("decision_conflict", (await Decide(ready.OperationId, ready.QuoteRevision, false)).Error);
        await using (var db = new AppDbContext(options))
        {
            Assert.Equal(2, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Equal(2, (await db.DiscountCode.SingleAsync(c => c.Code == ownCode)).UsedCount);
            Assert.Equal(3, await db.Orders.CountAsync(o => o.UserId == firstId || o.UserId == secondId));
            Assert.False(await new OrderRepository(db).DeleteOrderByUserIdAsJobAsync(committedReceipt.OrderId!.Value, firstId));
        }
        // Expiry is durable, exactly once, and uses the same transaction as reservation release.
        async Task<string> Expire(long when)
        {
            await using var db = new AppDbContext(options);
            return await new CheckoutReservationExpiry(db, new CustomerCartTransaction(db)).Release(ready.OperationId, when, CancellationToken.None);
        }
        Assert.Equal("not_due", await Expire(committedReceipt.ReservationExpiresUnix!.Value - 1));
        var expiryResults = await Task.WhenAll(Expire(committedReceipt.ReservationExpiresUnix.Value), Expire(committedReceipt.ReservationExpiresUnix.Value));
        Assert.Single(expiryResults.Where(x => x == "reservation_expired"));
        Assert.All(expiryResults, x => Assert.Contains(x, new[] { "reservation_expired", "checkout_conflict", "not_due" }));
        Assert.Equal("not_due", await Expire(committedReceipt.ReservationExpiresUnix.Value + 1));
        Assert.Equal("reservation_expired", (await Status(ready.OperationId)).Receipt!.State);
        await using (var db = new AppDbContext(options))
        {
            Assert.Equal(3, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Equal(1, (await db.DiscountCode.SingleAsync(c => c.Code == ownCode)).UsedCount);
            var expiredOrder = await db.Orders.SingleAsync(o => o.Id == committedReceipt.OrderId);
            Assert.Equal(OnlineShop.Domain.Enums.OrderStatus.Cancelled, expiredOrder.Status);
            Assert.False(await db.Set<Payment>().AnyAsync(p => p.Order.UserId == firstId || p.Order.UserId == secondId));
        }
        // A synthetic payment row stands for an uncertain external result: expiry must not release stock.
        var uncertainCart = (await Change(firstId, (await Read(firstId)).Cart!.Revision, CartChange.Add, offerId, 1)).Cart!;
        var uncertainQuote = (await Quote(uncertainCart.Revision, addressId, shippingId, paymentId)).Quote!;
        var uncertainRequest = new PrepareCheckoutRequest(Guid.NewGuid(), uncertainCart.Revision, uncertainQuote.QuoteRevision,
            addressId, shippingId, paymentId);
        var uncertainPending = (await Prepare(uncertainRequest)).Receipt!;
        var uncertainReceipt = (await Decide(uncertainPending.OperationId, uncertainPending.QuoteRevision, true)).Receipt!;
        await using (var db = new AppDbContext(options))
        {
            // Direct fixture insert only; no payment handler/gateway/network call.
            db.Set<Payment>().Add(Payment.Create(uncertainReceipt.OrderId!.Value, uncertainReceipt.FinalPrice, paymentId, firstId));
            await db.SaveChangesAsync();
        }
        await using (var db = new AppDbContext(options))
            Assert.Equal("reconcile_required", await new CheckoutReservationExpiry(db, new CustomerCartTransaction(db))
                .Release(uncertainReceipt.OperationId, uncertainReceipt.ReservationExpiresUnix!.Value, CancellationToken.None));
        Assert.Equal("reconcile_required", (await Status(uncertainReceipt.OperationId)).Receipt!.State);
        await using (var db = new AppDbContext(options))
        {
            Assert.Equal(2, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Equal(OnlineShop.Domain.Enums.OrderStatus.Pending, (await db.Orders.SingleAsync(o => o.Id == uncertainReceipt.OrderId)).Status);
        }

        // Managed payment core: exact IRR conversion and no gateway/network call.
        Assert.True(ManagedPaymentMoney.TryRial(961m, out var exactRial));
        Assert.Equal(9610L, exactRial);
        Assert.True(ManagedPaymentMoney.TryRial(1.1m, out var fractionalRial));
        Assert.Equal(11L, fractionalRial);
        Assert.False(ManagedPaymentMoney.TryRial(1.01m, out _));
        Assert.False(ManagedPaymentMoney.TryRial(0m, out _));
        Assert.False(ManagedPaymentMoney.TryRial(-1m, out _));
        Assert.False(ManagedPaymentMoney.TryRial(214748364.8m, out _));
        Assert.True(ManagedPaymentMoney.TryRial(214748364.7m, out var maxRial));
        Assert.Equal((long)int.MaxValue, maxRial);
        var gateway = ManagedGatewayIdentity.Create("sandbox", Guid.NewGuid(), "fixture");
        var otherGateway = ManagedGatewayIdentity.Create("sandbox", Guid.NewGuid(), "fixture");
        ManagedCheckoutPayment Managed(AppDbContext db) => new(new CustomerCartTransaction(db), new CheckoutOperationRepository(db),
            new UserRepository(db), new OrderRepository(db), new PaymentRepository(db), new PaymentMethodRepository(db));
        async Task<ManagedPaymentResult> Begin(Guid id, int? actor = null, ManagedGatewayIdentity? merchant = null)
        {
            await using var db = new AppDbContext(options);
            return await Managed(db).Begin(actor ?? firstId, id, merchant ?? gateway, CancellationToken.None);
        }
        async Task<ManagedPaymentResult> RecordStart(Guid id, Guid attemptId, string? providerAuthority)
        {
            await using var db = new AppDbContext(options);
            return await Managed(db).RecordRequest(firstId, id, attemptId, gateway, new(providerAuthority), CancellationToken.None);
        }
        async Task<ManagedPaymentResult> CheckVerification(Guid id, string providerAuthority, ManagedGatewayIdentity? merchant = null)
        {
            await using var db = new AppDbContext(options);
            return await Managed(db).ReadVerification(firstId, id, providerAuthority, merchant ?? gateway, CancellationToken.None);
        }
        async Task<ManagedPaymentResult> Settle(Guid id, Guid attemptId, string providerAuthority, string? reference)
        {
            await using var db = new AppDbContext(options);
            return await Managed(db).RecordVerification(firstId, id, attemptId, providerAuthority, gateway, new(reference), CancellationToken.None);
        }
        async Task<CheckoutReceipt> CreateManagedOrder()
        {
            var c = (await Change(firstId, (await Read(firstId)).Cart!.Revision, CartChange.Add, offerId, 1)).Cart!;
            var q = (await Quote(c.Revision, addressId, shippingId, paymentId)).Quote!;
            var request = new PrepareCheckoutRequest(Guid.NewGuid(), c.Revision, q.QuoteRevision, addressId, shippingId, paymentId);
            var pending = (await Prepare(request)).Receipt!;
            return (await Decide(pending.OperationId, pending.QuoteRevision, true)).Receipt!;
        }
        var payOrder = await CreateManagedOrder();
        Assert.Equal(961m, payOrder.FinalPrice);
        Assert.Equal("not_found", (await Begin(payOrder.OperationId, secondId)).Error);
        var starts = await Task.WhenAll(Begin(payOrder.OperationId), Begin(payOrder.OperationId));
        var dispatched = Assert.Single(starts.Where(x => x.Dispatch));
        Assert.All(starts, x => Assert.True(x.Error == null || x.Error == "checkout_conflict"));
        var attempt = dispatched.Receipt!.AttemptId;
        Assert.Equal(9610L, dispatched.Receipt.AmountRial);
        Assert.Equal("IRR", dispatched.Receipt.Currency);
        Assert.False((await Begin(payOrder.OperationId)).Dispatch);
        Assert.Equal("gateway_identity_changed", (await Begin(payOrder.OperationId, merchant: otherGateway)).Error);
        // Unknown request result is not authority to dispatch again.
        Assert.Equal("unknown", (await RecordStart(payOrder.OperationId, attempt, null)).Receipt!.State);
        Assert.False((await Begin(payOrder.OperationId)).Dispatch);
        var authority = "S" + new string('1', 35);
        Assert.Equal("not_found", (await RecordStart(payOrder.OperationId, Guid.NewGuid(), authority)).Error);
        Assert.Equal("awaiting_payment", (await RecordStart(payOrder.OperationId, attempt, authority)).Receipt!.State);
        Assert.Equal("authority_conflict", (await RecordStart(payOrder.OperationId, attempt, "S" + new string('2', 35))).Error);
        Assert.Equal("not_found", (await CheckVerification(payOrder.OperationId, "S" + new string('2',35))).Error);
        Assert.Equal("not_found", (await CheckVerification(payOrder.OperationId, authority, otherGateway)).Error);
        Assert.True((await CheckVerification(payOrder.OperationId, authority)).Dispatch);
        Assert.Equal("unknown", (await Settle(payOrder.OperationId, attempt, authority, null)).Receipt!.State);
        // Expiry must not release stock while a payment is uncertain; a positive verification
        // may later reconcile that exact reservation, including after the reservation deadline.
        await using (var db = new AppDbContext(options))
            Assert.Equal("reconcile_required", await new CheckoutReservationExpiry(db, new CustomerCartTransaction(db))
                .Release(payOrder.OperationId, payOrder.ReservationExpiresUnix!.Value, CancellationToken.None));
        Assert.True((await CheckVerification(payOrder.OperationId, authority)).Dispatch);
        // Customer creates another cart after the order; successful payment must NOT clear it.
        var newCart = (await Change(firstId, (await Read(firstId)).Cart!.Revision, CartChange.Add, offerId, 1)).Cart!;
        var settlements = await Task.WhenAll(Settle(payOrder.OperationId, attempt, authority, "123456789"), Settle(payOrder.OperationId, attempt, authority, "123456789"));
        Assert.Contains(settlements, x => x.Receipt?.State == "paid");
        Assert.All(settlements, x => Assert.True(x.Receipt?.State == "paid" || x.Error == "checkout_conflict"));
        var paid = await CheckVerification(payOrder.OperationId, authority);
        Assert.Equal("paid", paid.Receipt!.State);
        Assert.False(paid.Dispatch);
        Assert.Equal("reference_conflict", (await Settle(payOrder.OperationId, attempt, authority, "987654321")).Error);
        Assert.Equal("paid", (await Status(payOrder.OperationId)).Receipt!.State);
        Assert.Equal(newCart.Revision, (await Read(firstId)).Cart!.Revision);
        await using (var db = new AppDbContext(options))
        {
            var storedPayment = await db.Set<Payment>().SingleAsync(p => p.OrderId == payOrder.OrderId);
            Assert.Equal(961m, storedPayment.Amount);
            Assert.Equal("123456789", storedPayment.TransactionId);
            Assert.Equal(global::Domain.Enums.Domain.Enums.PaymentStatus.Success, storedPayment.Status);
            Assert.Equal(OnlineShop.Domain.Enums.OrderStatus.Paid, (await db.Orders.SingleAsync(o => o.Id == payOrder.OrderId)).Status);
            Assert.Equal(1, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Equal("not_due", await new CheckoutReservationExpiry(db, new CustomerCartTransaction(db))
                .Release(payOrder.OperationId, payOrder.ReservationExpiresUnix!.Value + 1, CancellationToken.None));
        }

        // Real PostgreSQL with fresh dependency injection scopes and synthetic HTTP only.
        // Consume the one remaining item already in the new cart.
        var handoffQuote = (await Quote(newCart.Revision, addressId, shippingId, paymentId)).Quote!;
        var handoffPending = (await Prepare(new PrepareCheckoutRequest(Guid.NewGuid(), newCart.Revision, handoffQuote.QuoteRevision,
            addressId, shippingId, paymentId))).Receipt!;
        var handoffOrder = (await Decide(handoffPending.OperationId, handoffPending.QuoteRevision, true)).Receipt!;
        var services = new ServiceCollection();
        services.AddDbContext<AppDbContext>(opts => opts.UseNpgsql(connection));
        services.AddScoped<ICustomerCartTransaction, CustomerCartTransaction>();
        services.AddScoped<ICheckoutOperationRepository, CheckoutOperationRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped<IOrderRepository, OrderRepository>();
        services.AddScoped<IPaymentRepository, PaymentRepository>();
        services.AddScoped<IPaymentMethodRepository, PaymentMethodRepository>();
        services.AddScoped<ManagedCheckoutPayment>();
        await using var provider = services.BuildServiceProvider();
        using var handoffStub = new StubGatewayHandler();
        using var handoffHttp = new HttpClient(handoffStub);
        var orchestrator = new ManagedPaymentOrchestrator(provider.GetRequiredService<IServiceScopeFactory>(), new ManagedZarinpalGateway(handoffHttp));
        var sandbox = ManagedZarinpalSettings.Create("sandbox", Guid.NewGuid(), "fixture", new Uri("https://store.example.test/"));
        var handoffId = handoffOrder.OperationId;
        var handoffRevision = handoffOrder.QuoteRevision;
        var sandboxAuthority = "S" + new string('7',35);
        var view = (await orchestrator.View(firstId, handoffId, sandbox, CancellationToken.None)).View!;
        Assert.True(view.CanStart);
        Assert.False(view.CanVerify);
        Assert.Equal(9610L, view.AmountRial);
        Assert.Equal("not_found", (await orchestrator.View(secondId, handoffId, sandbox, CancellationToken.None)).Error);
        Assert.Equal("quote_conflict", (await orchestrator.Start(firstId, handoffId, new string('a',64), sandbox, CancellationToken.None)).Error);
        Assert.Equal("not_found", (await orchestrator.Start(secondId, handoffId, handoffRevision, sandbox, CancellationToken.None)).Error);
        Assert.Empty(handoffStub.Calls);
        handoffStub.Replies.Enqueue((HttpStatusCode.OK, JsonSerializer.Serialize(new { data = new { code = 100, authority = sandboxAuthority }, errors = Array.Empty<object>() })));
        var handoff = await orchestrator.Start(firstId, handoffId, handoffRevision, sandbox, CancellationToken.None);
        Assert.Null(handoff.Error);
        Assert.Equal("awaiting_payment", handoff.Receipt!.State);
        Assert.Equal(sandbox.StartPay(sandboxAuthority).AbsoluteUri, handoff.PaymentUrl);
        var resumed = await orchestrator.Start(firstId, handoffId, handoffRevision, sandbox, CancellationToken.None);
        Assert.Equal(handoff, resumed);
        Assert.Single(handoffStub.Calls);
        Assert.True((await orchestrator.View(firstId, handoffId, sandbox, CancellationToken.None)).View!.CanVerify);
        Assert.Equal("quote_conflict", (await orchestrator.Verify(firstId, handoffId, new string('b',64), sandbox, CancellationToken.None)).Error);
        Assert.Equal("not_found", (await orchestrator.Verify(secondId, handoffId, handoffRevision, sandbox, CancellationToken.None)).Error);
        Assert.Single(handoffStub.Calls);
        handoffStub.Replies.Enqueue((HttpStatusCode.BadGateway, "{}"));
        var unknown = await orchestrator.Verify(firstId, handoffId, handoffRevision, sandbox, CancellationToken.None);
        Assert.Equal("unknown", unknown.Receipt!.State);
        Assert.Null(unknown.PaymentUrl);
        Assert.Null((await orchestrator.Start(firstId, handoffId, handoffRevision, sandbox, CancellationToken.None)).PaymentUrl);
        Assert.Equal(2, handoffStub.Calls.Count);
        handoffStub.Replies.Enqueue((HttpStatusCode.OK, "{\"data\":{\"code\":101,\"ref_id\":234567891},\"errors\":[]}"));
        var confirmed = await orchestrator.Verify(firstId, handoffId, handoffRevision, sandbox, CancellationToken.None);
        Assert.Equal("paid", confirmed.Receipt!.State);
        Assert.Null(confirmed.PaymentUrl);
        Assert.Equal(confirmed, await orchestrator.Verify(firstId, handoffId, handoffRevision, sandbox, CancellationToken.None));
        Assert.Equal(3, handoffStub.Calls.Count);
        using (var json = JsonDocument.Parse(handoffStub.Calls[2].Body))
        {
            Assert.Equal(sandboxAuthority, json.RootElement.GetProperty("authority").GetString());
            Assert.Equal(9610L, json.RootElement.GetProperty("amount").GetInt64());
        }
        Assert.Equal("paid", (await Status(handoffId)).Receipt!.State);
        Assert.Empty(handoffStub.Replies);
        await using (var db = new AppDbContext(options))
        {
            Assert.Equal(0, (await db.ProductOffers.SingleAsync(o => o.Id == offerId)).Inventory);
            Assert.Single(await db.Set<Payment>().Where(x => x.OrderId == handoffOrder.OrderId).ToListAsync());
        }
    }

    private sealed class StubGatewayHandler : HttpMessageHandler
    {
        public readonly Queue<(HttpStatusCode Status, string Body)> Replies = new();
        public readonly List<(Uri Uri, string Body)> Calls = new();
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Calls.Add((request.RequestUri!, await request.Content!.ReadAsStringAsync(cancellationToken)));
            var reply = Replies.Dequeue();
            return new HttpResponseMessage(reply.Status)
            {
                Content = new StringContent(reply.Body, Encoding.UTF8, "application/json")
            };
        }
    }

    [Fact]
    public async Task Managed_zarinpal_contract_uses_exact_rial_and_only_accepts_verified_response()
    {
        var settings = ManagedZarinpalSettings.Create("sandbox", Guid.NewGuid(), "fixture", new Uri("https://store.example.test/"));
        var op = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var authority = "S" + new string('3', 35);
        var receipt = new ManagedPaymentReceipt(op, attempt, 42, "starting", 123.4m, 1234L, "IRR", null);
        var dispatch = new ManagedPaymentResult(null, receipt, true, MerchantHash: settings.Identity.MerchantHash);
        using var handler = new StubGatewayHandler();
        using var http = new HttpClient(handler);
        var adapter = new ManagedZarinpalGateway(http);
        handler.Replies.Enqueue((HttpStatusCode.OK, JsonSerializer.Serialize(new { data = new { code = 100, authority }, errors = Array.Empty<object>() })));
        Assert.Equal(authority, (await adapter.Request(settings, dispatch, CancellationToken.None)).Authority);
        var call = Assert.Single(handler.Calls);
        Assert.Equal("https://sandbox.zarinpal.com/pg/v4/payment/request.json", call.Uri.AbsoluteUri);
        using (var json = JsonDocument.Parse(call.Body))
        {
            var body = json.RootElement;
            Assert.Equal(1234L, body.GetProperty("amount").GetInt64());
            Assert.Equal("IRR", body.GetProperty("currency").GetString());
            Assert.Equal(settings.Merchant.ToString("D"), body.GetProperty("merchant_id").GetString());
            Assert.Equal("https://store.example.test/auth/managed-payment-callback?id=" + op.ToString("D"), body.GetProperty("callback_url").GetString());
            Assert.Equal(attempt.ToString("D"), body.GetProperty("metadata").GetProperty("order_id").GetString());
        }
        Assert.Equal("https://sandbox.zarinpal.com/pg/StartPay/" + authority, settings.StartPay(authority).AbsoluteUri);
        var production = ManagedZarinpalSettings.Create("production", settings.Merchant, "fixture", settings.Storefront);
        Assert.Throws<ArgumentException>(() => production.StartPay(authority));
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.Request(production, dispatch, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.Request(settings, dispatch with { Dispatch = false }, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => adapter.Request(settings, dispatch with { Receipt = receipt with { AmountRial = 123L } }, CancellationToken.None));
        Assert.Single(handler.Calls);
        var verify = dispatch with { Receipt = receipt with { State = "awaiting_payment" }, Authority = authority };
        handler.Replies.Enqueue((HttpStatusCode.OK, "{\"data\":{\"code\":100,\"ref_id\":987654321},\"errors\":[]}"));
        Assert.Equal("987654321", (await adapter.Verify(settings, verify, CancellationToken.None)).Reference);
        Assert.Equal("https://sandbox.zarinpal.com/pg/v4/payment/verify.json", handler.Calls[1].Uri.AbsoluteUri);
        using (var json = JsonDocument.Parse(handler.Calls[1].Body))
        {
            Assert.Equal(1234L, json.RootElement.GetProperty("amount").GetInt64());
            Assert.Equal(authority, json.RootElement.GetProperty("authority").GetString());
            Assert.False(json.RootElement.TryGetProperty("status", out _));
        }
        handler.Replies.Enqueue((HttpStatusCode.OK, "{\"data\":{\"code\":101,\"ref_id\":987654321},\"errors\":[]}"));
        Assert.Equal("987654321", (await adapter.Verify(settings, verify, CancellationToken.None)).Reference);
        handler.Replies.Enqueue((HttpStatusCode.OK, "{\"data\":{\"code\":101},\"errors\":[]}"));
        Assert.Null((await adapter.Verify(settings, verify, CancellationToken.None)).Reference);
        handler.Replies.Enqueue((HttpStatusCode.BadGateway, "{\"data\":{\"code\":100,\"ref_id\":99},\"errors\":[]}"));
        Assert.Null((await adapter.Verify(settings, verify, CancellationToken.None)).Reference);
        handler.Replies.Enqueue((HttpStatusCode.OK, "{\"data\":{\"code\":100,\"code\":101,\"ref_id\":99},\"errors\":[]}"));
        Assert.Null((await adapter.Verify(settings, verify, CancellationToken.None)).Reference);
        handler.Replies.Enqueue((HttpStatusCode.OK, "{\"data\":{\"code\":100,\"ref_id\":99},\"errors\":[{}]}"));
        Assert.Null((await adapter.Verify(settings, verify, CancellationToken.None)).Reference);
        handler.Replies.Enqueue((HttpStatusCode.OK, "{\"data\":{\"code\":100,\"ref_id\":0},\"errors\":[]}"));
        Assert.Null((await adapter.Verify(settings, verify, CancellationToken.None)).Reference);
        handler.Replies.Enqueue((HttpStatusCode.OK, "not JSON"));
        Assert.Null((await adapter.Request(settings, dispatch, CancellationToken.None)).Authority);
        Assert.Empty(handler.Replies);
    }
}
