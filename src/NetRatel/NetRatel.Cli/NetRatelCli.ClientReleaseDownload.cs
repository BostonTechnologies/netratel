using System.Security.Cryptography;
using System.Text.Json;

internal static partial class NetRatelCli
{
    private static async Task DownloadClientReleaseAsync(CliRuntime runtime, GlobalOptions globals,
        CliInvocationContext ctx, string route, string request, string destination)
    {
        var output = Path.GetFullPath(destination);
        if (File.Exists(output) || Directory.Exists(output))
            throw new CliValidationException("Choose a new destination for the verified client archive.");

        var descriptor = await SendStringAsync(runtime, globals, ctx, HttpMethod.Post, route, request).ConfigureAwait(false);
        using var document = JsonDocument.Parse(descriptor.Body);
        var artifact = document.RootElement.GetProperty("artifact");
        var version = artifact.GetProperty("version").GetString()!;
        var runtimeId = artifact.GetProperty("rid").GetString()!;
        var size = artifact.GetProperty("size").GetInt64();
        var hash = artifact.GetProperty("sha256").GetString();
        var expectedPath = $"/api/v1/client-updates/local-releases/{Uri.EscapeDataString(version)}/{Uri.EscapeDataString(runtimeId)}/archive";
        if (document.RootElement.GetProperty("downloadPath").GetString() != expectedPath || size <= 0 ||
            hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit))
            throw new CliValidationException("The API returned invalid pinned archive metadata.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ctx.GetCancellationToken());
        deadline.CancelAfter(TimeSpan.FromMinutes(5));
        var ct = deadline.Token;
        var loaded = LoadConfig(ctx, globals);
        using var client = await runtime.CreateAuthenticatedClientAsync(loaded.Resolved!, ct).ConfigureAwait(false);
        using var response = await client.GetAsync(expectedPath, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new CliRemoteException("client_release_download_failed", "The pinned archive could not be downloaded.",
                (int)response.StatusCode, null);

        var temporary = $"{output}.{Guid.NewGuid():N}.part";
        try
        {
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using var content = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using (var target = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[64 * 1024];
                long read = 0;
                while (await content.ReadAsync(buffer, ct).ConfigureAwait(false) is > 0 and var length)
                {
                    read += length;
                    if (read > size) throw new CliValidationException("The archive exceeded its reviewed size.");
                    digest.AppendData(buffer, 0, length);
                    await target.WriteAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                }

                if (read != size || !string.Equals(Convert.ToHexString(digest.GetHashAndReset()), hash, StringComparison.OrdinalIgnoreCase))
                    throw new CliValidationException("The downloaded archive did not match its size and SHA-256.");
            }

            File.Move(temporary, output);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }

        if (!ctx.ParseResult.GetValueForOption(globals.Quiet))
            await WriteJsonAsync(runtime, new { path = output, version, runtimeId, size, sha256 = hash }, ctx, globals).ConfigureAwait(false);
    }
}
