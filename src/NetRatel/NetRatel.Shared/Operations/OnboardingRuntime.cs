namespace NetRatel.Shared.Operations;

/// <summary>Installer runtimes supported by the operator onboarding endpoints and their clients.</summary>
public static class OnboardingRuntime
{
    public const string Linux = "linux-x64";
    public const string Alpine = "linux-musl-x64";
    public const string Windows = "win-x64";
    public const string Choices = Linux + ", " + Alpine + " or " + Windows;

    public static bool IsSupported(string? runtime) => runtime is Linux or Alpine or Windows;
}
