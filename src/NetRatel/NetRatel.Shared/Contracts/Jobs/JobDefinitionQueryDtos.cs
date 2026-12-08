namespace NetRatel.Shared.Contracts.Jobs;

public sealed record JobDefinitionListItem(
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong Id,
    int? TenantId, string FolderPath, string Name, string? Description,
    JobScheduleActivation ScheduleActivation, bool HasTarget = true)
{
    public bool CanManage { get; init; } = true;
}

public sealed record JobDefinitionFolderCount(int? TenantId, string FolderPath, int Count);

public sealed record JobDefinitionTenant(int Id, string Name)
{
    public bool CanManage { get; init; } = true;
}

public sealed record JobDefinitionPage(IReadOnlyList<JobDefinitionListItem> Items, IReadOnlyList<JobDefinitionFolderCount> Folders,
    IReadOnlyList<JobDefinitionTenant> Tenants, bool AllTenantsAvailable, int TotalCount);

public sealed record JobDefinitionQuery(string? Search = null, ClientEnvironment? Environment = null, int Page = 0, int PageSize = 50);

public sealed record JobDefinitionReadRequest(string JobId);

public sealed record CreateInertJobDefinitionRequest(string Name, string FolderPath = "/", string? Description = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DetailedDescriptionMarkdown { get; init; }
}

public sealed record UpdateJobDefinitionDescriptionRequest(string JobId, string ExpectedRevision, string Description);

public abstract record EditJobDefinitionRequest(string JobId, string ExpectedRevision);

public sealed record ChangeJobDefinitionMetadataRequest(string JobId, string ExpectedRevision,
    string? Name = null, string? FolderPath = null, string? Description = null) : EditJobDefinitionRequest(JobId, ExpectedRevision)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DetailedDescriptionMarkdown { get; init; }
}

public sealed record SetJobDefinitionTargetRequest(string JobId, string ExpectedRevision, JobTargetDefinition Target,
    int? ThreadCount = null, JobNodeFailurePolicy? NodeFailurePolicy = null) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record DuplicateJobDefinitionRequest(string JobId, string ExpectedRevision, string Name,
    string? FolderPath = null) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record RetireJobDefinitionRequest(string JobId, string ExpectedRevision) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record LinkJobLibraryScriptRequest(string JobId, string ExpectedRevision, string ScriptId,
    string ExpectedSourceRevision, int? Ordinal = null, bool Enabled = true) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record ChangeJobDefinitionStepRequest(string JobId, string ExpectedRevision, string StepId,
    bool? Enabled = null, int? Ordinal = null) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record RemoveJobDefinitionStepRequest(string JobId, string ExpectedRevision, string StepId) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record AddJobDefinitionParameterRequest(string JobId, string ExpectedRevision,
    AddJobParamRequest Parameter) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record ChangeJobDefinitionParameterRequest(string JobId, string ExpectedRevision, string ParameterId,
    UpdateJobParamRequest Parameter) : EditJobDefinitionRequest(JobId, ExpectedRevision);

public sealed record RemoveJobDefinitionParameterRequest(string JobId, string ExpectedRevision, string ParameterId) : EditJobDefinitionRequest(JobId, ExpectedRevision);
