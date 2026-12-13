using Application.Commands;
using Application.Capabilities.Customer;
using Application.Common;
using Application.Dtos;
using Application.Interfaces;
using Common;
using MediatR;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using OnlineShop.Application.Interfaces;
using OnlineShop.Domain.Entities;
using OnlineShop.Domain.Interfaces;



    public class OrderCommandHandler(
            IOrderRepository _repo,
            IOrderItemRepository _itemRepo,
            IBackgroundJobService _jobService,
            IHttpContextAccessor _accessor,
            IDiscountCodeRepository _dcRepo,
            ICartRepository _cartRepo,
            CustomerOrderCreation _checkout,
            ICheckoutOperationRepository _checkoutLedger) :
        IRequestHandler<CheckoutCartCommand, ServiceResult<OrderIdDto>>,
        IRequestHandler<DeleteOrderCommand, ServiceResult<IdDto>>,
        IRequestHandler<DeleteOrderItemCommand, ServiceResult<IdDto>>,
        IRequestHandler<ActiveOrderCommand, ServiceResult<IdDto>>,
        IRequestHandler<ActiveOrderItemCommand, ServiceResult<IdDto>>,
        IRequestHandler<AddOrderItemCommand, ServiceResult<IdDto>>,
        IRequestHandler<RemoveOrderItemCommand, ServiceResult<IdDto>>,
        IRequestHandler<ConfirmOrderCommand, ServiceResult<IdDto>>,
        IRequestHandler<PayOrderCommand, ServiceResult<IdDto>>,
        IRequestHandler<CancelOrderCommand, ServiceResult<IdDto>>,
        IRequestHandler<ShipOrderCommand, ServiceResult<IdDto>>,
        IRequestHandler<DeliverOrderCommand, ServiceResult<IdDto>>,
        IRequestHandler<ApplyDiscountCodeCommand, ServiceResult<IdDto>>,
        IRequestHandler<RemoveDiscountCodeCommand, ServiceResult<IdDto>>
    {


    // Managed MCP reservations are immutable from legacy mutation paths until 06C.
    private Task<bool> IsManaged(int orderId, CancellationToken ct) =>
        _checkoutLedger.Query().AnyAsync(o => o.OrderId == orderId, ct);

    public async Task<ServiceResult<OrderIdDto>> Handle(CheckoutCartCommand request, CancellationToken cancellationToken)
    {
        var userId = _accessor.HttpContext.GetUserId();
        if (userId == null) return ServiceResult<OrderIdDto>.Unauthorized();
        // Existing human storefront POST; amount fields retained in DTO for compatibility, never trusted.
        var result = await _checkout.CreateFromHumanStorefront(userId.Value, request.ShippingAddressId,
            request.ShippingMethodId, request.PaymentMethodId, request.DiscountCode, cancellationToken);
        if (result.Error != null || result.OrderId == null)
            return ServiceResult<OrderIdDto>.Failed(result.Error ?? "checkout_failed");
        var orderId = result.OrderId.Value;
        _jobService.Schedule<IOrderJobService>(job => job.DeleteOrderAfter15Min(orderId, userId.Value), TimeSpan.FromMinutes(15));
        return ServiceResult<OrderIdDto>.Ok(new OrderIdDto { OrderId = orderId });
    }

        public async Task<ServiceResult<IdDto>> Handle(DeleteOrderCommand request, CancellationToken cancellationToken)
        {
            var userId = _accessor.HttpContext.GetUserId();
            if (userId == null)
                return ServiceResult<IdDto>.Unauthorized();
            var order = await _repo.GetByIdAsync(request.Id);
            if (order == null)
                return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");
            order.Delete(userId.Value);
        await _repo.SaveChangesAsync(cancellationToken);
            return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
        }
        public async Task<ServiceResult<IdDto>> Handle(DeleteOrderItemCommand request, CancellationToken cancellationToken)
    {
        var userId = _accessor.HttpContext.GetUserId();
        if (userId == null)
            return ServiceResult<IdDto>.Unauthorized();
        var order = await _itemRepo.GetByIdAsync(request.Id);
        if (order == null)
            return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
        if (await IsManaged(order.OrderId, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");
        order.Delete(userId.Value);
        await _itemRepo.SaveChangesAsync(cancellationToken);
        return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
    }
        public async Task<ServiceResult<IdDto>> Handle(ActiveOrderCommand request, CancellationToken cancellationToken)
    {
        var userId = _accessor.HttpContext.GetUserId();
        if (userId == null)
            return ServiceResult<IdDto>.Unauthorized();
        var order = await _repo.GetByIdAsync(request.Id);
        if (order == null)
            return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");

        order.SetActive(request.IsActive, userId.Value);
        await _repo.SaveChangesAsync(cancellationToken);

        return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
    }
        public async Task<ServiceResult<IdDto>> Handle(ActiveOrderItemCommand request, CancellationToken cancellationToken)
    {
        var userId = _accessor.HttpContext.GetUserId();
        if (userId == null)
            return ServiceResult<IdDto>.Unauthorized();
        var orderItem = await _itemRepo.GetByIdAsync(request.Id);
        if (orderItem == null)
            return ServiceResult<IdDto>.Failed("این کالا در سفارش پیدا نشد.");
        if (await IsManaged(orderItem.OrderId, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");

        orderItem.SetActive(!orderItem.IsActive, userId.Value);
        await _itemRepo.SaveChangesAsync(cancellationToken);

        return ServiceResult<IdDto>.Ok(new IdDto { Id = orderItem.Id });
    }
        public async Task<ServiceResult<IdDto>> Handle(AddOrderItemCommand request, CancellationToken cancellationToken)
        {
            var userId = _accessor.HttpContext.GetUserId();
            if (userId == null)
                return ServiceResult<IdDto>.Unauthorized();
            if (await IsManaged(request.OrderId, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");
            var result = await _repo.AddItemToOrderAsync(request.OrderId, request.ProductOfferId, request.Quantity, userId.Value);
            if (result == null) return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            await _repo.SaveChangesAsync(cancellationToken);
            return ServiceResult<IdDto>.Ok(new IdDto { Id = result.Id });
        }
        public async Task<ServiceResult<IdDto>> Handle(RemoveOrderItemCommand request, CancellationToken cancellationToken)
        {
            var userId = _accessor.HttpContext.GetUserId();
            if (userId == null)
                return ServiceResult<IdDto>.Unauthorized();
            var order = await _repo.GetOrderWithItemsAsync(request.OrderId);
            if (order == null) return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");

            order.RemoveItem(request.ProductId, userId.Value);

            await _repo.SaveChangesAsync(cancellationToken);
            return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
        }
        public async Task<ServiceResult<IdDto>> Handle(ConfirmOrderCommand request, CancellationToken cancellationToken)
        {
            var userId = _accessor.HttpContext.GetUserId();
            if (userId == null)
                return ServiceResult<IdDto>.Unauthorized();
            var order = await _repo.GetOrderWithItemsAsync(request.OrderId);
            if (order == null)
                return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");

            order.Confirm(userId.Value);

            await _repo.SaveChangesAsync(cancellationToken);
            return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
        }
        public async Task<ServiceResult<IdDto>> Handle(PayOrderCommand request, CancellationToken cancellationToken)
        {
            var userId = _accessor.HttpContext.GetUserId();
            if (userId == null)
                return ServiceResult<IdDto>.Unauthorized();
            var order = await _repo.GetByIdAsync(request.OrderId);
            if (order == null) return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");

            order.Pay(userId.Value);
            var cart = await _cartRepo.GetUserCartAsync(userId.Value);
            await _cartRepo.ClearCartAsync(userId.Value);

            await _repo.SaveChangesAsync(cancellationToken);
            return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
        }
        public async Task<ServiceResult<IdDto>> Handle(CancelOrderCommand request, CancellationToken cancellationToken)
        {
            var userId = _accessor.HttpContext.GetUserId();
            if (userId == null)
                return ServiceResult<IdDto>.Unauthorized();
            var order = await _repo.GetByIdAsync(request.OrderId);
            if (order == null) return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");
            order.Cancel(userId.Value);
            await _repo.SaveChangesAsync(cancellationToken);
            return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
        }
        public async Task<ServiceResult<IdDto>> Handle(ShipOrderCommand request, CancellationToken cancellationToken)
        {
            var userId = _accessor.HttpContext.GetUserId();
            if (userId == null)
                return ServiceResult<IdDto>.Unauthorized();
            var order = await _repo.GetByIdAsync(request.OrderId);
            if (order == null) return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");
            order.Ship(userId.Value);
            await _repo.SaveChangesAsync(cancellationToken);
            return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });

        }
        public async Task<ServiceResult<IdDto>> Handle(DeliverOrderCommand request, CancellationToken cancellationToken)
        {
            var userId = _accessor.HttpContext.GetUserId();
            if (userId == null)
                return ServiceResult<IdDto>.Unauthorized();
            var order = await _repo.GetByIdAsync(request.OrderId);
            if (order == null) return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");
            order.Deliver(userId.Value);
            await _repo.SaveChangesAsync(cancellationToken);
            return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
        }
        public async Task<ServiceResult<IdDto>> Handle(ApplyDiscountCodeCommand request, CancellationToken cancellationToken)
        {
            var order = await _repo.GetByIdAsync(request.OrderId);
            if (order == null)
                return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");

            var discount = await _dcRepo.GetByIdAsync(request.DiscountCodeId);
            if (discount == null || !discount.IsValid)
                return ServiceResult<IdDto>.Failed("کد تخفیف معتبر نیست؛ ممکن است منقضی شده یا ظرفیت آن تمام شده باشد.");

            // صدا زدن متد درست و ارسال currentUserId
            order.ApplyDiscountCode(discount, request.CurrentUserId);
            discount.Use(request.CurrentUserId);

            await _repo.SaveChangesAsync(cancellationToken);
            await _dcRepo.SaveChangesAsync(cancellationToken);

            return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
        }
        public async Task<ServiceResult<IdDto>> Handle(RemoveDiscountCodeCommand request, CancellationToken cancellationToken)
        {
            var order = await _repo.GetByIdAsync(request.OrderId);
            if (order == null)
                return ServiceResult<IdDto>.Failed("سفارش موردنظر پیدا نشد.");
            if (await IsManaged(order.Id, cancellationToken)) return ServiceResult<IdDto>.Failed("managed_checkout");
            order.RemoveDiscountCode(request.CurrentUserId);
            await _repo.SaveChangesAsync(cancellationToken);
            return ServiceResult<IdDto>.Ok(new IdDto { Id = order.Id });
        }
    }  
 