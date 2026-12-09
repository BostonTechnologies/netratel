using Microsoft.AspNetCore.Authorization;
using NetRatel.Infrastructure.Identity.Authorization;

namespace NetRatel.API.Security.Authorization;

public static class ClientMetadataAuthorization
{
    public const string ReadPolicy = "ClientMetadataRead";
    public const string WritePolicy = "ClientMetadataWrite";
    public const string EnrollmentPolicy = "ClientEnrollmentWrite";
    public const string DeletePolicy = "ClientOffboardingDelete";

    public static void AddPolicies(AuthorizationOptions options)
    {
        MonitoringFlowPermissionAuthorization.AddResourceAccountPolicy(options, ReadPolicy);
        MonitoringFlowPermissionAuthorization.AddResourceAccountPolicy(options, WritePolicy);
        MonitoringFlowPermissionAuthorization.AddResourceAccountPolicy(options, DeletePolicy);
        MonitoringFlowPermissionAuthorization.AddAnyPolicy(options, EnrollmentPolicy, NetRatelPermissions.ClientManagement, NetRatelPermissions.ClientCreate);
    }
}
