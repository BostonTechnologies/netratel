namespace NetRatel.Web.Components.Pages.Flows;

public sealed record FlowConfigurationScope(
    int TenantId, Guid FlowId, Guid NodeId, long Revision, int Generation, bool ReadOnly, string Authority);
