namespace NetRatel.Application.Operations;

/// <summary>The reviewed policy's own catalogue selection at preview time.</summary>
public sealed record McpOperatorPolicyChangeReview(McpOperatorPolicyDraft? Saved, McpOperatorPolicyDraft Proposed,
    IReadOnlyList<string> AddedOperations, IReadOnlyList<string> RemovedOperations)
{
    public static McpOperatorPolicyChangeReview Compare(McpOperatorPolicy? saved, McpOperatorPolicyDraft proposed)
    {
        var before = saved?.ToDraft();
        var oldOperations = CatalogueOperations(before);
        var newOperations = CatalogueOperations(proposed);
        return new(before, proposed, newOperations.Except(oldOperations, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
            oldOperations.Except(newOperations, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray());
    }

    private static IEnumerable<string> CatalogueOperations(McpOperatorPolicyDraft? policy)
    {
        if (policy is null || policy.IsContainer) return [];
        var followsCatalogue = policy.ParentPolicyId is null && policy.Effect == McpOperatorPolicyEffect.Allow && policy.Constraints.AllOperations;
        return McpOperatorOperationCatalog.Operations.Where(operation => followsCatalogue ||
                (policy.OperationFamily & operation.OperationFamily) == operation.OperationFamily)
            .Select(operation => $"{operation.ToolName}/{operation.OperationName}")
            .Where(id => followsCatalogue || (policy.Operation is null || policy.Operation == id) &&
                (policy.Operations is null || policy.Operations.Contains(id, StringComparer.Ordinal)));
    }
}
