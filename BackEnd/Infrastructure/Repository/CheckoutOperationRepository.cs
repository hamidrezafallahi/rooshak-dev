using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;
using OnlineShop.Infrastructure.Persistence;

namespace OnlineShop.Infrastructure.Repositories;

public sealed class CheckoutOperationRepository(AppDbContext db) : ICheckoutOperationRepository
{
    public IQueryable<CheckoutOperation> Query() => db.Set<CheckoutOperation>();
    public async Task AddAsync(CheckoutOperation operation, CancellationToken ct) => await db.Set<CheckoutOperation>().AddAsync(operation, ct);
    public async Task SaveAsync(CancellationToken ct) => await db.SaveChangesAsync(ct);
}
