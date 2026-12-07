using NetRatel.Shared.Contracts.Execution;
using NetRatel.Shared.Contracts.Scripts;

namespace NetRatel.Web.Components.ScriptLibrary;

public sealed record ScriptScopeChoice(ScriptDefinitionScope? Scope, int? TenantId, string Name);

public class NewScriptDialogModel
{
    public string? Name { get; set; }
    public string? Folder { get; set; }
    public ScriptType? Type { get; set; }
    public IReadOnlyList<string> ExistingFolders { get; set; } = ["/"];
    public bool UseNewFolder { get; set; }
    public string? NewFolder { get; set; }
    public ScriptScopeChoice? Scope { get; set; }
    public IReadOnlyList<ScriptScopeChoice> ScopeChoices { get; init; } = [];
    public Func<ScriptScopeChoice, IReadOnlyList<string>>? FoldersForScope { get; init; }
    public bool IsCopy { get; init; }

    public string PlacementPreview
    {
        get
        {
            try { return ScriptLibraryPlacement.NormalizeFolder(UseNewFolder ? NewFolder : Folder) + (Name?.Trim() ?? string.Empty); }
            catch (ArgumentException) { return "Enter a valid folder path to preview placement."; }
        }
    }

    public CreateScriptRequest ToRequest()
    {
        if (!IsCopy && (Type is null || !ScriptLibraryTypes.Options.Any(option => option.Value == Type)))
            throw new ArgumentException("Choose a script type.");
        if (ScopeChoices.Count > 0 && (Scope is null || !ScopeChoices.Contains(Scope)))
            throw new ArgumentException("Choose a destination scope.");
        if (UseNewFolder && string.IsNullOrWhiteSpace(NewFolder))
            throw new ArgumentException("Enter a new folder path.");
        return new(ScriptLibraryPlacement.NormalizeName(Name),
            ScriptLibraryPlacement.NormalizeFolder(UseNewFolder ? NewFolder : Folder), "", "", Type?.ToString())
        { Scope = Scope?.Scope, TenantId = Scope?.TenantId };
    }
}

public class RenameScriptDialogModel
{
    public string? Name { get; set; }
}
