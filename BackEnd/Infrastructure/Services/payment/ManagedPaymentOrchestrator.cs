using Application.Capabilities.Customer;
using Microsoft.Extensions.DependencyInjection;

namespace Infrastructure.Services.payment;

// No transaction or tracked entity crosses a network call. The HTTP response is a safe
// projection; a dispatch claim, authority, merchant hash and reference never leave this service.
public sealed record HumanPaymentResult(string? Error, ManagedPaymentReceipt? Receipt, string? PaymentUrl = null);

public sealed class ManagedPaymentOrchestrator(IServiceScopeFactory scopes, ManagedZarinpalGateway gateway)
{
    private async Task<T> Phase<T>(Func<ManagedCheckoutPayment, Task<T>> action)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<ManagedCheckoutPayment>());
    }

    // Retrying a local idempotent record is safe; never re-send the provider Request.
    private async Task<ManagedPaymentResult> Persist(Func<ManagedCheckoutPayment, CancellationToken, Task<ManagedPaymentResult>> action, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var result = await Phase(service => action(service, ct));
            if (result.Error is not ("checkout_conflict" or "outcome_unknown") || attempt == 2 || ct.IsCancellationRequested)
                return result;
        }
        throw new InvalidOperationException("Unreachable persistence retry state.");
    }

    public Task<ManagedPaymentViewResult> View(int actor, Guid id, ManagedZarinpalSettings settings, CancellationToken ct) =>
        Phase(service => service.View(actor, id, settings.Identity, ct));

    public async Task<HumanPaymentResult> Start(int actor, Guid id, string revision, ManagedZarinpalSettings settings, CancellationToken ct)
    {
        var claim = await Phase(service => service.Begin(actor, id, settings.Identity, ct, revision));
        if (claim.Error != null || !claim.Dispatch) return Project(settings, claim, allowHandoff: true);
        // Once the winning claim has committed, never repeat Request, even if a browser disconnects.
        // Complete the bounded outbound/record phases independently of request cancellation.
        using var outbound = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var answer = await gateway.Request(settings, claim, outbound.Token);
        using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var recorded = await Persist((service, token) => service.RecordRequest(actor, id, claim.Receipt!.AttemptId, settings.Identity, answer, token), persist.Token);
        if (recorded.Error != null)
            return new("outcome_unknown", null);
        // Re-read in a fresh transaction; do not hand off an expired or changed reservation.
        var current = await Phase(service => service.Begin(actor, id, settings.Identity, persist.Token, revision));
        if (current.Dispatch) throw new InvalidOperationException("Unexpected repeat dispatch.");
        return Project(settings, current, allowHandoff: true);
    }

    public async Task<HumanPaymentResult> Verify(int actor, Guid id, string revision, ManagedZarinpalSettings settings, CancellationToken ct)
    {
        var claim = await Phase(service => service.ReadStoredVerification(actor, id, revision, settings.Identity, ct));
        if (claim.Error != null || !claim.Dispatch) return Project(settings, claim, allowHandoff: false);
        using var outbound = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        var answer = await gateway.Verify(settings, claim, outbound.Token);
        using var persist = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = await Persist((service, token) => service.RecordVerification(actor, id, claim.Receipt!.AttemptId,
            claim.Authority!, settings.Identity, answer, token), persist.Token);
        if (result.Error != null) return new("outcome_unknown", null);
        return Project(settings, result, allowHandoff: false);
    }

    private static HumanPaymentResult Project(ManagedZarinpalSettings settings, ManagedPaymentResult result, bool allowHandoff)
    {
        var url = allowHandoff && result.Error == null && result.Receipt?.State == "awaiting_payment" &&
            settings.ValidAuthority(result.Authority) ? settings.StartPay(result.Authority!).AbsoluteUri : null;
        return new(result.Error, result.Receipt, url);
    }
}
