using OnlineShop.Domain.Entities;

namespace OnlineShop.Domain.Interfaces;

public interface ICheckoutOperationRepository
{
    IQueryable<CheckoutOperation> Query();
    Task AddAsync(CheckoutOperation operation, CancellationToken ct);
    Task SaveAsync(CancellationToken ct);
}
