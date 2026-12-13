using MediatR;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;
using OnlineShop.Domain.Enums;

namespace Application.Capabilities.Admin;

public interface IAdminRow { int Id { get; } }
public sealed record AdminPage<T>(IReadOnlyList<T> Items, int? NextAfterId);
public sealed record AdminProductRow(int Id, string Name, string Slug, int CategoryId, int? BrandId, bool IsActive) : IAdminRow;
public sealed record AdminStockRow(int Id, int ProductId, string? VariantName, string? VariantValue, int Inventory, bool IsActive) : IAdminRow;
public sealed record AdminPriceRow(int Id, int ProductId, decimal BasePrice, decimal EffectivePrice, string Currency,
    int? AppliedDiscountId, bool IsActive, DateTime AsOfUtc);
public sealed record AdminDiscountRow(int Id, string Title, decimal Amount, bool IsPercent, decimal Priority,
    DateTime StartDate, DateTime EndDate, bool IsActive) : IAdminRow;
public sealed record AdminOrderCount(string Status, int Count);
public sealed record AdminOrderSummary(DateTime FromUtc, DateTime ToUtc, IReadOnlyList<AdminOrderCount> Counts);

public sealed record ListAdminProducts(int AfterId, int Take, bool InactiveOnly) : IRequest<AdminPage<AdminProductRow>>;
public sealed record ListAdminLowStock(int AfterId, int Take, int MaxInventory) : IRequest<AdminPage<AdminStockRow>>;
public sealed record GetAdminOfferPrice(int OfferId) : IRequest<AdminPriceRow?>;
public sealed record ListAdminDiscounts(int AfterId, int Take) : IRequest<AdminPage<AdminDiscountRow>>;
public sealed record GetAdminOrderSummary(int Days) : IRequest<AdminOrderSummary>;

/// <summary>Bounded projections of existing repositories; no raw admin DTO, mutations or alternate pricing rules.</summary>
public sealed class AdminReadHandler(IProductRepository products, IProductOfferRepository offers,
    IDiscountRepository discounts, IOrderRepository orders) :
    IRequestHandler<ListAdminProducts, AdminPage<AdminProductRow>>,
    IRequestHandler<ListAdminLowStock, AdminPage<AdminStockRow>>,
    IRequestHandler<GetAdminOfferPrice, AdminPriceRow?>,
    IRequestHandler<ListAdminDiscounts, AdminPage<AdminDiscountRow>>,
    IRequestHandler<GetAdminOrderSummary, AdminOrderSummary>
{
    public static bool ValidPage(int afterId, int take) => afterId >= 0 && take is >= 1 and <= 30;
    private static async Task<AdminPage<T>> Page<T>(IQueryable<T> query, int take, CancellationToken ct) where T : IAdminRow
    {
        var items = await query.Take(take + 1).ToListAsync(ct);
        var more = items.Count > take;
        if (more) items.RemoveAt(take);
        return new(items, more ? items[^1].Id : null);
    }
    private static void CheckPage(int afterId, int take)
    {
        if (!ValidPage(afterId, take)) throw new ArgumentOutOfRangeException(nameof(take));
    }
    public Task<AdminPage<AdminProductRow>> Handle(ListAdminProducts r, CancellationToken ct)
    {
        CheckPage(r.AfterId, r.Take);
        return Page(products.Query(p => !p.IsDeleted && p.Id > r.AfterId && (!r.InactiveOnly || !p.IsActive))
            .AsNoTracking().OrderBy(p => p.Id)
            .Select(p => new AdminProductRow(p.Id, p.Name, p.Slug, p.CategoryId, p.BrandId, p.IsActive)), r.Take, ct);
    }
    public Task<AdminPage<AdminStockRow>> Handle(ListAdminLowStock r, CancellationToken ct)
    {
        CheckPage(r.AfterId, r.Take);
        if (r.MaxInventory is < 0 or > 1000) throw new ArgumentOutOfRangeException(nameof(r.MaxInventory));
        return Page(offers.Query(o => !o.IsDeleted && o.Id > r.AfterId && o.Inventory <= r.MaxInventory)
            .AsNoTracking().OrderBy(o => o.Id)
            .Select(o => new AdminStockRow(o.Id, o.ProductId, o.VariantName, o.VariantValue, o.Inventory, o.IsActive)), r.Take, ct);
    }
    public async Task<AdminPriceRow?> Handle(GetAdminOfferPrice r, CancellationToken ct)
    {
        if (r.OfferId <= 0) throw new ArgumentOutOfRangeException(nameof(r.OfferId));
        var offer = await offers.Query(o => o.Id == r.OfferId && !o.IsDeleted)
            .AsNoTracking().Include(o => o.Discounts).ThenInclude(d => d.Discount).SingleOrDefaultAsync(ct);
        if (offer is null) return null;
        var now = DateTime.UtcNow;
        return new(offer.Id, offer.ProductId, offer.BasePrice, offer.GetFinalPrice(now), "toman",
            offer.GetActiveDiscount(now)?.Id, offer.IsActive, now);
    }
    public Task<AdminPage<AdminDiscountRow>> Handle(ListAdminDiscounts r, CancellationToken ct)
    {
        CheckPage(r.AfterId, r.Take);
        return Page(discounts.Query(d => !d.IsDeleted && d.Id > r.AfterId).AsNoTracking().OrderBy(d => d.Id)
            .Select(d => new AdminDiscountRow(d.Id, d.Title, d.Amount, d.IsPercent, d.Priority,
                d.StartDate, d.EndDate, d.IsActive)), r.Take, ct);
    }
    public async Task<AdminOrderSummary> Handle(GetAdminOrderSummary r, CancellationToken ct)
    {
        if (r.Days is < 1 or > 90) throw new ArgumentOutOfRangeException(nameof(r.Days));
        var now = DateTime.UtcNow;
        var from = now.AddDays(-r.Days);
        var rows = await orders.Query(o => !o.IsDeleted && o.OrderDate >= from && o.OrderDate <= now).AsNoTracking()
            .GroupBy(o => o.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        return new(from, now, rows.OrderBy(r => r.Status).Select(r => new AdminOrderCount(r.Status.ToString(), r.Count)).ToArray());
    }
}
