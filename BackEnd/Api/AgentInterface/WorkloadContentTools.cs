using Api.Security;
using global::Application.Capabilities.Content;
using MediatR;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using OpenIddict.Abstractions;
using OpenIddict.Validation.AspNetCore;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Api.AgentInterface;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpDraftRequest([property: JsonPropertyName("idempotency_key")] string? IdempotencyKey, ArticleDraftInput? Input);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpPublishRequest([property: JsonPropertyName("idempotency_key")] string? IdempotencyKey,
    [property: JsonPropertyName("article_id")] int ArticleId, ArticleRevisionInput? Input);
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpOperationRequest([property: JsonPropertyName("operation_key")] string? OperationKey);
public sealed record McpArticleResult(string Profile, [property: JsonPropertyName("status_code")] int StatusCode,
    JsonElement Payload, [property: JsonPropertyName("client_id")] string? ClientId, string? Resource);

/// <summary>Frozen Studio profile, deliberately no unrelated administrative tools.</summary>
public static class WorkloadContentTools
{
    public const string Profile = "content-article-mcp-v1";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false, NumberHandling = JsonNumberHandling.Strict,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 32
    };
    private static readonly (string Method, string Policy, string Scope)[] Tools =
    [
        (nameof(Health), ServiceIdentityPolicies.ReadPolicy, ServiceIdentityPolicies.ReadScope),
        (nameof(Draft), ServiceIdentityPolicies.DraftPolicy, ServiceIdentityPolicies.DraftScope),
        (nameof(Publish), ServiceIdentityPolicies.PublishPolicy, ServiceIdentityPolicies.PublishScope),
        (nameof(Operation), ServiceIdentityPolicies.ReadPolicy, ServiceIdentityPolicies.ReadScope)
    ];
    public static async Task AddAuthorizedTools(HttpContext http, McpServerPrimitiveCollection<McpServerTool> tools)
    {
        foreach (var item in Tools)
            if (await Authorize(http, item.Policy) is not null)
                tools.Add(McpServerTool.Create(typeof(WorkloadContentTools).GetMethod(item.Method)!,
                    target: null, options: new() { Services = http.RequestServices, SerializerOptions = Json }));
    }
    private static HttpContext? Http(IServiceProvider sp) => sp.GetRequiredService<IHttpContextAccessor>().HttpContext;
    private static async Task<ArticleBinding?> Authorize(HttpContext? http, string policy)
    {
        if (http is null || http.Request.Path.Value != ServiceIdentityHosting.McpPath) return null;
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        if (!config.GetValue<bool>("ContentIntegration:Enabled") || !config.GetValue<bool>("AgentInterface:ServiceEnabled")) return null;
        var auth = await http.AuthenticateAsync(OpenIddictValidationAspNetCoreDefaults.AuthenticationScheme);
        if (!auth.Succeeded || auth.Principal is not { } principal || principal.GetClaim(Claims.Subject) is not { } client) return null;
        var service = http.RequestServices.GetRequiredService<IAuthorizationService>();
        if (!(await service.AuthorizeAsync(principal, http, ServiceIdentityPolicies.ReadPolicy)).Succeeded ||
            (policy != ServiceIdentityPolicies.ReadPolicy && !(await service.AuthorizeAsync(principal, http, policy)).Succeeded)) return null;
        return new ArticleBinding(client, ServiceIdentityHosting.Resource(config));
    }
    private static CallToolResult Result(ArticleOutcome outcome, ArticleBinding? binding = null)
    {
        var payload = JsonSerializer.SerializeToElement(outcome.Payload, Json);
        var envelope = JsonSerializer.SerializeToElement(new McpArticleResult(Profile, outcome.StatusCode, payload,
            binding?.ClientId, binding?.Resource), Json);
        return new CallToolResult { IsError = outcome.StatusCode >= 400, StructuredContent = envelope,
            Content = [new TextContentBlock { Text = envelope.GetRawText() }] };
    }
    private static CallToolResult Denied() => Result(ArticleOutcome.Error(403, "scope_denied"));
    private static CallToolResult Invalid(ArticleBinding binding) => Result(ArticleOutcome.Error(422, "invalid_mcp_input"), binding);

    [McpServerTool(Name = "content_health", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(McpArticleResult))]
    [Description("Inspect authorized article capability and approval readiness, without mutating content.")]
    public static async Task<CallToolResult> Health(IServiceProvider services, CancellationToken cancellationToken)
    {
        var http = Http(services);
        var binding = await Authorize(http, ServiceIdentityPolicies.ReadPolicy);
        if (binding is null) return Denied();
        var scopes = new List<string>();
        foreach (var item in Tools.DistinctBy(x => x.Scope))
            if (await Authorize(http, item.Policy) == binding) scopes.Add(item.Scope);
        return Result(await services.GetRequiredService<ISender>().Send(
            new GetArticleIntegrationHealth(binding, scopes.ToArray()), cancellationToken), binding);
    }
    [McpServerTool(Name = "create_article_draft", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(McpArticleResult))]
    [Description("Create one inactive validated article draft using a durable draft idempotency key.")]
    public static async Task<CallToolResult> Draft(IServiceProvider services, McpDraftRequest request, CancellationToken cancellationToken)
    {
        var binding = await Authorize(Http(services), ServiceIdentityPolicies.DraftPolicy);
        if (binding is null) return Denied();
        if (request?.Input is null || !ArticleValidation.Key(request.IdempotencyKey, "draft-")) return Invalid(binding);
        return Result(await services.GetRequiredService<ISender>().Send(
            new CreateArticleDraft(binding, request.IdempotencyKey!, request.Input), cancellationToken), binding);
    }
    [McpServerTool(Name = "publish_article", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(McpArticleResult))]
    [Description("Publish the unchanged owned article with an independent, short-lived, resource and URL bound signed approval.")]
    public static async Task<CallToolResult> Publish(IServiceProvider services, McpPublishRequest request, CancellationToken cancellationToken)
    {
        var binding = await Authorize(Http(services), ServiceIdentityPolicies.PublishPolicy);
        if (binding is null) return Denied();
        if (request?.Input is null || request.ArticleId <= 0 || !ArticleValidation.Key(request.IdempotencyKey, "publish-") ||
            (request.Input.ClientId is not null && request.Input.ClientId != binding.ClientId)) return Invalid(binding);
        if (request.Input.Approval is null) return Result(ArticleOutcome.Error(403, "signed_approval_required"), binding);
        return Result(await services.GetRequiredService<ISender>().Send(new PublishArticleDraft(
            binding, request.IdempotencyKey!, request.ArticleId, request.Input with { ClientId = binding.ClientId }), cancellationToken), binding);
    }
    [McpServerTool(Name = "get_operation_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true, OutputSchemaType = typeof(McpArticleResult))]
    [Description("Retrieve only the caller's durable operation receipt. A missing receipt is not evidence that a write did not happen.")]
    public static async Task<CallToolResult> Operation(IServiceProvider services, McpOperationRequest request, CancellationToken cancellationToken)
    {
        var binding = await Authorize(Http(services), ServiceIdentityPolicies.ReadPolicy);
        if (binding is null) return Denied();
        if (request is null || !ArticleValidation.OperationKey(request.OperationKey)) return Invalid(binding);
        return Result(await services.GetRequiredService<ISender>().Send(
            new GetArticleOperation(binding, request.OperationKey!), cancellationToken), binding);
    }
}
