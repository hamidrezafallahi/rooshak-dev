using Application.Capabilities.Customer;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.ValueObjects;
using OnlineShop.Infrastructure.Persistence;
using OnlineShop.Infrastructure.Persistence.Repositories;
using OnlineShop.Infrastructure.Repositories;
using Domain.Entities;
using Infrastructure.Repository;
using System.Text.Json;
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
            new UserRepository(db), new UserAddressRepository(db), new ShippingMethodRepository(db), new PaymentMethodRepository(db));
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
    }
}
