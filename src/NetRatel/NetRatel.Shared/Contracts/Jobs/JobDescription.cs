namespace NetRatel.Shared.Contracts.Jobs;

public static class JobDescription
{
    public const int MaximumMarkdownLength = 16_384;

    public static bool IsValidMarkdown(string? value) =>
        value is null || value.Length <= MaximumMarkdownLength && !value.Contains('\0');

    public static string? ShortLine(string? description) => description?
        .Split(['\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .FirstOrDefault();
}
