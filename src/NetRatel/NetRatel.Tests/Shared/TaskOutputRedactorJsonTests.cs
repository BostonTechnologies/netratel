using NetRatel.Shared.Security;
using Xunit;

namespace NetRatel.Tests.Shared;

public sealed class TaskOutputRedactorJsonTests
{
    [Theory]
    [InlineData("    + CategoryInfo          : OperationStopped: (synthetic-ca...:String) [], RuntimeException")]
    [InlineData("    + FullyQualifiedErrorId : synthetic-ca...")]
    public void Protected_native_diagnostics_cannot_reveal_an_abbreviated_target(string line)
    {
        var protectedOutput = new TaskOutputRedactor(null, additionalSecretValues: new Dictionary<string, string>
        {
            ["secret"] = "synthetic-canary-that-was-shortened"
        });
        Assert.Equal(TaskOutputRedactor.Mask, protectedOutput.Redact(line));
        Assert.Equal(line, new TaskOutputRedactor(null).Redact(line));
        Assert.Equal("ordinary error", protectedOutput.Redact("ordinary error"));
    }

    [Theory]
    [InlineData("\"synthetic-canary\"", "\"[REDACTED]\"")]
    [InlineData("""{"nested":"\"synthetic-canary\""}""", """{"nested":"\u0022[REDACTED]\u0022"}""")]
    [InlineData("424242", "\"[REDACTED]\"")]
    public void FrozenScalarAndNestedJsonMaskingPreservesGeneralEncoding(string input, string expected)
    {
        var redactor = new TaskOutputRedactor(null, additionalSecretValues: new Dictionary<string, string>
        {
            ["canary"] = "synthetic-canary", ["number"] = "424242"
        });
        Assert.Equal(expected, redactor.Redact(input));
    }
}
