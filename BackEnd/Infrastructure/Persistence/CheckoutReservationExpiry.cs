using System.Text.Json;
using Application.Capabilities.Customer;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Enums;

namespace OnlineShop.Infrastructure.Persistence;

// Durable due time lives in the same commit as the order. No post-commit Hangfire scheduling gap.
// Never release a reservation whose payment or order state is uncertain.
public sealed class CheckoutReservationExpiry(AppDbContext db, ICustomerCartTransaction tx)
{
    public Task<List<Guid>> Due(long now, CancellationToken ct) =>
        db.Set<CheckoutOperation>().AsNoTracking()
            .Where(o => o.State == "committed" && o.ReservationExpiresUnix <= now)
            .OrderBy(o => o.ReservationExpiresUnix).ThenBy(o => o.Id).Select(o => o.Id).Take(20).ToListAsync(ct);

    public Task<string> Release(Guid id, long now, CancellationToken ct) => tx.WriteAsync<string>(async token =>
    {
        var op = await db.Set<CheckoutOperation>().SingleOrDefaultAsync(o => o.Id == id, token);
        if (op == null || op.State != "committed" || op.ReservationExpiresUnix == null || op.ReservationExpiresUnix > now)
            return "not_due";
        async Task<string> Reconcile()
        {
            op.FinishReservation(false);
            await db.SaveChangesAsync(token);
            return "reconcile_required";
        }
        var order = await db.Orders.Include(o => o.Items).SingleOrDefaultAsync(o => o.Id == op.OrderId, token);
        if (order == null || order.UserId != op.CustomerId || order.IsDeleted || !order.IsActive ||
            order.Status != OrderStatus.Pending || await db.Set<Payment>().AnyAsync(p => p.OrderId == op.OrderId, token))
            return await Reconcile();
        var quote = JsonSerializer.Deserialize<CheckoutQuote>(op.QuoteJson);
        if (quote == null || order.TotalPrice != quote.MerchandiseSubtotal || order.FinalPrice != quote.FinalPrice ||
            order.ShippingCost != quote.ShippingCost || order.DiscountAmount != quote.ProductDiscount + quote.CouponDiscount ||
            order.ShippingAddressId != op.AddressId || order.ShippingMethodId != op.ShippingMethodId ||
            order.PaymentMethodId != op.PaymentMethodId || order.DiscountCodeId != op.CouponId ||
            order.Items.Count != quote.Items.Count ||
            order.Items.Any(i => i.IsDeleted || !i.IsActive || !quote.Items.Any(q => q.OfferId == i.ProductOfferId &&
                q.Quantity == i.Quantity && q.BaseUnitPrice == i.UnitPrice)) ||
            order.Items.Select(i => i.ProductOfferId).Distinct().Count() != order.Items.Count)
            return await Reconcile();
        var ids = order.Items.Select(i => i.ProductOfferId).ToArray();
        var stock = await db.ProductOffers.Where(o => ids.Contains(o.Id)).OrderBy(o => o.Id).ToDictionaryAsync(o => o.Id, token);
        if (stock.Count != ids.Length || order.Items.Any(i => stock[i.ProductOfferId].IsDeleted ||
            i.Quantity <= 0 || stock[i.ProductOfferId].Inventory < 0 ||
            stock[i.ProductOfferId].Inventory > int.MaxValue - i.Quantity))
            return await Reconcile();
        DiscountCode? code = null;
        if (op.CouponId is int couponId)
        {
            code = await db.DiscountCode.SingleOrDefaultAsync(c => c.Id == couponId, token);
            if (code == null || code.IsDeleted || code.UsedCount <= 0) return await Reconcile();
        }
        foreach (var item in order.Items) stock[item.ProductOfferId].increaseInventory(item.Quantity, op.CustomerId);
        code?.ReleaseReservationUse(op.CustomerId);
        order.Cancel(op.CustomerId);
        op.FinishReservation(true);
        await db.SaveChangesAsync(token);
        return "reservation_expired";
    }, result => result is "reservation_expired" or "reconcile_required" or "not_due", error => error, ct);
}

public sealed class CheckoutReservationExpiryWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<CheckoutReservationExpiryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            if (configuration.GetValue<bool>("AgentInterface:CheckoutReservationExpiryEnabled"))
            {
                try
                {
                    List<Guid> ids;
                    await using (var scan = scopes.CreateAsyncScope())
                        ids = await scan.ServiceProvider.GetRequiredService<CheckoutReservationExpiry>()
                            .Due(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), stoppingToken);
                    foreach (var id in ids)
                    {
                        await using var scope = scopes.CreateAsyncScope();
                        var result = await scope.ServiceProvider.GetRequiredService<CheckoutReservationExpiry>()
                            .Release(id, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), stoppingToken);
                        if (result == "reconcile_required") logger.LogWarning("Checkout reservation {OperationId} requires reconciliation.", id);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogError("Checkout expiry worker failed ({ErrorType}).", ex.GetType().Name); }
            }
            await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken);
        }
    }
}
