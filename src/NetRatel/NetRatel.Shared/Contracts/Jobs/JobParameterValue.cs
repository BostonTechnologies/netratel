using System.Globalization;
using System.Text.Json;

namespace NetRatel.Shared.Contracts.Jobs;

public static class JobParameterValue
{
    public static string? DefaultForRun(string? type, string? savedDefault, bool required) =>
        required && string.Equals(type, "bool", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(savedDefault)
            ? "false"
            : savedDefault;

    public static IReadOnlyList<string> SelectOptions(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) is { } options && options.All(value => !string.IsNullOrWhiteSpace(value))
                ? options : [];
        }
        catch (JsonException) { return []; }
    }

    public static string? Validate(string? type, string? value, bool required, string? optionsJson)
    {
        if (string.IsNullOrWhiteSpace(value)) return required ? "A value is required." : null;
        switch (type?.ToLowerInvariant())
        {
            case "int" when !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out _):
                return "Enter a whole number.";
            case "bool" when !bool.TryParse(value, out _):
                return "Choose true or false.";
            case "json":
                try { using var document = JsonDocument.Parse(value); }
                catch (JsonException) { return "Enter valid JSON."; }
                break;
            case "select" when !SelectOptions(optionsJson).Contains(value, StringComparer.Ordinal):
                return "Choose one of the configured options.";
        }
        return null;
    }
}
