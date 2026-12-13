using System.Net.Http.Json;
using System.Text.Json;
using Application.Capabilities.Customer;

namespace Infrastructure.Services.payment;

// This adapter is not exposed by an endpoint in 06C1. The next phase must source settings
// from trusted operator configuration and only dispatch after the committed ledger claim.
public sealed class ManagedZarinpalSettings
{
    private ManagedZarinpalSettings(string profile, Guid merchant, string methodCode, Uri storefront)
    {
        Profile = profile;
        Merchant = merchant;
        Identity = ManagedGatewayIdentity.Create(profile, merchant, methodCode);
        Storefront = storefront;
    }
    public string Profile { get; }
    public Guid Merchant { get; }
    public ManagedGatewayIdentity Identity { get; }
    public Uri Storefront { get; }
    public Uri GatewayOrigin => new(Profile == "sandbox" ? "https://sandbox.zarinpal.com/" : "https://payment.zarinpal.com/");
    public static ManagedZarinpalSettings Create(string profile, Guid merchant, string methodCode, Uri storefront)
    {
        if (!storefront.IsAbsoluteUri || storefront.Scheme != "https" || storefront.UserInfo.Length != 0 ||
            storefront.AbsolutePath != "/" || storefront.Query.Length != 0 || storefront.Fragment.Length != 0)
            throw new ArgumentException("Exact HTTPS storefront origin required.");
        return new(profile, merchant, methodCode, storefront);
    }
    public bool ValidAuthority(string? authority) => ManagedCheckoutPayment.ValidAuthority(authority) &&
        authority![0] == (Profile == "sandbox" ? 'S' : 'A');
    public Uri StartPay(string authority)
    {
        if (!ValidAuthority(authority)) throw new ArgumentException("Invalid gateway authority.");
        return new(GatewayOrigin, "pg/StartPay/" + authority);
    }
}

// Strict managed adapter; legacy storefront IPaymentGateway remains unchanged.
// Do not auto-retry Request. Every unusable result is unknown, not proof of failure.
public sealed class ManagedZarinpalGateway(HttpClient http)
{
    private const int MaxResponseBytes = 16 * 1024;
    private static bool ValidDispatch(ManagedZarinpalSettings settings, ManagedPaymentResult claim) =>
        claim.Error == null && claim.Dispatch && claim.MerchantHash == settings.Identity.MerchantHash && claim.Receipt is { AmountRial: > 0 and <= int.MaxValue, Currency: "IRR" } r &&
        r.OperationId != Guid.Empty && r.AttemptId != Guid.Empty && r.OrderId > 0 &&
        ManagedPaymentMoney.TryRial(r.AmountToman, out var exact) && exact == r.AmountRial;

    public async Task<ManagedGatewayRequestResult> Request(ManagedZarinpalSettings settings,
        ManagedPaymentResult claim, CancellationToken ct)
    {
        if (!ValidDispatch(settings, claim) || claim.Receipt!.State != "starting" || claim.Authority != null)
            throw new ArgumentException("A fresh durable dispatch claim is required.");
        var receipt = claim.Receipt!;
        var callback = new Uri(settings.Storefront, "/auth/managed-payment-callback?id=" + receipt.OperationId.ToString("D"));
        var result = await Post(settings, "request.json", new
        {
            merchant_id = settings.Merchant.ToString("D"),
            amount = receipt.AmountRial,
            currency = "IRR",
            callback_url = callback.AbsoluteUri,
            description = "Rooshak order " + receipt.OrderId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            metadata = new { order_id = receipt.AttemptId.ToString("D") }
        }, ct);
        if (result is not { } data || !Code(data, out var code) || code != 100 ||
            !data.TryGetProperty("authority", out var authority) || authority.ValueKind != JsonValueKind.String ||
            !settings.ValidAuthority(authority.GetString())) return new((string?)null);
        return new(authority.GetString());
    }

    public async Task<ManagedGatewayVerifyResult> Verify(ManagedZarinpalSettings settings,
        ManagedPaymentResult claim, CancellationToken ct)
    {
        if (!ValidDispatch(settings, claim) || claim.Receipt!.State is not ("awaiting_payment" or "unknown") ||
            !settings.ValidAuthority(claim.Authority)) throw new ArgumentException("Exact stored authority and amount required.");
        var result = await Post(settings, "verify.json", new
        {
            merchant_id = settings.Merchant.ToString("D"),
            amount = claim.Receipt!.AmountRial,
            authority = claim.Authority
        }, ct);
        if (result is not { } data || !Code(data, out var code) || code is not (100 or 101) ||
            !data.TryGetProperty("ref_id", out var reference)) return new((string?)null);
        var value = reference.ValueKind switch
        {
            JsonValueKind.String => reference.GetString(),
            JsonValueKind.Number => reference.GetRawText(),
            _ => null
        };
        return new(ManagedCheckoutPayment.ValidReference(value) ? value : null);
    }

    private static bool Code(JsonElement data, out int code)
    {
        code = 0;
        return data.TryGetProperty("code", out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out code);
    }

    private static bool UniqueProperties(JsonElement obj)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        return obj.EnumerateObject().All(p => names.Add(p.Name));
    }

    private async Task<JsonElement?> Post(ManagedZarinpalSettings settings, string action, object payload, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var token = timeout.Token;
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(settings.GatewayOrigin, "pg/v4/payment/" + action))
            {
                Content = JsonContent.Create(payload)
            };
            request.Headers.Accept.ParseAdd("application/json");
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxResponseBytes) return null;
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(chunk.AsMemory(), token)) != 0)
            {
                if (buffer.Length + read > MaxResponseBytes) return null;
                buffer.Write(chunk, 0, read);
            }
            using var document = JsonDocument.Parse(buffer.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !UniqueProperties(root) ||
                !root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array || errors.GetArrayLength() != 0 ||
                !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object || !UniqueProperties(data))
                return null;
            return data.Clone();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            // No response body, card data, authority, merchant secret or exception details in logs.
            return null;
        }
    }
}
