using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using NetRatel.API.Endpoints;
using NetRatel.API.Endpoints.Client;
using NetRatel.API.Endpoints.Monitoring;
using NetRatel.API.Endpoints.SystemPairing;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Security.M2M;
using NetRatel.API.Services.Orchestration;
using NetRatel.Infrastructure.Identity.Authorization;

namespace NetRatel.API.OpenApi;

/// <summary>Defines the generated NetRatel API reference and its operation metadata.</summary>
public static partial class NetRatelOpenApiCatalog
{
    private static readonly HashSet<string> DefaultAuthenticatedSchemes = ["Bearer", "LocalSession", "IntegrationCredential"];
    private static readonly HashSet<string> InteractiveAccountSchemes = ["Bearer", "LocalSession"];
    private static readonly HashSet<string> ManagedOperationSchemes = ["Bearer", "LocalSession", "IntegrationCredential", "M2M"];
    private static readonly HashSet<string> M2MSchemes = ["M2M"];
    private static readonly HashSet<string> ManagedServiceSchemes = [ServiceIdentityAuthenticationHandler.SchemeName];
    private static readonly HashSet<string> OrchestrationSchemes = [ServiceIdentityAuthenticationHandler.SchemeName];
    private static readonly HashSet<string> AgentSchemes = ["Agent"];
    private static readonly HashSet<string> MachineTokenSchemes = ["MachineToken"];
    private static readonly HashSet<string> LocalSessionSchemes = ["LocalSession"];
    private static readonly HashSet<string> ArtifactUploadSchemes = ["Bearer", "LocalSession", "M2M"];
    private static readonly HashSet<string> ArtifactDownloadSchemes = ["Bearer", "LocalSession", "M2M", "Agent"];
    private static readonly IReadOnlyDictionary<string, HashSet<string>> PolicySchemes =
        new Dictionary<string, HashSet<string>>(StringComparer.Ordinal)
        {
            ["M2MOnly"] = M2MSchemes,
            [OrchestrationManagedAuthorization.ReadPolicy] = OrchestrationSchemes,
            [OrchestrationManagedAuthorization.InvokePolicy] = OrchestrationSchemes,
            ["AgentAccess"] = AgentSchemes,
            ["AgentGatewayAccess"] = AgentSchemes,
            ["MachineTokenApi"] = MachineTokenSchemes,
            ["AiAgentSelfStatus"] = ["Bearer", "LocalSession", "IntegrationCredential", "M2M", "MachineToken"],
            ["HttpHostSelfStatus"] = ["M2M", ServiceIdentityAuthenticationHandler.SchemeName],
            ["LocalUser"] = LocalSessionSchemes,
            ["InteractiveAccount"] = InteractiveAccountSchemes,
            [AgentFileGatewayEndpoints.EntryMutationPolicy] = InteractiveAccountSchemes,
            ["ClientArtifactsUpload"] = ArtifactUploadSchemes,
            ["HealthRead"] = ArtifactUploadSchemes,
            ["ClientArtifactsDownload"] = ArtifactDownloadSchemes,

            // These policies use the default selector and an effective-access
            // requirement. An opaque API credential is therefore an intentional
            // alternative, constrained by its durable grant tuple.
            ["InstanceAdministrator"] = DefaultAuthenticatedSchemes,
            ["AccessAdministration"] = DefaultAuthenticatedSchemes,
            ["TenantAdministrator"] = DefaultAuthenticatedSchemes,
            ["ClientManager"] = DefaultAuthenticatedSchemes,
            ["TelemetryReader"] = DefaultAuthenticatedSchemes,
            ["SoftwareInventoryDiscovery"] = DefaultAuthenticatedSchemes,
            ["TerminalOperator"] = DefaultAuthenticatedSchemes,
            ["TerminalSessionAccess"] = DefaultAuthenticatedSchemes,
            ["RemoteSupportOperator"] = DefaultAuthenticatedSchemes,
            [AgentRemoteSupportV3Endpoints.AuthorizationPolicy] = InteractiveAccountSchemes,
            ["ScriptEditor"] = DefaultAuthenticatedSchemes,
            [ScriptLibraryAuthorization.PolicyName] = DefaultAuthenticatedSchemes,
            ["AuditReader"] = DefaultAuthenticatedSchemes,
            ["EventDeliveryManager"] = DefaultAuthenticatedSchemes,
            ["CommandOperator"] = DefaultAuthenticatedSchemes,
            ["FileReader"] = DefaultAuthenticatedSchemes,
            ["FileWriter"] = DefaultAuthenticatedSchemes,
            ["FileDeleter"] = DefaultAuthenticatedSchemes,
            ["ArtifactPublisher"] = DefaultAuthenticatedSchemes,
            ["McpOperatorPolicyAdmin"] = DefaultAuthenticatedSchemes,
            [JobEndpoints.ScheduleAccessPolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.ReadPolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.ManagePolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.AcknowledgePolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.ClearPolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.BypassPolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.ReadOrManagePolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.PermissionsSummaryPolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.DiscoveryPolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.ResourceAccountPolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.MetricsResourceReadPolicy] = DefaultAuthenticatedSchemes,
            [MonitoringAuthorization.TelemetryResourceReadPolicy] = DefaultAuthenticatedSchemes,
            [SensorEndpoints.DiscoveryPolicy] = DefaultAuthenticatedSchemes,
            [NetRatelPermissions.SensorRead] = DefaultAuthenticatedSchemes,
            [NetRatelPermissions.SensorManage] = DefaultAuthenticatedSchemes,
            [NetRatelPermissions.SensorRun] = DefaultAuthenticatedSchemes,
            [NetRatelPermissions.SensorTargetPolicyManage] = DefaultAuthenticatedSchemes,

            [ClientMetadataAuthorization.ReadPolicy] = DefaultAuthenticatedSchemes,
            [ClientMetadataAuthorization.WritePolicy] = DefaultAuthenticatedSchemes,
            [ClientMetadataAuthorization.EnrollmentPolicy] = DefaultAuthenticatedSchemes,
            [ClientMetadataAuthorization.DeletePolicy] = DefaultAuthenticatedSchemes,
            [NetclawAuthorization.ReadPolicy] = DefaultAuthenticatedSchemes,
            [NetclawAuthorization.ManagePolicy] = DefaultAuthenticatedSchemes,
            [NetclawAuthorization.SecretUsePolicy] = DefaultAuthenticatedSchemes,
            [NetclawAuthorization.ConnectionAdminPolicy] = DefaultAuthenticatedSchemes,
            [NetclawAuthorization.DiscoveryPolicy] = DefaultAuthenticatedSchemes,
            // M2M authenticates the relay only; verified exact-operation caller
            // delegation and current account grants remain mandatory.
            [ManagedOperationAuthorization.PolicyName] = ManagedOperationSchemes,
            [McpOperatorFileAuthorization.PolicyName] = ManagedOperationSchemes,

            // Administrative assertions deliberately do not accept a delegated
            // integration credential, even though they use the default selector.
            ["Operator"] = InteractiveAccountSchemes,
            ["OperationsLogAccess"] = InteractiveAccountSchemes,
            ["RealtimeAccess"] = InteractiveAccountSchemes,
            ["ClientArtifactsWrite"] = InteractiveAccountSchemes
        };

