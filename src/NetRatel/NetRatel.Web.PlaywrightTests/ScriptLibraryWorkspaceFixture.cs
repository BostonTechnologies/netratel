using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Shared.Contracts.Scripts;
using NetRatel.Web.Services.ScriptLibrary;

namespace NetRatel.Web.PlaywrightTests;

internal sealed class ScriptLibraryWorkspaceFixture : HttpMessageHandler, IHttpClientFactory
{
    private readonly List<ScriptDto> _scripts = [
        new(11, "Inventory.ps1", "/operations/", "Inventory example", "Write-Output 'inventory'", "PowerShell", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) { CanWrite = true },
        new(12, "Settings.json", "/configuration/", "Stored configuration", "{\"enabled\":true}", "Json", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow) { CanWrite = true },
        new(13, "Disk report", "/maintenance/", "Storage checks", "printf marker", "Bash", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
            { Scope = ScriptDefinitionScope.Tenant, TenantId = 3, CanWrite = true }
    ];
    public CreateScriptRequest? LastCreate { get; private set; }
    public UpdateScriptRequest? LastUpdate { get; private set; }
    public int CountNamed(string name, int? tenantId) => _scripts.Count(script => script.Name == name && script.TenantId == tenantId);
    public void Register(IServiceCollection services) => services.AddSingleton(new ScriptLibraryClient(this));
    public HttpClient CreateClient(string name) => new(this, disposeHandler: false) { BaseAddress = new Uri("https://script-fixture.invalid") };
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Get)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/scopes", StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(new ScriptLibraryAccess(true, true, true,
                    [new(3, "Visual fixture", true), new(73, "Review fixture", true)])) };
            if (ulong.TryParse(request.RequestUri.Segments.Last(), out var requestedId))
                return new(HttpStatusCode.OK) { Content = JsonContent.Create(_scripts.Single(script => script.Id == requestedId)) };
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
            var visible = query["scope"].ToString() switch
            {
                "all" => _scripts.ToArray(),
                "tenant" => _scripts.Where(script => script.TenantId?.ToString() == query["tenantId"]).ToArray(),
                _ => _scripts.Where(script => script.TenantId is null).ToArray()
            };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(visible) };
        }
        if (request.Method == HttpMethod.Put)
        {
            LastUpdate = (await request.Content!.ReadFromJsonAsync<UpdateScriptRequest>(cancellationToken))!;
            var id = ulong.Parse(request.RequestUri!.Segments.Last());
            var index = _scripts.FindIndex(x => x.Id == id); var saved = _scripts[index];
            if (LastUpdate.ExpectedSourceRevision != saved.SourceRevision)
                return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { remediation = "Reload saved details before retrying." }) };
            _scripts[index] = saved with { FolderPath = LastUpdate.FolderPath ?? saved.FolderPath, Name = LastUpdate.Name ?? saved.Name,
                Content = LastUpdate.Content ?? saved.Content, SourceRevision = saved.SourceRevision + 1, UpdatedAt = DateTimeOffset.UtcNow };
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id, sourceRevision = _scripts[index].SourceRevision }) };
        }
        if (request.Method == HttpMethod.Post)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/copy-to-tenant", StringComparison.Ordinal))
            {
                var sourceId = ulong.Parse(request.RequestUri!.Segments[^2].TrimEnd('/'));
                var source = _scripts.Single(script => script.Id == sourceId);
                var copy = (await request.Content!.ReadFromJsonAsync<CopySharedScriptRequest>(cancellationToken))!;
                var created = source with { Id = checked((ulong)(_scripts.Count + 20)), Scope = ScriptDefinitionScope.Tenant,
                    TenantId = copy.TenantId, Name = copy.Name ?? source.Name, FolderPath = copy.FolderPath ?? source.FolderPath, SourceRevision = 1 };
                _scripts.Add(created);
                return new(HttpStatusCode.Created) { Content = JsonContent.Create(created) };
            }
            LastCreate = await request.Content!.ReadFromJsonAsync<CreateScriptRequest>(cancellationToken);
            var id = checked((ulong)(_scripts.Count + 20));
            _scripts.Add(new(id, LastCreate!.Name, LastCreate.FolderPath, LastCreate.Description,
                LastCreate.Content, LastCreate.ScriptType, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow)
            { Scope = LastCreate.Scope ?? ScriptDefinitionScope.Shared, TenantId = LastCreate.TenantId, CanWrite = true });
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { id }) };
        }
        throw new InvalidOperationException($"Unexpected script fixture request {request.Method} {request.RequestUri}.");
    }
}
