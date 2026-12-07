using NetRatel.Shared.Operations;

namespace NetRatel.Application.Operations;

public sealed class McpDefinitionValidationException(string code) : ArgumentException(code)
{
    public McpDefinitionValidationIssue Issue { get; } = McpDefinitionValidationIssue.FromCode(code)
        ?? throw new ArgumentOutOfRangeException(nameof(code));
}
