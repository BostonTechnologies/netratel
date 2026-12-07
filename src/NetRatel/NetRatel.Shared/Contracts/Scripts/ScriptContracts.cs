namespace NetRatel.Shared.Contracts.Scripts;

public enum ScriptDefinitionScope { Shared = 1, Tenant = 2 }

public sealed record ScriptLibraryTenant(int Id, string Name, bool CanWrite);

public sealed record ScriptLibraryAccess(bool CanReadShared, bool CanWriteShared, bool CanViewAll, IReadOnlyList<ScriptLibraryTenant> Tenants);

public sealed record CopySharedScriptRequest(int TenantId, long ExpectedSourceRevision, string? Name = null, string? FolderPath = null);

public sealed record ScriptLibraryReadRequest(string ScriptId);

public sealed record ScriptLibraryListRequest(string? AfterId = null, int Limit = 50);

public sealed record ValidateScriptSourceRequest(string Content, string ScriptType, string? ContentHash = null);

public sealed record ScriptSourceValidation(string ContentHash, int ContentBytes, string ScriptType, bool ExecutionReviewCreated = false);

public sealed record CreateLibrarySourceRequest(string Name, string ScriptType, string Content, string? ContentHash = null,
    string? FolderPath = null, string? Description = null);

public sealed record UpdateLibrarySourceRequest(string ScriptId, string ExpectedSourceRevision, string? Name = null,
    string? FolderPath = null, string? Description = null, string? Content = null, string? ScriptType = null, string? ContentHash = null);

public sealed record DeleteLibrarySourceRequest(string ScriptId, string ExpectedSourceRevision);

public sealed record CopyLibrarySourceRequest(string ScriptId, string ExpectedSourceRevision, string? Name = null, string? FolderPath = null);

public sealed record ScriptDto(
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong Id,
    string Name,
    string? FolderPath,
    string? Description,
    string? Content,
    string? ScriptType,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long SourceRevision = 1)
{
    public ScriptDefinitionScope Scope { get; init; } = ScriptDefinitionScope.Shared;
    public int? TenantId { get; init; }
    public bool CanWrite { get; init; }
}

public sealed record CreateScriptRequest(
    string Name,
    string? FolderPath,
    string? Description,
    string? Content,
    string? ScriptType)
{
    public ScriptDefinitionScope? Scope { get; init; }
    public int? TenantId { get; init; }
}

public sealed record UpdateScriptRequest(
    string? Name,
    string? FolderPath,
    string? Description,
    string? Content,
    string? ScriptType,
    long? ExpectedSourceRevision = null);

public sealed record ScriptSummaryDto(
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong Id,
    string Name,
    string? Description,
    string? ScriptType,
    string[]? Tags)
{
    public ScriptDefinitionScope Scope { get; init; } = ScriptDefinitionScope.Shared;
    public int? TenantId { get; init; }
}

public record ScriptResponse(
    [property: System.Text.Json.Serialization.JsonNumberHandling(System.Text.Json.Serialization.JsonNumberHandling.WriteAsString | System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString)] ulong Id,
    string Name,
    string FolderPath,
    string Description,
    string Content,
    string ScriptType,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    long SourceRevision = 1)
{
    public ScriptDefinitionScope Scope { get; init; } = ScriptDefinitionScope.Shared;
    public int? TenantId { get; init; }
    public bool CanWrite { get; init; }
    public string? ContentHash { get; init; }
}
