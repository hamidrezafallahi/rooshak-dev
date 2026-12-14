using Application.Common.Interfaces;
using Application.Capabilities.Customer;
using OnlineShop.Domain.Entities;
using Xunit;

namespace Application.Tests;

public sealed class PaymentProviderResolverTests
{
    private static readonly Guid ConfigId = Guid.Parse("367f91ac-10d3-4ba4-9a9d-5a6abc2f3875");
    private static PaymentProviderConfiguration Config(int version = 1, bool enabled = true,
        PaymentEnvironment environment = PaymentEnvironment.Live) =>
        new(ConfigId, version, "fixture-provider", "fixture", "merchant-fixture", environment, enabled, 1m, 100000m);

    internal static PaymentProviderResolver FixtureResolver() => new([new FixtureProvider()], [Config()]);
    private sealed class FixtureProvider : IPaymentProvider
    {
        public PaymentProvider Descriptor { get; } = new("fixture-provider", PaymentProviderKind.SmartCardTransfer,
            new(true, true, true, true, true, true, true, true), []);
        public Task<PaymentProviderObservation> CreateAsync(PaymentAttempt attempt, CancellationToken ct) => throw new NotSupportedException();
        public Task<PaymentProviderObservation> VerifyAsync(PaymentAttempt attempt, string providerPaymentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<PaymentProviderObservation> ReconcileAsync(PaymentAttempt attempt, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public void No_provider_or_configuration_is_not_a_payment_method()
    {
        Assert.Empty(new PaymentProviderResolver([], []).AvailableMethodCodes(PaymentEnvironment.Live));
        Assert.Null(new PaymentProviderResolver([], [Config()]).ResolveForNew("fixture", PaymentEnvironment.Live));
        Assert.Null(new PaymentProviderResolver([new FixtureProvider()], []).ResolveForNew("fixture", PaymentEnvironment.Live));
    }

    [Fact]
    public void New_payments_require_enabled_matching_configuration_and_eligible_amount()
    {
        var resolver = FixtureResolver();
        var method = PaymentMethod.Create("Fixture", "fixture", true, null, 1, 1);
        Assert.NotNull(resolver.ResolveForNew(method, PaymentEnvironment.Live, 1000m, true));
        Assert.Null(resolver.ResolveForNew(method, PaymentEnvironment.Test, 1000m, true));
        Assert.Null(resolver.ResolveForNew(method, PaymentEnvironment.Live, 100001m));
        method.Deactivate(1);
        Assert.Null(resolver.ResolveForNew(method, PaymentEnvironment.Live));
        Assert.Null(new PaymentProviderResolver([new FixtureProvider()], [Config(enabled:false)]).ResolveForNew("fixture", PaymentEnvironment.Live));
        Assert.Null(new PaymentProviderResolver([new FixtureProvider()], [Config(), Config(2)]).ResolveForNew("fixture", PaymentEnvironment.Live));
    }

    [Fact]
    public void Rotation_preserves_historical_identity_and_disabling_does_not_stop_reconciliation()
    {
        var old = Config(enabled:false);
        var next = Config(2);
        var resolver = new PaymentProviderResolver([new FixtureProvider()], [old, next]);
        Assert.Equal(next.Identity, resolver.ResolveForNew("fixture", PaymentEnvironment.Live)!.Configuration.Identity);
        Assert.Equal(old.Identity, resolver.ResolveExisting(old.Identity)!.Configuration.Identity);
        Assert.Null(resolver.ResolveExisting(old.Identity with { MerchantIdentity = "different" }));
        Assert.Null(resolver.ResolveExisting(old.Identity with { Environment = PaymentEnvironment.Test }));
        Assert.Null(resolver.ResolveExisting(old.Identity with { ConfigurationVersion = 3 }));
        Assert.NotEqual(ManagedGatewayIdentity.CreateBound(old.Identity).MerchantHash,
            ManagedGatewayIdentity.CreateBound(next.Identity).MerchantHash);
    }
}
