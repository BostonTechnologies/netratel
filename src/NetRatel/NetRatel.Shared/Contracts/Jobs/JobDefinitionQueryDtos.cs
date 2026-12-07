namespace NetRatel.Shared.Contracts.Jobs;

public sealed record JobDefinitionListItem(
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong Id,
    int? TenantId, string FolderPath, string Name, string? Description,
    JobScheduleActivation ScheduleActivation, bool HasTarget = true);

public sealed record JobDefinitionFolderCount(int? TenantId, string FolderPath, int Count);

public sealed record JobDefinitionTenant(int Id, string Name);

public sealed record JobDefinitionPage(IReadOnlyList<JobDefinitionListItem> Items, IReadOnlyList<JobDefinitionFolderCount> Folders,
    IReadOnlyList<JobDefinitionTenant> Tenants, bool AllTenantsAvailable, int TotalCount);

public sealed record JobDefinitionQuery(string? Search = null, ClientEnvironment? Environment = null, int Page = 0, int PageSize = 50);

public sealed record JobDefinitionReadRequest(string JobId);

public sealed record CreateInertJobDefinitionRequest(string Name, string FolderPath = "/", string? Description = null);

public sealed record UpdateJobDefinitionDescriptionRequest(string JobId, string ExpectedRevision, string Description);

public abstract record EditJobDefinitionRequest(string JobId, string ExpectedRevision);

public sealed record ChangeJobDefinitionMetadataRequest(string JobId, string ExpectedRevision,
    string? Name = null, string? FolderPath = null, string? Description = null) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record RetireJobDefinitionRequest(string JobId, string ExpectedRevision) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record LinkJobLibraryScriptRequest(string JobId, string ExpectedRevision, string ScriptId,
    string ExpectedSourceRevision, int? Ordinal = null, bool Enabled = true) : EditJobDefinitionRequest(JobId, ExpectedRevision);
