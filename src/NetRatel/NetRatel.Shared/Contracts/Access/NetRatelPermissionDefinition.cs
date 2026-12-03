namespace NetRatel.Shared.Contracts.Access;

public enum PermissionCategory
{
    IdentityAndAccess,
    Tenants,
    Fleet,
    Monitoring,
    Sensors,
    Automation,
    Scripts,
    Jobs,
    RemoteSupport,
    Terminal,
    Files,
    Secrets,
    Integrations
}

[Flags]
public enum PermissionAction
{
    Read = 1,
    Create = 2,
    Update = 4,
    Delete = 8,
    Execute = 16,
    Publish = 32,
    Approve = 64,
    Export = 128,
    Acknowledge = 256,
    Clear = 512,
    Silence = 1024,
    SelectTargets = 2048,
    View = 4096,
    Control = 8192,
    Use = 16384,
    Reveal = 32768,
    Manage = 65536,
    Administer = 131072
}

[Flags]
public enum PermissionScope
{
    Instance = 1,
    Tenant = 2
}

public enum PermissionSensitivity
{
    Standard,
    Privileged,
    Destructive,
    Execution,
    Secret
}

public sealed record NetRatelPermissionDefinition(
    string Id,
    string Label,
    string Description,
    PermissionCategory Category,
    PermissionAction Actions,
    PermissionSensitivity Sensitivity = PermissionSensitivity.Standard,
    PermissionScope Scopes = PermissionScope.Instance | PermissionScope.Tenant,
    IReadOnlyList<string>? Dependencies = null);
