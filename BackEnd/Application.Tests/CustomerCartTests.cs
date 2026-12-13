using Application.Capabilities.Customer;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.ValueObjects;
using OnlineShop.Infrastructure.Persistence;
using OnlineShop.Infrastructure.Persistence.Repositories;
using OnlineShop.Infrastructure.Repositories;
using Domain.Entities;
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
        int firstId, secondId, offerId, hiddenOfferId;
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
        }
    }
}
