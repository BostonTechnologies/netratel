using System.Threading;
using System.Threading.Tasks;
using NetRatel.Shared.Contracts;
using NetRatel.Shared.Contracts.Scripts;

namespace NetRatel.Web.Services.Script;

public interface IScriptLibraryService
{
    Task<PagedResult<ScriptSummaryDto>> SearchAsync(
        string? search = null,
        int page = 1,
        int pageSize = 25,
        CancellationToken cancellationToken = default);

    Task<PagedResult<ScriptSummaryDto>> SearchForJobAsync(int? tenantId, string? search, int page, int pageSize,
        CancellationToken cancellationToken = default) => SearchAsync(search, page, pageSize, cancellationToken);

    async Task<ScriptSummaryDto?> GetForJobAsync(ulong id, int? tenantId, CancellationToken cancellationToken = default)
    {
        var script = await GetByIdAsync(id, cancellationToken);
        return script is not null && (script.Scope == ScriptDefinitionScope.Shared || script.TenantId == tenantId) ? script : null;
    }

    Task<ScriptSummaryDto?> GetByIdAsync(ulong id, CancellationToken cancellationToken = default);
}
