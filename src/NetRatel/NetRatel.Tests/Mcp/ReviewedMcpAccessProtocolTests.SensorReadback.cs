using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using ModelContextProtocol.Client;
using NetRatel.Shared.Contracts.Sensors;
using NetRatel.Shared.Operations;
using Xunit;

namespace NetRatel.Tests.Mcp;

public sealed partial class ReviewedMcpAccessProtocolTests
{
    // Reopen each transport so cached discovery cannot satisfy the revision checks.
    private static async Task VerifySensorReadbackAsync(WebApplication api, string credential, SensorDefinition expected, CancellationToken ct)
    {
        var address = api.Urls.Single();
        var tenant = expected.TenantId;
        var other = tenant + 1;
        var id = expected.SensorId;
        using var http = new HttpClient { BaseAddress = new Uri(address) };
        http.DefaultRequestHeaders.Authorization = new("Bearer", credential);
        var rest = await http.GetFromJsonAsync<SensorDefinition>($"/api/v2/tenants/{tenant}/sensors/{id:D}", ct);
        AssertSameSensor(expected, Assert.IsType<SensorDefinition>(rest));
        using var denied = await http.GetAsync($"/api/v2/tenants/{other}/sensors/{id:D}", ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        var request = new { tenantId = tenant, sensorId = id };
        using var response = await http.PostAsJsonAsync("/api/v2/mcp/operator/application/netratel_sensors/get",
            new { request, confirm = false }, ct);
        response.EnsureSuccessStatusCode();
        var managed = await response.Content.ReadFromJsonAsync<SensorDefinition>(ManagedOperationCatalog.JsonOptions, ct);
        AssertSameSensor(expected, Assert.IsType<SensorDefinition>(managed));

        var cli = await ReadSensorCliAsync(address, credential, tenant, id, ct);
        Assert.Equal(0, cli.ExitCode);
        var actual = JsonSerializer.Deserialize<SensorDefinition>(cli.Output, ManagedOperationCatalog.JsonOptions);
        AssertSameSensor(expected, Assert.IsType<SensorDefinition>(actual));
        var refused = await ReadSensorCliAsync(address, credential, other, id, ct);
        Assert.Equal(CliExitCodes.AuthError, refused.ExitCode);

        await using var reconnected = await ConnectStdioApiAsync(api, credential, ct);
        AssertSameSensor(expected, await SensorCallAsync<SensorDefinition>(reconnected, "get", request, ct));
    }

    private static void AssertSameSensor(SensorDefinition expected, SensorDefinition actual)
    {
        Assert.Equal(expected.TenantId, actual.TenantId);
        Assert.Equal(expected.SensorId, actual.SensorId);
        Assert.Equal(expected.Revision, actual.Revision);
        Assert.Equal(JsonSerializer.Serialize(expected.Settings, SensorRequestJson),
            JsonSerializer.Serialize(actual.Settings, SensorRequestJson));
    }

    private static async Task<(int ExitCode, string Output)> ReadSensorCliAsync(string address, string credential,
        int tenantId, Guid sensorId, CancellationToken ct)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList =
            {
                typeof(NetRatelCli).Assembly.Location, "--api-base-url", address,
                "sensors", "get", "--tenant-id", tenantId.ToString(CultureInfo.InvariantCulture),
                "--sensor-id", sensorId.ToString("D")
            }
        };
        start.Environment.Clear();
        foreach (var pair in StdioClientTransportOptions.GetDefaultEnvironmentVariables())
            start.Environment[pair.Key] = pair.Value;
        start.Environment[CliConfig.IntegrationCredentialEnvironmentVariable] = credential;
        using var cli = Process.Start(start) ?? throw new InvalidOperationException("CLI did not start.");
        var output = cli.StandardOutput.ReadToEndAsync(ct);
        var errors = cli.StandardError.ReadToEndAsync(ct);
        try { await cli.WaitForExitAsync(ct); }
        finally { if (!cli.HasExited) cli.Kill(entireProcessTree: true); }
        await errors;
        return (cli.ExitCode, await output);
    }
}
