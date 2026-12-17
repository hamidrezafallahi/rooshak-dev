using OnlineShop.Domain.Entities;

namespace Application.Common.Interfaces;

public enum PaymentProviderKind { SmartCardTransfer, OnlineBankGateway }
public enum PaymentEnvironment { Test, Live }
public enum PaymentProviderFieldType { Text, Secret, Boolean, Choice, Integer }
public sealed record PaymentProviderField(string Key, PaymentProviderFieldType Type, bool Required,
    IReadOnlyList<string>? Choices = null);
public sealed record PaymentProviderCapabilities(bool Create, bool Verify, bool Inquiry, bool Cancel,
    bool SignedWebhook, bool Simulation, bool FeePayer, bool ManagedCheckout);
public sealed record PaymentProvider(string Code, PaymentProviderKind Kind,
    PaymentProviderCapabilities Capabilities, IReadOnlyList<PaymentProviderField> ConfigurationSchema);

// Server-owned metadata; credentials are resolved separately by exact version.
public sealed record PaymentProviderConfiguration(Guid Id, int Version, string ProviderCode,
    string MethodCode, string MerchantIdentity, PaymentEnvironment Environment,
    bool Enabled, decimal MinAmountToman, decimal MaxAmountToman)
{
    public bool IsValid => Id != Guid.Empty && Version > 0 &&
        !string.IsNullOrWhiteSpace(ProviderCode) && ProviderCode.Length <= 50 &&
        !string.IsNullOrWhiteSpace(MethodCode) && MethodCode.Length <= 50 &&
        !string.IsNullOrWhiteSpace(MerchantIdentity) && MerchantIdentity.Length <= 200 &&
        Enum.IsDefined(Environment) && MinAmountToman > 0 && MaxAmountToman >= MinAmountToman;
    public PaymentProviderIdentity Identity => new(ProviderCode, Id, Version, MerchantIdentity, Environment, MethodCode);
}
public sealed record PaymentProviderIdentity(string ProviderCode, Guid ConfigurationId,
    int ConfigurationVersion, string MerchantIdentity, PaymentEnvironment Environment, string MethodCode);
public sealed record PaymentAttempt(Guid Id, int PaymentId, int OrderId, string ExternalOrderId,
    PaymentProviderIdentity Identity, decimal OriginalAmountToman);
public enum ProviderPaymentState { Unknown, Pending, Paid, Cancelled, Expired, ReviewRequired }
public sealed record PaymentProviderObservation(string? ProviderPaymentId, ProviderPaymentState State,
    decimal OriginalAmountToman, decimal? PayableAmountToman, decimal? FeeToman,
    decimal? AdjustmentToman, string? Currency, DateTimeOffset? ExpiresAt,
    string? Reference, string? ConfirmationSource, bool AlreadyVerified, Uri? PaymentUrl);

// Typed adapter, never an admin-configurable HTTP client. Observations do not settle orders.
public interface IPaymentProvider
{
    PaymentProvider Descriptor { get; }
    Task<PaymentProviderObservation> CreateAsync(PaymentAttempt attempt, CancellationToken ct);
    Task<PaymentProviderObservation> VerifyAsync(PaymentAttempt attempt, string providerPaymentId, CancellationToken ct);
    Task<PaymentProviderObservation> ReconcileAsync(PaymentAttempt attempt, CancellationToken ct);
}
public sealed record ResolvedPaymentProvider(IPaymentProvider Adapter, PaymentProviderConfiguration Configuration);

public sealed class PaymentProviderResolver
{
    private readonly Dictionary<string, IPaymentProvider> adapters;
    private readonly PaymentProviderConfiguration[] configurations;
    public PaymentProviderResolver(IEnumerable<IPaymentProvider> providers,
        IEnumerable<PaymentProviderConfiguration> configurations)
    {
        adapters = providers.ToDictionary(x => x.Descriptor.Code, StringComparer.Ordinal);
        this.configurations = configurations.ToArray();
        if (this.configurations.GroupBy(x => (x.Id, x.Version)).Any(g => g.Count() != 1))
            throw new InvalidOperationException("Duplicate payment configuration version.");
    }

    public IReadOnlyList<PaymentProvider> RegisteredProviders() =>
        adapters.Values.Select(x => x.Descriptor).OrderBy(x => x.Code, StringComparer.Ordinal).ToArray();

    public ResolvedPaymentProvider? ResolveForNew(string methodCode, PaymentEnvironment environment,
        decimal? amountToman = null, bool managed = false)
    {
        var candidates = configurations.Where(x => x.Enabled && x.MethodCode == methodCode &&
            x.Environment == environment).ToArray();
        if (candidates.Length != 1) return null;
        var c = candidates[0];
        if (!c.IsValid || !adapters.TryGetValue(c.ProviderCode, out var adapter)) return null;
        var caps = adapter.Descriptor.Capabilities;
        if (!caps.Create || !caps.Verify || !caps.Inquiry || (managed && !caps.ManagedCheckout) ||
            (amountToman.HasValue && (amountToman.Value < c.MinAmountToman || amountToman.Value > c.MaxAmountToman)))
            return null;
        return new(adapter, c);
    }

    public ResolvedPaymentProvider? ResolveForNew(PaymentMethod method, PaymentEnvironment environment,
        decimal? amountToman = null, bool managed = false) =>
        method.IsActive && !method.IsDeleted && method.IsOnline
            ? ResolveForNew(method.Code, environment, amountToman, managed) : null;

    public string[] AvailableMethodCodes(PaymentEnvironment environment, bool managed = false) =>
        configurations.Select(x => x.MethodCode).Distinct(StringComparer.Ordinal)
            .Where(x => ResolveForNew(x, environment, managed: managed) != null).ToArray();

    // Disabled configurations still resolve for exact historical attempts.
    public ResolvedPaymentProvider? ResolveExisting(PaymentProviderIdentity identity)
    {
        var c = configurations.SingleOrDefault(x => x.Id == identity.ConfigurationId &&
            x.Version == identity.ConfigurationVersion);
        if (c == null || !c.IsValid || c.Identity != identity ||
            !adapters.TryGetValue(c.ProviderCode, out var adapter) ||
            !adapter.Descriptor.Capabilities.Verify || !adapter.Descriptor.Capabilities.Inquiry) return null;
        return new(adapter, c);
    }
}
