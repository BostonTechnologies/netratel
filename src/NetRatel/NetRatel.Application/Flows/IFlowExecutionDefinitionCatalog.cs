using NetRatel.Shared.Contracts.Flows;

namespace NetRatel.Application.Flows;

public interface IFlowExecutionDefinitionCatalog
{
    Task<FlowExecutionDefinitionsPageDto> ListAsync(int tenantId, FlowExecutionAuthorityDto authority,
        FlowExecutionSourceKind sourceKind, string? search = null, string? afterId = null, int limit = 50,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FlowExecutionDefinitionOptionDto>> GetSelectedAsync(int tenantId, FlowExecutionAuthorityDto authority,
        FlowExecutionSourceKind sourceKind, IReadOnlyList<string> ids, CancellationToken cancellationToken = default);
    Task<FlowExecutionActionSettingsDto?> GetAsync(int tenantId, FlowExecutionAuthorityDto authority,
        FlowExecutionSourceKind sourceKind, string definitionId, CancellationToken cancellationToken = default);
    Task<FlowExecutionTargetsPageDto> ListTargetsAsync(int tenantId, FlowExecutionAuthorityDto authority,
        FlowExecutionSourceKind sourceKind, string? search = null, string? afterId = null, int limit = 50,
        CancellationToken cancellationToken = default);
    Task<IReadOnlyList<FlowExecutionTargetSelectionDto>> GetSelectedTargetsAsync(int tenantId, FlowExecutionAuthorityDto authority,
        FlowExecutionSourceKind sourceKind, IReadOnlyList<Guid> ids, CancellationToken cancellationToken = default);
}
