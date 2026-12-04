using Microsoft.AspNetCore.Mvc;
using NetRatel.API.Middleware;
using NetRatel.API.Services;
using NetRatel.Application.Operations;
using NetRatel.Application.Presence;

namespace NetRatel.API.Endpoints.Client;

/// <summary>Preserves signed presence reads and reports unavailable V2 inventory operations.</summary>
public static class McpOperatorRemoteSupportEndpoints
{
    private const string Tool = "netratel_remote_support_v2";

    public static IEndpointRouteBuilder MapMcpOperatorRemoteSupportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v2/mcp/operator/agents/{tenantId:int}/{agentId:guid}/remote-support")
            .WithTags("MCP Operator Remote Support").RequireAuthorization("M2MOnly");
        group.MapGet("/{operation}", ReadAsync);
        group.MapPost("/refresh-inventory/preview", RetiredRefreshAsync);
        group.MapPost("/refresh-inventory/confirm", RetiredRefreshAsync);
        return app;
    }

    private static async Task<IResult> ReadAsync(int tenantId, Guid agentId, string operation,
        HttpContext http, IHostEnvironment environment, IMcpOperatorRouteAdmission admission,
        [FromServices] IClientPresenceRouter presence, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        if (operation is not ("presence" or "capabilities" or "inventory")) return Results.NotFound();
        var (context, failure) = await AdmitAsync(operation, tenantId, agentId, http, environment, admission, cancellationToken);
        if (failure is not null) return failure;
        if (operation != "presence") return Failure("remote_support_upgrade_required", context!);

        try
        {
            await admission.RecordAcceptedAsync(context!.Request, cancellationToken);
            var snapshot = await presence.GetSnapshotAsync(new(tenantId, agentId), cancellationToken);
            return Results.Ok(new { tenantId, agentId, status = snapshot.Status.ToString(), context.CorrelationId });
        }
        catch (McpOperatorAdmissionRejectedException rejection) { return Failure(rejection.FailureCode, context!); }
    }

    private static async Task<IResult> RetiredRefreshAsync(int tenantId, Guid agentId, HttpContext http,
        IHostEnvironment environment, IMcpOperatorRouteAdmission admission, CancellationToken cancellationToken)
    {
        http.Response.Headers.CacheControl = "no-store";
        var (context, failure) = await AdmitAsync("refresh_inventory", tenantId, agentId, http, environment, admission, cancellationToken);
        return failure ?? Failure("remote_support_upgrade_required", context!);
    }

    private static async Task<(Context? Context, IResult? Failure)> AdmitAsync(string operation, int tenantId, Guid agentId,
        HttpContext http, IHostEnvironment environment, IMcpOperatorRouteAdmission admission, CancellationToken cancellationToken)
    {
        var scope = operation == "refresh_inventory" ? "netratel.mcp.execute" : "netratel.mcp.observe";
        var fallback = new Context(null!, operation, scope, http.TraceIdentifier, tenantId, agentId);
        if (!http.TryGetMcpOperatorDelegation(out var delegated) || delegated is null)
            return (null, Failure("delegated_identity_required", fallback));
        if (!McpOperatorRuntimeEnvironment.TryResolve(environment, out var targetEnvironment, out var instance) ||
            tenantId <= 0 || agentId == Guid.Empty || delegated.Instance != instance || delegated.Tool != Tool ||
            delegated.Operation != operation || delegated.TenantId != tenantId || delegated.AgentId != agentId ||
            string.IsNullOrWhiteSpace(delegated.Resource) || string.IsNullOrWhiteSpace(delegated.CorrelationId))
            return (null, Failure("delegated_identity_invalid", fallback));
        var identity = delegated.Identity;
        var request = new McpOperatorRouteAccessRequest(targetEnvironment,
            new McpOperatorPrincipal(identity.Subject, identity.ClientId, identity.AuthorizedParty,
                identity.Groups.ToHashSet(StringComparer.Ordinal), identity.Roles.ToHashSet(StringComparer.Ordinal),
                identity.Scopes.ToHashSet(StringComparer.Ordinal), delegated.ServicePrincipal),
            delegated.ServicePrincipal, delegated.Resource, delegated.Instance, Tool, operation, tenantId, agentId,
            new HashSet<string>([scope], StringComparer.Ordinal), delegated.CorrelationId, delegated.RequestId,
            TargetOnline: true, CapabilityAvailable: true);
        var evaluated = await admission.EvaluateAsync(request, cancellationToken);
        var context = new Context(request, operation, scope, delegated.CorrelationId, tenantId, agentId);
        return evaluated.Decision.IsAllowed ? (context, null) : (null, Failure(evaluated.Decision.FailureCode ?? "target_policy_missing", context));
    }

    private static IResult Failure(string code, Context context)
    {
        var status = code switch
        {
            "delegated_identity_required" or "delegated_identity_invalid" => 401,
            "remote_support_upgrade_required" => 410,
            _ => 403
        };
        return Results.Problem(statusCode: status, title: "Remote Support operation did not complete.",
            extensions: new Dictionary<string, object?>
            {
                ["success"] = false,
                ["failure"] = new { code, layer = status == 401 ? "delegation" : status == 403 ? "policy" : "upstream",
                    retryable = false, requiredScopes = new[] { context.Scope },
                    requiredOperation = $"{Tool}/{context.Operation}",
                    remediation = code == "remote_support_upgrade_required"
                        ? "Use Fleet to check attended Remote Support availability and Windows sessions."
                        : "Use signed operator delegation with the required scope and current target policy." },
                ["correlationId"] = context.CorrelationId
            });
    }

    private sealed record Context(McpOperatorRouteAccessRequest Request, string Operation, string Scope, string CorrelationId, int TenantId, Guid AgentId);
}
