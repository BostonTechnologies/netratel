using System.Net;
using System.Net.Http.Json;
using NetRatel.Infrastructure.SystemPairing;
using NetRatel.Shared.SystemPairing;
using Xunit;

namespace NetRatel.Tests.SystemPairing;

public sealed class PairingTransportTests
{
    [Theory]
    [InlineData("reverse-api", "fca16c3ac473475c97dcbbcce153c0ab", true)]
    [InlineData("reverse-api", "deaf1234c473475c97dcbbcce153c0ab", false)]
    [InlineData("raw-upstream-error", "fca16c3ac473475c97dcbbcce153c0ab", false)]
    [InlineData(null, null, false)]
    public async Task Exchange_only_surfaces_a_bounded_peer_stage_and_safe_reference(string? stage, string? reference, bool expected)
    {
        var operation = Guid.NewGuid();
        var peer = new PairingMetadata(PairingProtocol.Contract, "rateldesk", Guid.NewGuid().ToString("D"),
            "Peer", "https://peer.example.test", "https://api.peer.example.test", null);
        var request = new PairingExchangeRequest("DEAF-1234", operation, peer, "private-inbound-value");
        using var http = new HttpClient(new ReverseFailureHandler(operation, stage, reference));
        var transport = new PairingTransport(http);
        var error = await Assert.ThrowsAsync<PairingException>(() => transport.ExchangeAsync(peer, request,
            _ => Assert.Fail("No verified exchange was returned."), default));
        Assert.Equal(operation, error.Hop!.OperationId);
        Assert.Equal("exchange", error.Hop.Stage);
        Assert.Equal(expected ? reference : null, error.Hop.PeerReference);
        Assert.Equal(expected ? stage : null, error.Hop.PeerStage);
        Assert.DoesNotContain("private", error.Message);
        Assert.DoesNotContain("deaf1234", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("raw-upstream-error", error.Code);
        Assert.Contains(expected ? "reverse discovery" : "unknown", error.Message);
    }

    private sealed class ReverseFailureHandler(Guid operation, string? stage, string? reference) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout)
            {
                Content = JsonContent.Create(new
                {
                    message = "private-upstream-detail", code = "raw-upstream-error",
                    hop = stage is null ? null : new PairingHop(operation, stage, "private-value", reference!)
                })
            });
    }

    [Theory]
    [InlineData("rateldesk.incidents.create", false, true)]
    [InlineData("rateldesk.incidents.create rateldesk.incident-templates.read", true, true)]
    [InlineData("rateldesk.incidents.create rateldesk.incident-templates.read", false, false)]
    [InlineData("rateldesk.incidents.create unapproved-scope", true, false)]
    [InlineData("rateldesk.incidents.create rateldesk.incidents.create", true, false)]
    public async Task Token_request_contains_only_the_exact_explicitly_approved_scope_set(string requested, bool templates, bool allowed)
    {
        var handler = new ScopeHandler(); using var http = new HttpClient(handler);
        var transport = new PairingTransport(http);
        var peer = new PairingMetadata(PairingProtocol.Contract, "rateldesk", Guid.NewGuid().ToString("D"), "Synthetic peer",
            "https://peer.example.test", "https://peer.example.test", null);
        var grants = templates ? new[] { "rateldesk.incidents.create", "rateldesk.incident-templates.read" } : ["rateldesk.incidents.create"];
        var credential = new PairingBusinessCredential("synthetic-client", "synthetic-private-secret", "https://peer.example.test/connect/token",
            "audience", "issuer", grants, null, null);
        if (allowed)
        {
            Assert.Equal("synthetic-access-token", await transport.TokenAsync(peer, credential, requested, default));
            Assert.Equal(requested, handler.RequestedScope); Assert.Equal(1, handler.Calls);
        }
        else
        {
            Assert.Equal("business-credential-mismatch", (await Assert.ThrowsAsync<PairingException>(() =>
                transport.TokenAsync(peer, credential, requested, default))).Code);
            Assert.Equal(0, handler.Calls);
        }
    }

    [Fact]
    public async Task Queue_refreshes_reuse_only_unexpired_tokens_for_the_same_pairing_and_scope()
    {
        const string create = "rateldesk.incidents.create";
        const string receipts = "rateldesk.incident-receipts.read";
        var handler = new ScopeHandler();
        using var http = new HttpClient(handler);
        var transport = new PairingTransport(http);
        var clock = new TokenClock();
        using var cache = new PairingReceiverTokenCache(clock);
        var peer = new PairingMetadata(PairingProtocol.Contract, "rateldesk", Guid.NewGuid().ToString("D"), "Synthetic peer",
            "https://peer.example.test", "https://peer.example.test", null);
        var credential = new PairingBusinessCredential("synthetic-client", "synthetic-private-secret",
            "https://peer.example.test/connect/token", "audience", "issuer", [create, receipts], null, null);
        var mapping = new PairingMapping(Guid.NewGuid(), "pair", "Synthetic mapping", "1", "organization", null, true, false);
        var profile = new PairingBusinessProfile(mapping.Id, 1, "original-binding", mapping, peer, credential, "owner", 1);

        await Task.WhenAll(Enumerable.Range(0, 25).Select(_ => cache.GetAsync(profile, create, transport, default)));
        Assert.Equal(1, handler.Calls);
        await cache.GetAsync(profile, receipts, transport, default);
        Assert.Equal(receipts, handler.RequestedScope);
        await cache.GetAsync(profile with { Revision = 2 }, create, transport, default);
        await cache.GetAsync(profile with { MappingId = Guid.NewGuid() }, create, transport, default);
        Assert.Equal(4, handler.Calls);
        clock.Advance(TimeSpan.FromMinutes(1));
        await cache.GetAsync(profile, create, transport, default);
        Assert.Equal(5, handler.Calls);
    }

    [Theory]
    [InlineData("not-json synthetic-private-token")]
    [InlineData("[]")]
    [InlineData("{\"access_token\":123}")]
    public async Task Invalid_token_responses_have_a_finite_reason_and_linked_request_reference(string body)
    {
        using var http = new HttpClient(new TokenHandler(body));
        var transport = new PairingTransport(http, new Correlation());
        var peer = new PairingMetadata(PairingProtocol.Contract, "rateldesk", Guid.NewGuid().ToString("D"), "Peer",
            "https://peer.example.test", "https://peer.example.test", null);
        var credential = new PairingBusinessCredential("client", "synthetic-private-secret", "https://peer.example.test/connect/token",
            "audience", "issuer", ["rateldesk.incident-receipts.read"], null, null);
        var error = await Assert.ThrowsAsync<PairingException>(() => transport.TokenAsync(peer, credential,
            "rateldesk.incident-receipts.read", default));
        Assert.Equal("token-response-invalid", error.Code); Assert.Equal(502, error.StatusCode);
        Assert.DoesNotContain("synthetic-private", error.Message);
    }

    [Theory]
    [InlineData("ABCD-2345")]
    [InlineData("abcd2345")]
    [InlineData("aB-cD-2-3-4-5")]
    public async Task A_valid_diagnostic_reference_cannot_reflect_the_submitted_pairing_code(string code)
    {
        var diagnostic = new PairingReadinessDiagnostic("receiver-capabilities", "receiver-endpoint-outside-approved-api-base",
            "abcd2345" + Guid.NewGuid().ToString("N")[8..]);
        Assert.True(PairingReadinessDiagnostics.IsValid(diagnostic));
        using var http = new HttpClient(new DiagnosticHandler(diagnostic));
        var transport = new PairingTransport(http);
        var request = new PairingExchangeRequest(code, Guid.NewGuid(), new(PairingProtocol.Contract, "netratel", Guid.NewGuid().ToString("D"),
            "Caller", "https://caller.example.test", "https://caller.example.test", Guid.NewGuid().ToString("D")), "offered-inbound-secret");
        var error = await Assert.ThrowsAsync<PairingException>(() => transport.SendAsync<bool>("https://peer.example.test", HttpMethod.Post,
            "/exchange", request, null, null, default));
        Assert.Null(error.Diagnostic);
        Assert.DoesNotContain(diagnostic.Reference, error.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_valid_bounded_diagnostics_survive_peer_errors(bool forged)
    {
        const string privateValue = "synthetic-private-token-and-peer-text";
        var diagnostic = new PairingReadinessDiagnostic(forged ? privateValue : "receiver-capabilities",
            "receiver-endpoint-outside-approved-api-base", "67f452da36d541b892c21f50dd7d8f83");
        using var http = new HttpClient(new DiagnosticHandler(diagnostic, privateValue));
        var transport = new PairingTransport(http);
        var error = await Assert.ThrowsAsync<PairingException>(() => transport.SendAsync<bool>("https://peer.example.test", HttpMethod.Post,
            "/mappings/" + Guid.NewGuid().ToString("D") + "/test", null, privateValue, Guid.NewGuid().ToString("D"), default,
            callerSecretHash: new string('a', 64)));
        Assert.DoesNotContain(privateValue, error.Message);
        Assert.Equal(forged ? null : diagnostic, error.Diagnostic);
        if (!forged) Assert.Equal(PairingReadinessDiagnostics.Describe(diagnostic), error.Message);
    }

    [Theory]
    [InlineData("abcdef23")]
    [InlineData("aBcD-eF23")]
    [InlineData("a-b-c-d-e-f-2-3")]
    [InlineData("--aB-cD--eF-2--3--")]
    public async Task Peer_diagnostics_cannot_reflect_equivalent_pairing_codes(string reflected)
    {
        var error = await RejectAsync("ABCD-EF23", reflected, "Rejected " + reflected);
        Assert.Equal("peer-rejected", error.Code);
        Assert.Equal("The peer rejected this operation (HTTP 403).", error.Message);
    }

    [Fact]
    public async Task Every_hyphen_placement_is_redacted_without_losing_unrelated_diagnostics()
    {
        const string compact = "ABCD-EF23";
        const string characters = "aBcDeF23";
        for (var placement = 0; placement < 128; placement++)
        {
            var reflected = "--" + string.Concat(characters.Select((character, index) =>
                character + (index < 7 && (placement & (1 << index)) != 0 ? "--" : ""))) + "--";
            var error = await RejectAsync(compact, reflected, "Peer rejected " + reflected);
            Assert.Equal("peer-rejected", error.Code);
            Assert.Equal("The peer rejected this operation (HTTP 403).", error.Message);
        }
        var unrelated = await RejectAsync(compact, "customer-unavailable", "Select a current customer.");
        Assert.Equal("customer-unavailable", unrelated.Code);
        Assert.Equal("Select a current customer.", unrelated.Message);
    }

    [Fact]
    public async Task Code_normalization_is_independent_of_entered_case_and_separators()
    {
        var error = await RejectAsync(" --aB-cD--eF-2--3-- ", "ABCD-EF23", "Rejected abcdef23");
        Assert.Equal("peer-rejected", error.Code);
        Assert.Equal("The peer rejected this operation (HTTP 403).", error.Message);
    }

    [Fact]
    public async Task Invalid_codes_keep_exact_redaction_and_ordinary_secrets_remain_case_sensitive()
    {
        var invalid = await RejectAsync("bad[code", "rejected", "Rejected bad[code");
        Assert.Equal("rejected", invalid.Code);
        Assert.Equal("The peer rejected this operation (HTTP 403).", invalid.Message);
        const string secret = "CaseSensitiveInboundSecret";
        var exact = await RejectAsync("ABCD-EF23", secret, "Rejected " + secret, secret);
        Assert.Equal("peer-rejected", exact.Code);
        Assert.Equal("The peer rejected this operation (HTTP 403).", exact.Message);
        var changed = await RejectAsync("ABCD-EF23", "rejected", "Rejected " + secret.ToLowerInvariant(), secret);
        Assert.Equal("rejected", changed.Code);
        Assert.Equal("Rejected " + secret.ToLowerInvariant(), changed.Message);
    }

    private static async Task<PairingException> RejectAsync(string code, string reflectedCode, string message,
        string inboundSecret = "offered-inbound-secret")
    {
        using var http = new HttpClient(new RejectionHandler(reflectedCode, message));
        var transport = new PairingTransport(http);
        var peer = new PairingMetadata(PairingProtocol.Contract, "netratel", Guid.NewGuid().ToString("D"),
            "Caller", "https://caller.example.test", "https://api.caller.example.test", Guid.NewGuid().ToString("D"));
        var request = new PairingExchangeRequest(code, Guid.NewGuid(), peer, inboundSecret);
        return await Assert.ThrowsAsync<PairingException>(() => transport.SendAsync<bool>("https://peer.example.test",
            HttpMethod.Post, "/exchange", request, null, null, default));
    }

    private sealed class RejectionHandler(string code, string message) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = JsonContent.Create(new { code, message }) });
    }
    private sealed class DiagnosticHandler(PairingReadinessDiagnostic diagnostic, string message = "Peer rejected access") : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.UnprocessableEntity)
            { Content = JsonContent.Create(new { code = "saved-access-unavailable", message, diagnostic }) });
    }
    private sealed class ScopeHandler : HttpMessageHandler
    {
        public string? RequestedScope;
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var fields = (await request.Content!.ReadAsStringAsync(cancellationToken)).Split('&')
                .Select(x => x.Split('=', 2)).ToDictionary(x => WebUtility.UrlDecode(x[0]), x => WebUtility.UrlDecode(x[1]));
            RequestedScope = fields["scope"];
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { access_token = "synthetic-access-token", expires_in = 300 }) };
        }
    }
    private sealed class TokenHandler(string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("67f452da36d541b892c21f50dd7d8f83", request.Headers.GetValues("X-Correlation-Id").Single());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
    private sealed class Correlation : NetRatel.Application.Events.ICorrelationContext
    {
        public string? Current => "corr-67f452da36d541b892c21f50dd7d8f83";
        public string GetOrCreate() => Current!;
    }

    private sealed class TokenClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now += duration;
    }
}