    public static Task TransformOperationAsync(
        OpenApiOperation operation,
        OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var description = context.Description;
        var path = description.RelativePath ?? string.Empty;
        var document = context.Document ?? throw new InvalidOperationException("OpenAPI operation transformation requires a document.");
        DescribeOperation(operation, description, document);
        operation.OperationId = $"{(description.HttpMethod ?? "operation").ToLowerInvariant()}_{Normalize(path)}";

        var metadata = description.ActionDescriptor.EndpointMetadata;
        if (metadata?.OfType<PairingSetupAuthenticationMetadata>().Any() == true)
        {
            operation.Security = [new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(PairingEndpoints.SetupAuthenticationScheme, document)] = []
            }];
            return Task.CompletedTask;
        }
        if (metadata?.OfType<IAllowAnonymous>().Any() == true)
        {
            operation.Security = [];
            return Task.CompletedTask;
        }

        var authorization = metadata?.OfType<IAuthorizeData>().ToArray() ?? [];
        var supportedSchemes = ResolveSupportedSchemes(authorization);
        operation.Security = supportedSchemes.Select(scheme => new OpenApiSecurityRequirement
        {
            [new OpenApiSecuritySchemeReference(scheme, document)] = []
        }).ToList();
        return Task.CompletedTask;
    }

    private static IReadOnlyList<string> ResolveSupportedSchemes(IReadOnlyCollection<IAuthorizeData> authorization)
    {
        if (authorization.Count == 0)
        {
            // The fallback policy is administrator-only and does not establish
            // the effective-access boundary required for delegated credentials.
            return Ordered(InteractiveAccountSchemes);
        }

        HashSet<string>? intersection = null;
        foreach (var requirement in authorization)
        {
            var allowed = string.IsNullOrWhiteSpace(requirement.Policy)
                // The runtime default policy rejects delegated integration and
                // managed-service credentials without an explicit access policy.
                ? InteractiveAccountSchemes
                : PolicySchemes.TryGetValue(requirement.Policy, out var schemes)
                    ? schemes
                    : throw new InvalidOperationException($"OpenAPI security metadata has no contract for authorization policy '{requirement.Policy}'.");

            if (!string.IsNullOrWhiteSpace(requirement.AuthenticationSchemes))
            {
                allowed = allowed.Intersect(
                    requirement.AuthenticationSchemes.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                    StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
            }

            intersection = intersection is null
                ? new HashSet<string>(allowed, StringComparer.Ordinal)
                : intersection.Intersect(allowed, StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
        }

        if (intersection is null || intersection.Count == 0)
        {
            throw new InvalidOperationException("OpenAPI security metadata has no authentication scheme that satisfies every authorization requirement.");
        }

        return Ordered(intersection);
    }

    private static IReadOnlyList<string> Ordered(IEnumerable<string> schemes) => schemes
        .OrderBy(scheme => scheme, StringComparer.Ordinal)
        .ToArray();

    private static string Normalize(string path) => string.Concat(path.Select(character => char.IsLetterOrDigit(character) ? char.ToLowerInvariant(character) : '_'))
        .Trim('_')
        .Replace("__", "_", StringComparison.Ordinal);
}
