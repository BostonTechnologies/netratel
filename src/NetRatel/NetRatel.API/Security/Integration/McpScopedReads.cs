using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Shared.Contracts.Access;

namespace NetRatel.API.Security.Integration;

internal static class McpScopedReads
{
    public static (string Permission, AccessResourceKind Kind)? Permission(string tool, string operation) => (tool, operation) switch
    {
        ("netratel_sensors", "permissions" or "list" or "get" or "summary" or "alerts") =>
            (NetRatelPermissions.SensorRead, AccessResourceKind.Sensor),
        ("netratel_sensors", "history" or "availability") => (NetRatelPermissions.SensorHistoryRead, AccessResourceKind.Sensor),
        ("netratel_monitoring", "series" or "summary" or "client_series") => (NetRatelPermissions.AlertRead, AccessResourceKind.Client),
        ("netratel_monitoring", "events") => (NetRatelPermissions.AlertHistoryRead, AccessResourceKind.Client),
        ("netratel_monitoring", "metrics_catalogue" or "metrics_query") => (NetRatelPermissions.MetricHistoryRead, AccessResourceKind.Client),
        _ => null
    };
}
