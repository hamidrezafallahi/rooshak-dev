using MediatR;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;

namespace Application.Capabilities.Customer;

// Explicit read projections. Never return user entities, passwords, payment credentials or internal audit data.
public interface ICustomerRow { int Id { get; } }
public sealed record CustomerPage<T>(string? Error, IReadOnlyList<T> Items, int? NextAfterId);
public sealed record CustomerDetail<T>(string? Error, T? Item) where T : class;
public sealed record CustomerProfile(string FullName, string Email, string PhoneNumber);
public sealed record AddressSummary(int Id, string Name, string City, string State, bool IsDefault) : ICustomerRow;
public sealed record AddressDetail(int Id, string Name, string City, string State, string PostalCode, string FullAddress, string PhoneNumber, bool IsDefault);
public sealed record CustomerOrderSummary(int Id, DateTime OrderDate, string Status, decimal TotalPrice, decimal ShippingCost, decimal DiscountAmount, decimal FinalPrice, string PriceUnit) : ICustomerRow;
public sealed record CustomerOrderLine(int Id, int ProductOfferId, string ProductName, string? VariantName, string? VariantValue, int Quantity, decimal UnitPrice, decimal TotalPrice) : ICustomerRow;
public sealed record CustomerOrderDetail(CustomerOrderSummary Order, string? TrackingCode, CustomerPage<CustomerOrderLine> Lines);
public sealed record CustomerOrderStatus(int Id, string Status, string? TrackingCode);

public sealed record ReadMyProfile(int CustomerId) : IRequest<CustomerDetail<CustomerProfile>>;
public sealed record ListMyAddresses(int CustomerId, int AfterId, int Limit) : IRequest<CustomerPage<AddressSummary>>;
public sealed record ReadMyAddress(int CustomerId, int AddressId) : IRequest<CustomerDetail<AddressDetail>>;
public sealed record ListMyOrders(int CustomerId, int AfterId, int Limit) : IRequest<CustomerPage<CustomerOrderSummary>>;
public sealed record ReadMyOrder(int CustomerId, int OrderId, int AfterItemId, int Limit) : IRequest<CustomerDetail<CustomerOrderDetail>>;
public sealed record ReadMyOrderStatus(int CustomerId, int OrderId) : IRequest<CustomerDetail<CustomerOrderStatus>>;

