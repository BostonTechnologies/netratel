namespace NetRatel.Web.Components.Pages.Jobs;

/// <summary>Operational input hints and validation without changing the established run payload representation.</summary>
public static class JobParameterInput
{
    /// <summary>Forwarded by MudBlazor to the native control; operational field names stay separate from payload keys.</summary>
    public static Dictionary<string, object> OperationalAttributes(string inputId, bool secret = false) => new()
    {
        ["name"] = inputId,
        ["autocomplete"] = secret ? "new-password" : "off"
    };

}