public sealed class CustomerReadHandler(IUserRepository users, IUserAddressRepository addresses, IOrderRepository orders, IOrderItemRepository lines) :
    IRequestHandler<ReadMyProfile, CustomerDetail<CustomerProfile>>,
    IRequestHandler<ListMyAddresses, CustomerPage<AddressSummary>>,
    IRequestHandler<ReadMyAddress, CustomerDetail<AddressDetail>>,
    IRequestHandler<ListMyOrders, CustomerPage<CustomerOrderSummary>>,
    IRequestHandler<ReadMyOrder, CustomerDetail<CustomerOrderDetail>>,
    IRequestHandler<ReadMyOrderStatus, CustomerDetail<CustomerOrderStatus>>
{
    private static bool ValidPage(int after, int limit) => after >= 0 && limit is >= 1 and <= 20;
    private static CustomerDetail<T> Missing<T>(string error = "not_found") where T : class => new(error, null);
    private static CustomerPage<T> Invalid<T>(string error) => new(error, [], null);
    private IQueryable<User> ActiveCustomer(int id) => users.Query(u => u.Id == id && u.IsActive && !u.IsDeleted && u.RoleId == 6).AsNoTracking();
    private IQueryable<UserAddress> OwnAddresses(int id) => addresses.Query(a => a.UserId == id && a.IsActive && !a.IsDeleted).AsNoTracking();
    // Inactive/soft-deleted orders are not exposed; cancelled orders remain visible if active.
    private IQueryable<Order> OwnOrders(int id) => orders.Query(o => o.UserId == id && o.IsActive && !o.IsDeleted).AsNoTracking();
    private Task<bool> Allowed(int id, CancellationToken ct) => id > 0 ? ActiveCustomer(id).AnyAsync(ct) : Task.FromResult(false);
    private static async Task<CustomerPage<T>> Page<T>(IQueryable<T> query, int limit, CancellationToken ct) where T : ICustomerRow
    {
        var items = await query.Take(limit + 1).ToListAsync(ct);
        var more = items.Count > limit;
        if (more) items.RemoveAt(limit);
        return new(null, items, more ? items[^1].Id : null);
    }
    public async Task<CustomerDetail<CustomerProfile>> Handle(ReadMyProfile r, CancellationToken ct)
    {
        var item = await ActiveCustomer(r.CustomerId).Select(u => new CustomerProfile(u.FullName, u.Email, u.PhoneNumber)).SingleOrDefaultAsync(ct);
        return item is null ? Missing<CustomerProfile>("forbidden") : new(null, item);
    }
    public async Task<CustomerPage<AddressSummary>> Handle(ListMyAddresses r, CancellationToken ct)
    {
        if (!ValidPage(r.AfterId, r.Limit)) return Invalid<AddressSummary>("invalid_request");
        if (!await Allowed(r.CustomerId, ct)) return Invalid<AddressSummary>("forbidden");
        return await Page(OwnAddresses(r.CustomerId).Where(a => a.Id > r.AfterId).OrderBy(a => a.Id)
            .Select(a => new AddressSummary(a.Id, a.Name, a.City, a.State, a.IsDefault)), r.Limit, ct);
    }
    public async Task<CustomerDetail<AddressDetail>> Handle(ReadMyAddress r, CancellationToken ct)
    {
        if (r.AddressId <= 0) return Missing<AddressDetail>("invalid_request");
        if (!await Allowed(r.CustomerId, ct)) return Missing<AddressDetail>("forbidden");
        var item = await OwnAddresses(r.CustomerId).Where(a => a.Id == r.AddressId)
            .Select(a => new AddressDetail(a.Id, a.Name, a.City, a.State, a.PostalCode, a.FullAddress, a.PhoneNumber, a.IsDefault))
            .SingleOrDefaultAsync(ct);
        return item is null ? Missing<AddressDetail>() : new(null, item);
    }
    private static IQueryable<CustomerOrderSummary> Summaries(IQueryable<Order> q) => q.Select(o =>
        new CustomerOrderSummary(o.Id, o.OrderDate, o.Status.ToString(), o.TotalPrice, o.ShippingCost, o.DiscountAmount, o.FinalPrice, "toman"));
    public async Task<CustomerPage<CustomerOrderSummary>> Handle(ListMyOrders r, CancellationToken ct)
    {
        if (!ValidPage(r.AfterId, r.Limit)) return Invalid<CustomerOrderSummary>("invalid_request");
        if (!await Allowed(r.CustomerId, ct)) return Invalid<CustomerOrderSummary>("forbidden");
        return await Page(Summaries(OwnOrders(r.CustomerId).Where(o => o.Id > r.AfterId).OrderBy(o => o.Id)), r.Limit, ct);
    }
    public async Task<CustomerDetail<CustomerOrderDetail>> Handle(ReadMyOrder r, CancellationToken ct)
    {
        if (r.OrderId <= 0 || !ValidPage(r.AfterItemId, r.Limit)) return Missing<CustomerOrderDetail>("invalid_request");
        if (!await Allowed(r.CustomerId, ct)) return Missing<CustomerOrderDetail>("forbidden");
        var owned = OwnOrders(r.CustomerId).Where(o => o.Id == r.OrderId);
        var header = await owned.Select(o => new { o.Id, o.OrderDate, o.Status, o.TotalPrice, o.ShippingCost, o.DiscountAmount, o.FinalPrice, o.TrackingCode }).SingleOrDefaultAsync(ct);
        if (header is null) return Missing<CustomerOrderDetail>();
        // Independently filter the line query by the parent order's owner. Stored prices are historical, not current offer prices.
        var page = await Page(lines.Query(i => i.OrderId == r.OrderId && i.Order.UserId == r.CustomerId &&
            i.Order.IsActive && !i.Order.IsDeleted && i.IsActive && !i.IsDeleted && i.Id > r.AfterItemId)
            .AsNoTracking().OrderBy(i => i.Id).Select(i => new CustomerOrderLine(i.Id, i.ProductOfferId,
                i.ProductOffer.Product.Name, i.ProductOffer.VariantName, i.ProductOffer.VariantValue,
                i.Quantity, i.UnitPrice, i.UnitPrice * i.Quantity)), r.Limit, ct);
        var summary = new CustomerOrderSummary(header.Id, header.OrderDate, header.Status.ToString(), header.TotalPrice,
            header.ShippingCost, header.DiscountAmount, header.FinalPrice, "toman");
        // Addresses/payment records intentionally excluded from orders.read. No cross-linked private address disclosure.
        return new(null, new(summary, header.TrackingCode, page));
    }
    public async Task<CustomerDetail<CustomerOrderStatus>> Handle(ReadMyOrderStatus r, CancellationToken ct)
    {
        if (r.OrderId <= 0) return Missing<CustomerOrderStatus>("invalid_request");
        if (!await Allowed(r.CustomerId, ct)) return Missing<CustomerOrderStatus>("forbidden");
        var item = await OwnOrders(r.CustomerId).Where(o => o.Id == r.OrderId)
            .Select(o => new CustomerOrderStatus(o.Id, o.Status.ToString(), o.TrackingCode)).SingleOrDefaultAsync(ct);
        return item is null ? Missing<CustomerOrderStatus>() : new(null, item);
    }
}
