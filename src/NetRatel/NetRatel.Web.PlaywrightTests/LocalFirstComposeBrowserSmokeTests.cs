using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Playwright;

namespace NetRatel.Web.PlaywrightTests;

/// <summary>Exercises the real loopback Compose profile; credentials exist only for this disposable run.</summary>
[Trait("category", "compose")]
public sealed class LocalFirstComposeBrowserSmokeTests
{
    [Fact]
    public async Task Cold_instance_guides_setup_then_allows_a_local_administrator_to_use_the_application()
    {
        var webUrl = RequireUri("NETRATEL_LOCAL_FIRST_WEB_URL");
        var setupProof = RequireValue("NETRATEL_LOCAL_FIRST_SETUP_PROOF");
        var email = RequireValue("NETRATEL_LOCAL_FIRST_ADMIN_EMAIL");
        var password = RequireValue("NETRATEL_LOCAL_FIRST_ADMIN_PASSWORD");
        var hybrid = Environment.GetEnvironmentVariable("NETRATEL_AUTHENTICATION_MODE") == "Hybrid";
        var pageErrors = new List<string>();

        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
        {
            Headless = true,
            Args = hybrid ? ["--host-resolver-rules=MAP host.docker.internal 127.0.0.1"] : []
        });
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 },
            IgnoreHTTPSErrors = IgnoreSyntheticHttpsErrors
        });
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        page.PageError += (_, error) => pageErrors.Add(error);
        var setupSubmissionCount = 0;
        page.Request += (_, request) =>
        {
            if (request.Method == "POST" && request.Url.Contains("/api/v2/setup/initialize", StringComparison.Ordinal))
                Interlocked.Increment(ref setupSubmissionCount);
        };

        var response = await page.GotoAsync(webUrl.ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        Assert.NotNull(response);
        await page.GetByTestId("setup-wizard").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await CaptureReviewScreenshotAsync(page, "setup-mobile");
        foreach (var themeCase in FirstPaintCases)
        {
            await AssertFirstPaintAsync(browser, webUrl, themeCase, string.Empty, ".netratel-login-panel");
        }
        await page.GetByTestId("setup-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        Assert.True(await page.EvaluateAsync<bool>("() => typeof window.netratelSetup?.claim === 'function'"));
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth"));
        await page.GetByText("Where do I get the setup code?").ClickAsync();
        await page.Locator(".netratel-setup-command").First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth"));
        await page.GetByText("Where do I get the setup code?").ClickAsync();

        await page.Locator("body").PressAsync("Tab");
        Assert.NotEqual("BODY", await page.EvaluateAsync<string>("() => document.activeElement?.tagName ?? ''"));

        await page.GetByTestId("setup-proof").FillAsync(setupProof);
        await page.GetByTestId("setup-proof").PressAsync("Tab");
        await page.GetByTestId("setup-claim").ClickAsync();
        await page.GetByTestId("setup-tenant").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByTestId("setup-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        Assert.True(await page.EvaluateAsync<bool>("() => typeof window.netratelSetup?.initialize === 'function'"));
        await page.GetByTestId("setup-tenant").FillAsync("Browser smoke tenant");
        await page.GetByTestId("setup-display-name").FillAsync("Browser smoke administrator");
        await page.GetByTestId("setup-email").FillAsync(email);
        await page.GetByTestId("setup-password").FillAsync(password);
        await page.GetByTestId("setup-confirm-password").FillAsync(password);
        Assert.Equal("Browser smoke tenant", await page.GetByTestId("setup-tenant").InputValueAsync());
        Assert.Equal("Browser smoke administrator", await page.GetByTestId("setup-display-name").InputValueAsync());
        Assert.Equal(email, await page.GetByTestId("setup-email").InputValueAsync());
        Assert.Equal(password, await page.GetByTestId("setup-password").InputValueAsync());
        Assert.Equal(password, await page.GetByTestId("setup-confirm-password").InputValueAsync());
        var apiContainer = RequireValue("NETRATEL_LOCAL_FIRST_RESTART_API_CONTAINER");
        var webContainer = RequireValue("NETRATEL_LOCAL_FIRST_RESTART_WEB_CONTAINER");
        var ingressContainer = Environment.GetEnvironmentVariable("NETRATEL_LOCAL_FIRST_RESTART_INGRESS_CONTAINER");
        var dropCommittedResponse = Environment.GetEnvironmentVariable("NETRATEL_LOCAL_FIRST_DROP_SETUP_RESPONSE") == "true";
        var restartTaskStarted = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        const string initializeRoute = "**/api/v2/setup/initialize";
        await page.RouteAsync(initializeRoute, async route =>
        {
            var routeTask = ObserveRestartAsync();
            restartTaskStarted.TrySetResult(routeTask);
            await routeTask;

            async Task ObserveRestartAsync()
            {
                var committed = await route.FetchAsync();
                Assert.InRange(committed.Status, 200, 299);
                if (!string.IsNullOrWhiteSpace(ingressContainer))
                    await RunDockerAsync("stop", ingressContainer);
                await RunDockerAsync("stop", apiContainer, webContainer);
                var restartTask = Task.Run(async () =>
                {
                    try
                    {
                        await page.GetByText("Waiting for NetRatel to reconnect.", new() { Exact = true })
                            .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible, Timeout = 20_000 });
                    }
                    finally
                    {
                        try
                        {
                            await RunDockerAsync("start", apiContainer);
                            await WaitForApiReadyAsync(apiContainer);
                        }
                        finally
                        {
                            // Keep the disposable environment recoverable even when the API
                            // readiness probe fails; the test still fails on that probe.
                            try
                            {
                                await RunDockerAsync("start", webContainer);
                            }
                            finally
                            {
                                if (!string.IsNullOrWhiteSpace(ingressContainer))
                                    await RunDockerAsync("start", ingressContainer);
                            }
                        }
                    }
                });
                await Task.WhenAll(restartTask, DeliverResponseAsync());

                async Task DeliverResponseAsync()
                {
                    if (dropCommittedResponse) await route.AbortAsync("failed");
                    else await route.FulfillAsync(new RouteFulfillOptions { Response = committed });
                }
            }
        });
        await page.GetByTestId("setup-initialize").EvaluateAsync("button => { button.click(); button.click(); }");
        await page.GetByTestId("setup-initializing").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        var observedRestartTask = await restartTaskStarted.Task.WaitAsync(TimeSpan.FromMilliseconds(20_000));
        await observedRestartTask;
        try
        {
            await page.GetByTestId("local-login-email").WaitForAsync(new LocatorWaitForOptions
            {
                State = WaitForSelectorState.Visible,
                Timeout = 120_000
            });
        }
        catch
        {
            try
            {
                // Emit only fixed scalar facts after failure; never capture page content or credentials.
                var failureState = await page.EvaluateAsync<JsonElement>("""
                    async () => {
                        const observe = selector => {
                            const element = document.querySelector(selector);
                            const rect = element?.getBoundingClientRect();
                            const visibility = element ? getComputedStyle(element).visibility : null;
                            return { present: element !== null, visible: Boolean(rect && rect.width > 0 && rect.height > 0 && visibility !== "hidden" && visibility !== "collapse") };
                        };
                        const setup = window.netratelSetup;
                        const flag = name => typeof setup?.[name] === "boolean" ? setup[name] : null;
                        const age = Number.isFinite(setup?.progressStartedAt) && setup.progressStartedAt > 0
                            ? Math.min(600, Math.max(0, Math.floor((Date.now() - setup.progressStartedAt) / 1000))) : null;
                        const result = {
                            path: location.pathname === "/setup" ? "setup" : location.pathname === "/login" ? "login" : "other",
                            dom: {
                                setupWizard: observe('[data-testid="setup-wizard"]'),
                                setupInitializing: observe('[data-testid="setup-initializing"]'),
                                setupClientReady: observe('[data-testid="setup-client-ready"]'),
                                setupProof: observe('[data-testid="setup-proof"]'),
                                setupOwnerForm: observe('[data-testid="setup-owner-form"]'),
                                setupClientError: observe("#setup-client-error"),
                                setupCheckAgain: observe("#setup-check-again"),
                                setupReviewDetails: observe("#setup-review-details"),
                                loginEmail: observe('[data-testid="local-login-email"]'),
                                loginClientReady: observe('[data-testid="local-login-client-ready"]'),
                                loginTwoFactor: observe('[data-testid="local-login-two-factor"]'),
                                loginPanel: observe(".netratel-login-panel"),
                                loginPrimaryAction: observe(".netratel-login-primary-action")
                            },
                            setup: {
                                present: typeof setup === "object" && setup !== null,
                                initializeAvailable: typeof setup?.initialize === "function",
                                pollAvailable: typeof setup?.pollSetup === "function",
                                initializeInFlight: flag("initializeInFlight"), pollInFlight: flag("pollInFlight"),
                                stopPolling: flag("stopPolling"), accepted: flag("accepted"),
                                canReviewDetails: flag("canReviewDetails"), progressAgeSeconds: age
                            },
                            api: { httpCode: -1, stateCode: -1, readyCode: -1, recoveryCode: -1, setupRequiredCode: -1 }
                        };
                        const controller = new AbortController();
                        const timer = setTimeout(() => controller.abort(), 2000);
                        try {
                            const response = await fetch("/api/v2/setup/status", { credentials: "omit", cache: "no-store", redirect: "manual", signal: controller.signal });
                            result.api.httpCode = response.status;
                            if (response.ok && (response.headers.get("content-type") || "").includes("application/json")) {
                                const status = await response.json();
                                result.api.stateCode = Number.isInteger(status?.state) && status.state >= 0 && status.state <= 3 ? status.state : -1;
                                result.api.readyCode = typeof status?.isReady === "boolean" ? Number(status.isReady) : -1;
                                result.api.recoveryCode = typeof status?.isRecoveryRequired === "boolean" ? Number(status.isRecoveryRequired) : -1;
                                result.api.setupRequiredCode = typeof status?.setupRequired === "boolean" ? Number(status.setupRequired) : -1;
                            }
                        } catch { /* Keep the fixed unknown codes without exception text. */ }
                        finally { clearTimeout(timer); }
                        return result;
                    }
                    """).WaitAsync(TimeSpan.FromSeconds(3));
                TestContext.Current.TestOutputHelper?.WriteLine("LOCAL_FIRST_SETUP_LOGIN_FAILURE_STATE " + JsonSerializer.Serialize(failureState));
            }
            catch
            {
                // A failed observation or output cannot replace the original wait failure.
            }
            throw;
        }
        Assert.Equal("/login", new Uri(page.Url).AbsolutePath);
        await page.UnrouteAsync(initializeRoute);
        Assert.Equal(1, setupSubmissionCount);
        var initializationErrorLocator = page.Locator("#setup-client-error");
        var initializationError = await initializationErrorLocator.CountAsync() == 0
            ? null
            : await initializationErrorLocator.TextContentAsync();
        Assert.True(string.IsNullOrWhiteSpace(initializationError), initializationError);

        await WaitForLocalLoginClientAsync(page);
        await CaptureReviewScreenshotAsync(page, "login-mobile");
        await page.SetViewportSizeAsync(1440, 900);
        await CaptureReviewScreenshotAsync(page, "login-desktop");
        await page.SetViewportSizeAsync(1280, 500);
        await page.EvaluateAsync("() => { document.body.style.zoom = '200%'; }");
        await page.GetByTestId("local-login-submit").ScrollIntoViewIfNeededAsync();
        Assert.True(await page.GetByTestId("local-login-submit").IsVisibleAsync());
        Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth"),
            "The login page must reflow without horizontal scrolling at 200% zoom.");
        await CaptureReviewScreenshotAsync(page, "login-zoom-200-narrow");
        await page.EvaluateAsync("() => { document.body.style.zoom = ''; }");
        await page.SetViewportSizeAsync(390, 844);
        await AssertFirstPaintAsync(browser, webUrl, FirstPaintCases[1], "login", ".netratel-login-panel");
        await WaitForLocalLoginClientAsync(page);
        await page.GetByTestId("local-login-email").FocusAsync();
        await page.Keyboard.PressAsync("Tab");
        Assert.True(await page.GetByTestId("local-login-password").EvaluateAsync<bool>("input => input === document.activeElement"),
            "The login fields must follow keyboard focus order.");
        await page.GetByTestId("local-login-email").FillAsync(email);
        await page.GetByTestId("local-login-password").FillAsync("incorrect local passphrase");
        await page.GetByTestId("local-login-password").PressAsync("Tab");
        await page.GetByTestId("local-login-submit").ClickAsync();
        await page.GetByRole(AriaRole.Alert).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });

        const string loginRoute = "**/api/v2/local-auth/login";
        await page.RouteAsync(loginRoute, route => route.FulfillAsync(new RouteFulfillOptions { Status = 503, Body = "{}" }));
        await page.GetByTestId("local-login-password").FillAsync(password);
        await page.GetByTestId("local-login-password").PressAsync("Tab");
        await page.GetByTestId("local-login-submit").ClickAsync();
        await page.GetByText("Sign-in is temporarily unavailable. Ask an administrator to check the API and shared session-key storage.")
            .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.UnrouteAsync(loginRoute);

        await page.GetByTestId("local-login-password").FillAsync(password);
        await page.GetByTestId("local-login-password").PressAsync("Tab");
        var signedIn = page.WaitForURLAsync(
            "**/",
            new PageWaitForURLOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 60_000 });
        await page.GetByTestId("local-login-submit").ClickAsync();
        await signedIn;
        // The navigation waiter starts before the click so it cannot miss the
        // force-loaded return to '/'. Confirm the authenticated API boundary too.
        await page.WaitForFunctionAsync(
            "async () => (await fetch('/api/v1/tenants')).status === 200",
            null,
            new PageWaitForFunctionOptions { Timeout = 60_000 });
        if (webUrl.Scheme == Uri.UriSchemeHttps)
        {
            Assert.Contains(await context.CookiesAsync(), cookie => cookie.Name == "NetRatel.Local" && cookie.Secure);
        }

        page = await VerifyLocalSessionAfterHostRestartAsync(browser, page, webUrl, apiContainer, webContainer, ingressContainer);
        page.SetDefaultTimeout(20_000);
        page.PageError += (_, error) => pageErrors.Add(error);
        await page.GotoAsync(webUrl.ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });

        await AssertFirstPaintAsync(
            browser,
            webUrl,
            FirstPaintCases[2],
            string.Empty,
            ".netratel-app-bar",
            await context.CookiesAsync(),
            requireApplicationSurfaces: true,
            requireInput: Environment.GetEnvironmentVariable("NETRATEL_BROWSER_SMOKE_EXPECT_CURRENT_SHELL") != "false");

        // The account created by the real setup flow is the persisted bootstrap
        // instance administrator. Exercise initial, interactive, and periodic
        // OrchestratorApi directory reads on its protected local-session cookie.
        await OidcComposeBrowserSmokeTests.VerifyClientDirectoryCircuitAsync(page, webUrl, "Local bootstrap administrator");

        await VerifyDeploymentBrandingAsync(page, webUrl);
        if (Environment.GetEnvironmentVariable("NETRATEL_LOCAL_FIRST_NATIVE_INSTALL") == "true")
            await VerifyPublishedClientInstallAsync(browser, page, webUrl);
        else
            await VerifyDeploymentLinkJourneyAsync(browser, page, webUrl);
        await page.SetViewportSizeAsync(1440, 1100);
        await CaptureReviewScreenshotAsync(page, "drawer-desktop");
        await page.SetViewportSizeAsync(390, 844);
        await VerifyLocalAccountSecurityJourneyAsync(browser, page, webUrl);

        var credentialOutputPath = Environment.GetEnvironmentVariable("NETRATEL_LOCAL_FIRST_INTEGRATION_CREDENTIALS_FILE");
        if (!string.IsNullOrWhiteSpace(credentialOutputPath))
        {
            var permitted = await CreateIntegrationCredentialAsync(page, webUrl, "CI telemetry read", "telemetry.read");
            var denied = await CreateIntegrationCredentialAsync(page, webUrl, "CI file read", "file.read");
            var httpMcpPermitted = await CreateIntegrationCredentialAsync(
                page, webUrl, "CI HTTP MCP discovery", "telemetry.read", "HTTP MCP gateway", "https://mcp.local.test/mcp", "mcp.discovery.read");
            var httpMcpDenied = await CreateIntegrationCredentialAsync(
                page, webUrl, "CI HTTP MCP denied discovery", "telemetry.read", "HTTP MCP gateway", "https://mcp.local.test/mcp");
            await VerifyMultiGrantWizardAsync(page, webUrl);
            await File.WriteAllLinesAsync(credentialOutputPath, [permitted, denied, httpMcpPermitted, httpMcpDenied]);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(credentialOutputPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        await page.GotoAsync(new Uri(webUrl, "setup").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        // Wait for the interactive render so ready text from prerendered HTML
        // cannot satisfy the assertion before hydration replaces that DOM.
        await page.GetByTestId("setup-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await page.GetByText("This installation is ready.").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        // Require the conservative form to retire within the existing timeout.
        await page.GetByTestId("setup-proof").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Detached });
        Assert.Equal(0, await page.GetByTestId("setup-proof").CountAsync());
        if (hybrid) await VerifyHybridOidcSignInAsync(browser, webUrl);
        Assert.Empty(pageErrors);
    }

    private static Uri RequireUri(string name) => Uri.TryCreate(RequireValue(name).TrimEnd('/') + "/", UriKind.Absolute, out var uri)
        ? uri
        : throw new InvalidOperationException($"{name} must be an absolute URI.");

    private static string RequireValue(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"{name} is required by the local-first Compose browser smoke test.");

    private static async Task RunDockerAsync(string operation, params string[] containerIds)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var start = new ProcessStartInfo("docker")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add(operation);
        foreach (var containerId in containerIds) start.ArgumentList.Add(containerId);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Docker could not be started.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException)
                {
                    if (!process.HasExited) throw;
                }
            }

            await process.WaitForExitAsync();
            await Task.WhenAll(standardOutput, standardError);
            throw new TimeoutException($"Docker {operation} did not finish within 60 seconds.");
        }

        await Task.WhenAll(standardOutput, standardError);
        if (process.ExitCode != 0 && operation == "run")
        {
            throw new InvalidOperationException(
                "The restarted API did not report isReady=true through /api/v2/setup/status within the bounded probe.");
        }

        Assert.Equal(0, process.ExitCode);
    }

    private static Task WaitForApiReadyAsync(string apiContainer, int httpPort = 9222, int attempts = 25) => RunDockerAsync(
        "run",
        "--rm",
        "--network",
        $"container:{apiContainer}",
        "alpine:3.22",
        "sh",
        "-ceu",
        $"""
        attempt=0
        while [ "$attempt" -lt {attempts} ]; do
          status="$(wget -q -T 1 -O - http://127.0.0.1:{httpPort}/api/v2/setup/status 2>/dev/null)" || status=""
          if printf '%s' "$status" | grep -Eq '"isReady"[[:space:]]*:[[:space:]]*true'; then
            exit 0
          fi
          attempt=$((attempt + 1))
          sleep 1
        done
        echo "API did not report isReady=true through /api/v2/setup/status within the bounded restart probe." >&2
        exit 1
        """);

    private static async Task<IPage> VerifyLocalSessionAfterHostRestartAsync(
        IBrowser browser, IPage page, Uri webUrl, string apiContainer, string webContainer, string? ingressContainer)
    {
        // Reuse only the real pre-restart Local ticket in a fresh browser context.
        // Neither an existing circuit nor another sign-in can satisfy this check.
        var cookies = (await page.Context.CookiesAsync(webUrl.ToString()))
            .Where(cookie => cookie.Name == "NetRatel.Local" || cookie.Name.StartsWith("NetRatel.LocalC", StringComparison.Ordinal))
            .ToArray();
        Assert.True(cookies.Any(cookie => cookie.Name == "NetRatel.Local"), "Local sign-in must issue its protected session cookie.");
        var before = await page.Context.APIRequest.GetAsync(new Uri(webUrl, "api/v2/local-auth/me").ToString());
        Assert.Equal(200, before.Status);
        using var beforeIdentity = JsonDocument.Parse(await before.TextAsync());
        var principalId = beforeIdentity.RootElement.GetProperty("principalId").GetString();
        Assert.False(string.IsNullOrWhiteSpace(principalId));
        var originalContext = page.Context;
        // Retire the old circuit before stopping its server. Its reconnect
        // navigation must not compete with the journey's next document load.
        await page.CloseAsync();

        if (!string.IsNullOrWhiteSpace(ingressContainer)) await RunDockerAsync("stop", ingressContainer);
        await RunDockerAsync("stop", apiContainer, webContainer);
        try
        {
            await RunDockerAsync("start", apiContainer);
            await WaitForApiReadyAsync(apiContainer);
        }
        finally
        {
            try { await RunDockerAsync("start", webContainer); }
            finally
            {
                if (!string.IsNullOrWhiteSpace(ingressContainer)) await RunDockerAsync("start", ingressContainer);
            }
        }
        // An async waitForFunction predicate can resolve false without polling.
        // Observe the real Web listener through the existing bounded startup probe.
        await WaitForApiReadyAsync(webContainer, httpPort: 9111, attempts: 60);

        await using var restoredContext = await browser.NewContextAsync(new BrowserNewContextOptions { IgnoreHTTPSErrors = IgnoreSyntheticHttpsErrors });
        var anonymousPage = await restoredContext.NewPageAsync();
        anonymousPage.SetDefaultTimeout(20_000);
        await anonymousPage.GotoAsync(new Uri(webUrl, "login").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        var anonymousStatus = await anonymousPage.EvaluateAsync<int>(
            "async () => (await fetch('/api/v2/local-auth/me', { credentials: 'same-origin', cache: 'no-store' })).status");
        Assert.Equal(401, anonymousStatus);
        // Login can finish initializing after the cookie changes and redirect
        // to / while Playwright is opening the protected page. End the
        // anonymous circuit before restoring the original ticket.
        await anonymousPage.CloseAsync();
        await restoredContext.AddCookiesAsync(cookies.Select(cookie => new Cookie
        {
            Name = cookie.Name, Value = cookie.Value, Domain = cookie.Domain, Path = cookie.Path,
            Expires = cookie.Expires, HttpOnly = cookie.HttpOnly, Secure = cookie.Secure, SameSite = cookie.SameSite
        }));
        var restoredTicket = await restoredContext.APIRequest.GetAsync(new Uri(webUrl, "api/v2/local-auth/me").ToString());
        Assert.Equal(200, restoredTicket.Status);
        using var restoredIdentity = JsonDocument.Parse(await restoredTicket.TextAsync());
        Assert.Equal(principalId, restoredIdentity.RootElement.GetProperty("principalId").GetString());
        var restoredPage = await restoredContext.NewPageAsync();
        restoredPage.SetDefaultTimeout(20_000);
        await restoredPage.GotoAsync(webUrl.ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        var after = await restoredPage.EvaluateAsync<JsonElement>("""
            async () => {
                const response = await fetch('/api/v2/local-auth/me', { credentials: 'same-origin', cache: 'no-store' });
                return { status: response.status, identity: response.ok ? await response.json() : null };
            }
            """);
        Assert.Equal(200, after.GetProperty("status").GetInt32());
        Assert.Equal(principalId, after.GetProperty("identity").GetProperty("principalId").GetString());
        await Assertions.Expect(restoredPage.Locator(".netratel-app-bar")).ToBeVisibleAsync(new() { Timeout = 20_000 });
        await AssertLocalTenantScopeAsync(restoredPage, webUrl, "Browser smoke tenant");
        Assert.False(await restoredPage.GetByTestId("local-login-submit").IsVisibleAsync());
        // Continue with the unchanged pre-restart cookie jar, without another
        // sign-in or an old circuit's automatic navigation.
        return await originalContext.NewPageAsync();
    }

    private static async Task VerifyHybridOidcSignInAsync(IBrowser browser, Uri webUrl)
    {
        // A separate context cannot authenticate using the Local ticket created
        // by the preceding setup, account-security and authorization journey.
        await using var context = await browser.NewContextAsync(new BrowserNewContextOptions { IgnoreHTTPSErrors = IgnoreSyntheticHttpsErrors });
        var anonymous = await context.APIRequest.GetAsync(new Uri(webUrl, "api/v1/tenants").ToString());
        Assert.Equal(401, anonymous.Status);
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        var errors = new List<string>();
        page.PageError += (_, error) => errors.Add(error);
        await page.GotoAsync(new Uri(webUrl, "login?ReturnUrl=%2Ftenants").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await WaitForLocalLoginClientAsync(page);
        await Assertions.Expect(page.GetByTestId("local-login-submit")).ToBeVisibleAsync(new() { Timeout = 20_000 });
        var oidcAction = page.Locator(".netratel-login-primary-action");
        await Assertions.Expect(oidcAction).ToHaveTextAsync("Sign in with your identity provider", new() { Timeout = 20_000 });
        await oidcAction.ClickAsync();
        await page.Locator("input[name='username']").FillAsync("netratel-test-operator", new() { Timeout = 60_000 });
        var callback = page.WaitForResponseAsync(response =>
            Uri.TryCreate(response.Url, UriKind.Absolute, out var uri) &&
            uri.GetLeftPart(UriPartial.Path) == new Uri(webUrl, "signin-oidc").ToString());
        await page.Locator("form").EvaluateAsync("form => form.submit()");
        Assert.Equal(302, (await callback).Status);
        await page.WaitForURLAsync(new Uri(webUrl, "tenants").ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        var cookies = await context.CookiesAsync();
        Assert.True(cookies.Any(cookie => cookie.Name.StartsWith(".AspNetCore.Cookies", StringComparison.Ordinal)), "Hybrid SSO must issue its browser session cookie.");
        var hasLocalCookie = cookies.Any(cookie => cookie.Name == "NetRatel.Local");
        Assert.False(hasLocalCookie, "Hybrid SSO must authenticate without a Local session ticket.");
        Assert.Equal(200, await page.EvaluateAsync<int>("async () => (await fetch('/api/v1/tenants')).status"));
        await page.GotoAsync(new Uri(webUrl, "account/security").ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        await Assertions.Expect(page.GetByTestId("account-security-managed")).ToBeVisibleAsync(new() { Timeout = 20_000 });
        Assert.Equal(0, await page.GetByTestId("open-password-dialog").CountAsync());
        await CaptureReviewScreenshotAsync(page, "hybrid-oidc-account");
        await page.GotoAsync(new Uri(webUrl, "auth/logout").ToString(), new() { WaitUntil = WaitUntilState.DOMContentLoaded });
        Assert.Equal(401, await page.EvaluateAsync<int>("async () => (await fetch('/api/v1/tenants')).status"));
        Assert.Empty(errors);
    }

    private static bool IgnoreSyntheticHttpsErrors => Environment.GetEnvironmentVariable("NETRATEL_LOCAL_FIRST_IGNORE_HTTPS_ERRORS") == "true";

    private static async Task CaptureReviewScreenshotAsync(IPage page, string name)
    {
        var configuredDirectory = Environment.GetEnvironmentVariable("NETRATEL_REVIEW_SCREENSHOT_DIR");
        var directory = string.IsNullOrWhiteSpace(configuredDirectory)
            ? Path.Combine("TestResults", "local-first", "screenshots") : configuredDirectory;
        Directory.CreateDirectory(directory);
        await page.ScreenshotAsync(new PageScreenshotOptions
        {
            Path = Path.Combine(directory, $"{name}.png"),
            FullPage = true,
            Animations = ScreenshotAnimations.Disabled
        });
    }

    private static async Task AssertDialogLayoutAsync(IPage page, string name, bool captureSafeContent)
    {
        var initial = page.ViewportSize ?? throw new InvalidOperationException("A fixed browser viewport is required.");
        foreach (var (width, height, label) in new[]
                 {
                     (1366, 768, "desktop"),
                     (1920, 1080, "wide"),
                     (768, 900, "tablet"),
                     (390, 844, "phone"),
                     (320, 640, "small-phone"),
                     (640, 250, "zoom-200-short")
                 })
        {
            await page.SetViewportSizeAsync(width, height);
            var dialog = page.Locator(".mud-dialog:visible").Last;
            await dialog.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
            var fits = await dialog.EvaluateAsync<bool>("""
                dialog => {
                    const bounds = dialog.getBoundingClientRect();
                    return bounds.left >= -2 && bounds.right <= innerWidth + 2 &&
                           bounds.top >= -2 && bounds.bottom <= innerHeight + 2;
                }
                """);
            Assert.True(fits, $"{name} dialog exceeds the {label} viewport.");
            var content = dialog.Locator(".mud-dialog-content");
            Assert.True(await content.EvaluateAsync<bool>("element => element.scrollWidth <= element.clientWidth + 2"),
                $"{name} dialog content has horizontal overflow at {label}.");
            var scrolls = await content.EvaluateAsync<bool>("""
                element => {
                    if (element.scrollHeight <= element.clientHeight + 2) return true;
                    element.scrollTop = element.scrollHeight;
                    return element.scrollTop > 0;
                }
                """);
            Assert.True(scrolls, $"{name} dialog content cannot scroll at {label}.");
            var actions = dialog.Locator(".mud-dialog-actions");
            await actions.ScrollIntoViewIfNeededAsync();
            Assert.True(await actions.EvaluateAsync<bool>("element => { const bounds = element.getBoundingClientRect(); return bounds.bottom <= innerHeight + 2 && bounds.top >= -2; }"),
                $"{name} dialog actions are unreachable at {label}.");
            Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth + 2"),
                $"{name} dialog widens the page at {label}.");
            if (captureSafeContent) await CaptureReviewScreenshotAsync(page, $"{name}-{label}");
        }
        await page.SetViewportSizeAsync(initial.Width, initial.Height);
    }

    private static async Task VerifyDeploymentLinkJourneyAsync(IBrowser browser, IPage page, Uri webUrl)
    {
        const string version = "9.8.7";
        await page.GotoAsync(new Uri(webUrl, "clients/mgmt").ToString(),
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("clients-mgmt-interactive").WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Attached
        });
        await page.GetByRole(AriaRole.Button, new() { Name = "Advanced: upload artifact" }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "Upload legacy artifact" }).ClickAsync();
        var uploadDialog = page.Locator(".mud-dialog:visible").Filter(new() { HasText = "Runtime Identifier" }).Last;
        var runtimeSelector = page.GetByTestId("upload-runtime-selector");
        await runtimeSelector.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await runtimeSelector.Locator(".upload-runtime-select-control").ClickAsync();
        await page.GetByRole(AriaRole.Option, new() { Name = "Linux (x64)" }).ClickAsync();
        await uploadDialog.GetByRole(AriaRole.Textbox, new() { Name = "Version" }).FillAsync(version);
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            const string prefix = "netratel-client-linux-x64/";
            var manifest = zip.CreateEntry(prefix + "netratel-client-manifest.json");
            await using (var writer = new StreamWriter(manifest.Open(), new UTF8Encoding(false)))
                await writer.WriteAsync("{\"schema\":\"netratel.client.manifest.v1\",\"product\":\"NetRatel.Client\",\"version\":\"9.8.7\",\"runtimeId\":\"linux-x64\",\"commitSha\":\"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa\",\"executable\":\"NetRatel.Client\"}");
            var executable = zip.CreateEntry(prefix + "NetRatel.Client");
            await using var content = new StreamWriter(executable.Open(), Encoding.UTF8);
            await content.WriteAsync("disposable manifest fixture; never execute");
        }
        await uploadDialog.Locator("input[type=file]").SetInputFilesAsync(new FilePayload
        {
            Name = "fixture-client.zip", MimeType = "application/zip", Buffer = buffer.ToArray()
        });
        await uploadDialog.GetByRole(AriaRole.Button, new() { Name = "Upload", Exact = true }).ClickAsync();
        await page.WaitForFunctionAsync("""
            () => {
                const dialog = document.querySelector('.mud-dialog');
                return !dialog || dialog.getClientRects().length === 0 || !!dialog.querySelector('.mud-alert-error');
            }
            """);
        var uploadError = uploadDialog.Locator(".mud-alert-error");
        if (await uploadError.CountAsync() > 0)
            Assert.Fail($"Disposable artifact upload failed: {await uploadError.InnerTextAsync()}");
        await uploadDialog.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Hidden });

        // Upstream releases occupy the first pages. A local-only upload is
        // discoverable immediately through the local inventory filter.
        var filters = page.GetByTestId("github-release-catalogue").Locator(".release-filters");
        await filters.GetByRole(AriaRole.Combobox, new() { Name = "Local state", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Option, new() { Name = "Stored locally", Exact = true }).ClickAsync();
        await Assertions.Expect(filters.GetByText("Stored locally", new() { Exact = true })).ToBeVisibleAsync();
        var artifactRow = page.GetByTestId("github-release-table").GetByRole(AriaRole.Row).Filter(new() { HasText = version });
        await artifactRow.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await artifactRow.GetByRole(AriaRole.Button, new() { Name = "Generate install script", Exact = true }).ClickAsync();
        await AssertDialogLayoutAsync(page, "deployment-script-input", captureSafeContent: true);

        var downloads = 0;
        page.Download += (_, _) => Interlocked.Increment(ref downloads);
        await page.GetByRole(AriaRole.Button, new() { Name = "Generate link" }).ClickAsync();
        await page.GetByText("Generated install link", new() { Exact = true }).WaitForAsync();
        Assert.Equal(0, downloads);
        var publicUrl = await page.GetByLabel("Public script URL", new() { Exact = true }).Locator("code").InnerTextAsync();
        var command = await page.GetByLabel("Install command", new() { Exact = true }).Locator("code").InnerTextAsync();
        var publicOrigin = InstallLinkPublicOrigin();
        Assert.StartsWith(publicOrigin + "/clients/install/", publicUrl);
        Assert.Contains(publicUrl, command);
        var previewScript = await ReadGeneratedScriptPreviewAsync(page, version);
        await AssertDialogLayoutAsync(page, "deployment-script-result", captureSafeContent: false);

        await using var anonymous = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = IgnoreSyntheticHttpsErrors
        });
        var path = new Uri(publicUrl).PathAndQuery;
        var routedUrl = new Uri(webUrl, path).ToString();
        var firstFetch = await anonymous.APIRequest.GetAsync(routedUrl);
        Assert.True(firstFetch.Ok, "The public script must be reachable through Web routing without an authentication cookie.");
        var fetchedScript = await firstFetch.TextAsync();
        Assert.Equal(fetchedScript, previewScript);
        Assert.StartsWith("#!/usr/bin/env bash", fetchedScript);
        Assert.Contains($"API_BASE='{publicOrigin}'", fetchedScript);
        Assert.Contains($"GATEWAY_ENDPOINT='{publicOrigin}'", fetchedScript);
        Assert.Contains("no-store", firstFetch.Headers["cache-control"]);
        var head = await anonymous.APIRequest.HeadAsync(routedUrl);
        Assert.True(head.Ok);
        Assert.Empty(await head.BodyAsync());
        var secondFetch = await anonymous.APIRequest.GetAsync(routedUrl);
        Assert.True(secondFetch.Ok);
        var explicitDownload = await page.RunAndWaitForDownloadAsync(
            () => page.GetByText("Download script", new() { Exact = true }).ClickAsync());
        await using (var downloaded = await explicitDownload.CreateReadStreamAsync())
        using (var reader = new StreamReader(downloaded, Encoding.UTF8))
            Assert.Equal(fetchedScript, await reader.ReadToEndAsync());
        Assert.Equal(1, downloads);
        var deploymentDialog = page.GetByLabel("Generate deployment script", new() { Exact = true });
        await deploymentDialog.GetByRole(AriaRole.Button, new() { Name = "Copy URL", Exact = true }).ClickAsync();
        // Upload notifications can still be visible while the clipboard callback runs.
        var copyStatus = deploymentDialog.GetByRole(AriaRole.Status).Filter(new() { HasText = "clipboard" });
        await copyStatus.WaitForAsync();
        Assert.Contains(await copyStatus.InnerTextAsync(), new[]
        {
            "Copied to clipboard.", "Clipboard unavailable. Select and copy the text above."
        });
        await page.GetByRole(AriaRole.Button, new() { Name = "Refresh status" }).ClickAsync();
        await page.GetByText("1 of 1 enrollments remain.", new() { Exact = false }).WaitForAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Revoke link" }).ClickAsync();
        await page.GetByText("This link has been revoked.", new() { Exact = false }).WaitForAsync();
        Assert.Equal(404, (await anonymous.APIRequest.GetAsync(routedUrl)).Status);
        Assert.Equal(1, downloads);
        await deploymentDialog.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
    }

    private static string InstallLinkPublicOrigin() =>
        (Environment.GetEnvironmentVariable("NETRATEL_INSTALL_LINK_PUBLIC_ORIGIN") ?? "https://netratel.example")
        .TrimEnd('/');

    private static async Task VerifyPublishedClientInstallAsync(IBrowser browser, IPage page, Uri webUrl)
    {
        var version = RequireValue("NETRATEL_LOCAL_FIRST_PUBLISHED_RELEASE_VERSION");
        var escapedVersion = System.Text.RegularExpressions.Regex.Escape(version);
        var certificate = RequireValue("NETRATEL_LOCAL_FIRST_CA_CERT");
        Assert.True(File.Exists(certificate));
        await page.GotoAsync(new Uri(webUrl, "clients/mgmt").ToString(),
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("clients-mgmt-interactive").WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Attached
        });
        var release = page.GetByTestId("github-release-table").GetByRole(AriaRole.Row)
            .Filter(new()
            {
                Has = page.Locator("td[data-label='Release'] .mud-typography-caption").Filter(new()
                {
                    HasTextRegex = new System.Text.RegularExpressions.Regex("^" + escapedVersion + @"\s+·\s+")
                })
            });
        await release.WaitForAsync(new LocatorWaitForOptions { Timeout = 60_000 });
        Assert.Contains("linux-x64", await release.InnerTextAsync());
        await release.GetByRole(AriaRole.Button, new() { Name = "Download release pack into this instance", Exact = true }).ClickAsync();
        await release.Filter(new()
        {
            Has = page.Locator("td[data-label='Source / local state']").Filter(new()
            {
                HasTextRegex = new System.Text.RegularExpressions.Regex(@"Local:\s+(Imported|Published)")
            })
        }).WaitForAsync(new LocatorWaitForOptions { Timeout = 300_000 });

        // Imported packs must be approved before issuing a real installer link.
        var approve = release.GetByRole(AriaRole.Button, new() { Name = "Approve verified import", Exact = true });
        if (await approve.CountAsync() != 0)
        {
            await approve.ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Publish", Exact = true }).ClickAsync();
        }
        await release.GetByRole(AriaRole.Button, new() { Name = "Choose runtime for install script", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Menuitem, new() { Name = "linux-x64", Exact = true }).ClickAsync();
        var dialog = page.GetByLabel("Generate deployment script");
        await dialog.GetByRole(AriaRole.Checkbox, new() { Name = "Install as Service" }).UncheckAsync();
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Generate link" }).ClickAsync();
        await page.GetByText("Generated install link", new() { Exact = true }).WaitForAsync();
        var command = await dialog.GetByLabel("Install command", new() { Exact = true }).Locator("code").InnerTextAsync();
        var publicUrl = await dialog.GetByLabel("Public script URL", new() { Exact = true }).Locator("code").InnerTextAsync();
        Assert.StartsWith(webUrl.GetLeftPart(UriPartial.Authority) + "/clients/install/", publicUrl);
        Assert.Contains(publicUrl, command);
        Assert.Contains("curl -fsSL", command);
        Assert.Contains("pipefail", command);
        await ReadGeneratedScriptPreviewAsync(page, version);
        await using var anonymous = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = IgnoreSyntheticHttpsErrors
        });
        // This context has no login cookie. The test certificate is trusted by
        // the native curl and .NET client through the standard CA variables.
        var directory = Path.Combine(Path.GetTempPath(), "netratel-native-install-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var username = "netratelci" + Guid.NewGuid().ToString("N")[..8];
        const string home = "/var/lib/netratel";
        var userCreated = false;
        try
        {
            Assert.False(Directory.Exists(home), "The disposable runner already has a NetRatel machine-wide state directory.");
            await RunNativeUserManagementAsync("chmod", "755", directory);
            var trustedCertificate = Path.Combine(directory, "ca.crt");
            File.Copy(certificate, trustedCertificate);
            await RunNativeUserManagementAsync("chmod", "644", trustedCertificate);
            await RunNativeUserManagementAsync("useradd", "--system", "--create-home", "--home-dir", home,
                "--shell", "/usr/sbin/nologin", username);
            userCreated = true;
            var root = Path.Combine(home, "root");
            await RunIsolatedNativeCommandAsync(username, "bash", ["-o", "pipefail", "-c", command], home,
                trustedCertificate, root);
            var executable = Path.Combine(root, "versions", version, "NetRatel.Client");
            var manifest = Path.Combine(root, "versions", version, "netratel-client-manifest.json");
            await RunIsolatedNativeCommandAsync(username, "test", ["-s", executable], home, trustedCertificate, root);
            await RunIsolatedNativeCommandAsync(username, "python3",
                ["-c", "import json,sys; assert json.load(open(sys.argv[1], encoding='utf-8-sig'))['version'] == sys.argv[2]", manifest, version],
                home, trustedCertificate, root);
            await RunIsolatedNativeCommandAsync(username, "test",
                ["-s", Path.Combine(home, "agent.dat")], home, trustedCertificate, root);
            await RunIsolatedNativeCommandAsync(username, executable,
                ["--auth-check", "--api", webUrl.GetLeftPart(UriPartial.Authority)], home, trustedCertificate, root);
            Assert.Equal(404, (await anonymous.APIRequest.GetAsync(publicUrl)).Status);
        }
        finally
        {
            try
            {
                if (userCreated)
                    await RunNativeUserManagementAsync("userdel", "--remove", username);
            }
            finally
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        await dialog.GetByRole(AriaRole.Button, new() { Name = "Close", Exact = true }).ClickAsync();
    }

    private static async Task<string> ReadGeneratedScriptPreviewAsync(IPage page, string version)
    {
        // Read the live model: Monaco virtualizes its rendered lines, so InnerText
        // cannot prove that the complete generated script is present.
        await page.WaitForFunctionAsync("""
            () => {
                const container = document.querySelector('.generated-install-script-preview .monaco-editor-container');
                const editor = container && window.blazorMonaco?.editor?.getEditor(container.id, true);
                return !!editor?.getModel() && editor.getValue().length > 0;
            }
            """);
        var preview = page.GetByLabel("Generated script preview", new() { Exact = true });
        Assert.True(await preview.EvaluateAsync<bool>("""
            element => {
                const container = element.querySelector('.monaco-editor-container');
                const editor = window.blazorMonaco.editor.getEditor(container.id);
                const bounds = element.getBoundingClientRect();
                const viewport = editor.getDomNode().getBoundingClientRect();
                return editor.getRawOptions().readOnly === true && editor.getModel().getLanguageId() === 'shell'
                    && viewport.height > 0 && viewport.bottom <= bounds.bottom;
            }
            """), "The actual generated Bash editor must be read-only and fit inside its preview.");
        var script = await preview.EvaluateAsync<string>("""
            element => window.blazorMonaco.editor.getEditor(element.querySelector('.monaco-editor-container').id).getValue()
            """);
        Assert.Contains(version, script);
        await preview.EvaluateAsync("""
            element => window.blazorMonaco.editor.getEditor(element.querySelector('.monaco-editor-container').id).focus()
            """);
        await page.Keyboard.TypeAsync("read-only probe");
        Assert.Equal(script, await preview.EvaluateAsync<string>("""
            element => window.blazorMonaco.editor.getEditor(element.querySelector('.monaco-editor-container').id).getValue()
            """));
        return script;
    }

    private static async Task RunIsolatedNativeCommandAsync(string username, string executable, IReadOnlyList<string> arguments,
        string home, string certificate, string root)
    {
        var start = new ProcessStartInfo("sudo")
        {
            WorkingDirectory = Path.GetDirectoryName(home)!,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        start.ArgumentList.Add("-u");
        start.ArgumentList.Add(username);
        start.ArgumentList.Add("--");
        start.ArgumentList.Add("env");
        start.ArgumentList.Add($"HOME={home}");
        start.ArgumentList.Add($"CURL_CA_BUNDLE={certificate}");
        start.ArgumentList.Add($"SSL_CERT_FILE={certificate}");
        start.ArgumentList.Add($"NetRatel_ROOT={root}");
        start.ArgumentList.Add($"NetRatel_STATE={Path.Combine(home, "state")}");
        start.ArgumentList.Add("NO_PROXY=netratel.example,localhost,127.0.0.1");
        start.ArgumentList.Add("no_proxy=netratel.example,localhost,127.0.0.1");
        start.ArgumentList.Add(executable);
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Native client process did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try { await process.WaitForExitAsync(deadline.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("Native client install or authentication exceeded four minutes.");
        }
        await Task.WhenAll(output, error);
        Assert.True(process.ExitCode == 0,
            $"Isolated native command {Path.GetFileName(executable)} failed with exit code {process.ExitCode}. Output is suppressed because it may contain an enrollment capability.");
    }

    private static async Task RunNativeUserManagementAsync(params string[] arguments)
    {
        var start = new ProcessStartInfo("sudo")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Native test user command did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        await Task.WhenAll(output, error);
        Assert.True(process.ExitCode == 0, $"Native test user command failed: {arguments[0]}.");
    }

    private static readonly FirstPaintCase[] FirstPaintCases =
    [
        new(ColorScheme.Dark, " system ", "dark", "rgb(12, 15, 19)", "rgba(23,28,35,1)", "rgba(5, 13, 34, 0.84)", "rgb(21, 25, 31)", "rgb(18, 23, 29)", "rgb(237, 241, 245)", "rgb(255, 255, 255)"),
        new(ColorScheme.Light, " DARK ", "dark", "rgb(12, 15, 19)", "rgba(23,28,35,1)", "rgba(5, 13, 34, 0.84)", "rgb(21, 25, 31)", "rgb(18, 23, 29)", "rgb(237, 241, 245)", "rgb(255, 255, 255)"),
        new(ColorScheme.Dark, " light ", "light", "rgb(245, 247, 250)", "rgba(255,255,255,1)", "rgba(252, 254, 255, 0.92)", "rgb(255, 255, 255)", "rgb(255, 255, 255)", "rgb(21, 34, 51)", "rgb(0, 0, 0)"),
    ];

    private static async Task AssertFirstPaintAsync(
        IBrowser browser,
        Uri webUrl,
        FirstPaintCase themeCase,
        string path,
        string surfaceSelector,
        IReadOnlyList<BrowserContextCookiesResult>? cookies = null,
        bool requireApplicationSurfaces = false,
        bool requireInput = true)
    {
        await using var firstPaintContext = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            ColorScheme = themeCase.ColorScheme,
            ViewportSize = new ViewportSize { Width = 1280, Height = 900 },
            IgnoreHTTPSErrors = IgnoreSyntheticHttpsErrors,
        });
        if (cookies is { Count: > 0 })
        {
            await firstPaintContext.AddCookiesAsync(cookies.Select(cookie => new Cookie
            {
                Name = cookie.Name,
                Value = cookie.Value,
                Domain = cookie.Domain,
                Path = cookie.Path,
                Expires = cookie.Expires,
                HttpOnly = cookie.HttpOnly,
                Secure = cookie.Secure,
                SameSite = cookie.SameSite,
                PartitionKey = cookie.PartitionKey,
            }));
        }

        var serializedPreference = System.Text.Json.JsonSerializer.Serialize(themeCase.Preference);
        var serializedSurfaceSelector = System.Text.Json.JsonSerializer.Serialize(surfaceSelector);
        var requireDashboardInput = requireApplicationSurfaces && requireInput;
        var serializedDashboardInput = System.Text.Json.JsonSerializer.Serialize(requireDashboardInput);
        await firstPaintContext.AddInitScriptAsync($$"""
            (() => {
                const preference = {{serializedPreference}};
                window.__netratelThemeFirstPaintSurface = {{serializedSurfaceSelector}};
                localStorage.setItem('netratel.theme.preference', preference);
                const samples = [];
                let observing = true;
                const capture = () => {
                    const body = document.body;
                    const surface = document.querySelector(window.__netratelThemeFirstPaintSurface);
                    const appbar = document.querySelector('.netratel-app-bar');
                    const drawer = document.querySelector('.netratel-app-drawer');
                    const textSurface = document.querySelector('h1, .netratel-app-bar, .netratel-login-panel');
                    const input = {{serializedDashboardInput}}
                        ? Array.from(document.querySelectorAll('.dashboard-tenant [role="combobox"]'))
                            .find(element => element.getClientRects().length > 0 && getComputedStyle(element).visibility !== 'hidden')
                        : document.querySelector('input');
                    if (body && surface && surface.getBoundingClientRect().height > 0) {
                        samples.push({
                            theme: document.documentElement.dataset.netratelTheme,
                            scheme: getComputedStyle(document.documentElement).colorScheme,
                            body: getComputedStyle(body).backgroundColor,
                            text: textSurface ? getComputedStyle(textSurface).color : '',
                            surface: getComputedStyle(document.documentElement).getPropertyValue('--mud-palette-surface').trim(),
                            visibleSurface: getComputedStyle(surface).backgroundColor,
                            appbar: appbar ? getComputedStyle(appbar).backgroundColor : '',
                            drawer: drawer ? getComputedStyle(drawer).backgroundColor : '',
                            input: input ? getComputedStyle(input).color : ''
                        });
                    }
                    if (observing) requestAnimationFrame(capture);
                };
                window.__netratelThemeFirstPaint = { samples, requireDashboardInput: {{serializedDashboardInput}}, stop: () => { observing = false; } };
                requestAnimationFrame(capture);
            })();
            """);

        var releaseRuntime = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await firstPaintContext.RouteAsync("**/_framework/blazor.web.js", async route =>
        {
            await releaseRuntime.Task;
            await route.ContinueAsync();
        });

        var page = await firstPaintContext.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        try
        {
            await page.GotoAsync(new Uri(webUrl, path).ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.Commit });
            await page.Locator(surfaceSelector).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
            if (requireDashboardInput)
                await Assertions.Expect(page.Locator(".dashboard-tenant").GetByRole(AriaRole.Combobox, new() { Name = "Tenant", Exact = true }))
                    .ToBeVisibleAsync(new() { Timeout = 20_000 });
            await page.WaitForFunctionAsync("""
                () => {
                    const state = window.__netratelThemeFirstPaint;
                    const sample = state.samples.at(-1);
                    return sample && (!state.requireDashboardInput || sample.input !== '');
                }
                """);
            var expectedVisibleSurface = requireApplicationSurfaces ? themeCase.Appbar : themeCase.VisibleSurface;

            var firstPaint = await page.EvaluateAsync<string[]>("""
                () => {
                    const sample = window.__netratelThemeFirstPaint.samples.at(-1);
                    return [sample.theme, sample.scheme, sample.body, sample.text, sample.surface, sample.visibleSurface, sample.appbar, sample.drawer, sample.input];
                }
                """);
            Assert.Equal(themeCase.ExpectedTheme, firstPaint[0]);
            Assert.Equal(themeCase.ExpectedTheme, firstPaint[1]);
            Assert.Equal(themeCase.Background, firstPaint[2]);
            Assert.Equal(themeCase.Text, firstPaint[3]);
            Assert.Equal(themeCase.Surface, firstPaint[4]);
            Assert.Equal(expectedVisibleSurface, firstPaint[5]);
            if (requireInput)
            {
                Assert.Equal(requireDashboardInput ? themeCase.Text : themeCase.Input, firstPaint[8]);
            }
            else
            {
                Assert.Empty(firstPaint[8]);
            }
            if (requireApplicationSurfaces)
            {
                Assert.Equal(themeCase.Appbar, firstPaint[6]);
                Assert.Equal(themeCase.Drawer, firstPaint[7]);
            }

            releaseRuntime.TrySetResult();
            await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
            await page.WaitForFunctionAsync("""
                expected => {
                    const surface = document.querySelector(window.__netratelThemeFirstPaintSurface);
                    return surface && getComputedStyle(document.body).backgroundColor === expected.background &&
                        getComputedStyle(document.documentElement).getPropertyValue('--mud-palette-surface').trim() === expected.surface &&
                        getComputedStyle(surface).backgroundColor === expected.visibleSurface &&
                        document.documentElement.dataset.netratelTheme === expected.theme;
                }
                """, new { background = themeCase.Background, surface = themeCase.Surface, visibleSurface = expectedVisibleSurface, theme = themeCase.ExpectedTheme });
        }
        finally
        {
            releaseRuntime.TrySetResult();
            await page.EvaluateAsync("() => window.__netratelThemeFirstPaint?.stop()").ConfigureAwait(false);
        }
    }

    private sealed record FirstPaintCase(
        ColorScheme ColorScheme,
        string Preference,
        string ExpectedTheme,
        string Background,
        string Surface,
        string VisibleSurface,
        string Appbar,
        string Drawer,
        string Text,
        string Input);

    private static async Task VerifyDeploymentBrandingAsync(IPage page, Uri webUrl)
    {
        await page.GotoAsync(new Uri(webUrl, "admin/branding").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("deployment-branding-page").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByTestId("deployment-branding-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        var applicationName = page.GetByLabel("Application name");
        await applicationName.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await applicationName.FillAsync("Browser branding example");
        foreach (var label in new[] { "Site URL", "Gateway URL" })
        {
            var field = page.GetByLabel(label);
            if (await field.IsDisabledAsync())
                Assert.Equal(InstallLinkPublicOrigin(), await field.InputValueAsync());
            else
                await field.FillAsync(InstallLinkPublicOrigin());
        }
        await applicationName.PressAsync("Tab");
        await page.GetByTestId("branding-save").ClickAsync();
        await page.GetByText("Branding saved.", new PageGetByTextOptions { Exact = false })
            .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });

        var png = Convert.FromBase64String(await page.EvaluateAsync<string>("""
            () => {
                const canvas = document.createElement('canvas');
                canvas.width = canvas.height = 16;
                const context = canvas.getContext('2d');
                context.fillStyle = '#167c80';
                context.fillRect(0, 0, 16, 16);
                return canvas.toDataURL('image/png').split(',')[1];
            }
            """));
        var lightLogo = page.GetByRole(AriaRole.Img, new() { Name = "Light logo", Exact = true });
        var originalLogoUrl = await lightLogo.GetAttributeAsync("src");
        await lightLogo.Locator("..").Locator("input[type=file]").SetInputFilesAsync(new FilePayload
        {
            Name = "browser-branding.png", MimeType = "image/png", Buffer = png
        });
        await page.GetByText("Asset uploaded and versioned for browser cache invalidation.", new() { Exact = true })
            .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await Assertions.Expect(lightLogo).ToHaveAttributeAsync("src",
            new System.Text.RegularExpressions.Regex(@"^/api/v2/branding/assets/[a-f0-9]{32}\?v=\d+$"), new() { Timeout = 20_000 });
        var uploadedLogoUrl = await lightLogo.GetAttributeAsync("src");
        Assert.NotEqual(originalLogoUrl, uploadedLogoUrl);
        var assetResponse = await page.Context.APIRequest.GetAsync(new Uri(webUrl, uploadedLogoUrl!).ToString());
        Assert.Equal(200, assetResponse.Status);
        Assert.StartsWith("image/png", assetResponse.Headers["content-type"]);
        var servedAsset = await assetResponse.BodyAsync();
        Assert.True(png.SequenceEqual(servedAsset), "The published branding asset must retain the uploaded PNG bytes.");

        var directory = Path.Combine(
            Environment.GetEnvironmentVariable("NETRATEL_REVIEW_SCREENSHOT_DIR")
                ?? Path.GetFullPath("TestResults/local-first/screenshots"),
            "branding");
        Directory.CreateDirectory(directory);
        foreach (var (theme, width, height, name) in new[]
                 {
                     ("light", 1440, 900, "desktop"),
                     ("dark", 390, 844, "mobile")
                 })
        {
            await page.EvaluateAsync<bool>("mode => { localStorage.setItem('netratel.theme.preference', mode); return true; }", theme);
            await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            await page.GetByTestId("deployment-branding-page").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
            await page.SetViewportSizeAsync(width, height);
            var preview = page.GetByTestId("branding-preview");
            await preview.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
            Assert.Contains("Browser branding example", await preview.InnerTextAsync());
            await Assertions.Expect(preview.Locator("img")).ToHaveAttributeAsync("src", uploadedLogoUrl!, new() { Timeout = 20_000 });
            await page.WaitForFunctionAsync("""
                () => {
                    const image = document.querySelector('[data-testid="branding-preview"] img');
                    return image?.complete && image.naturalWidth === 16 && image.naturalHeight === 16;
                }
                """);
            Assert.Equal(InstallLinkPublicOrigin(), await page.GetByLabel("Site URL").InputValueAsync());
            Assert.Equal(InstallLinkPublicOrigin(), await page.GetByLabel("Gateway URL").InputValueAsync());
            await page.ScreenshotAsync(new PageScreenshotOptions
            {
                Path = Path.Combine(directory, $"custom-{theme}-{name}.png"),
                Animations = ScreenshotAnimations.Disabled
            });
        }

        await page.SetViewportSizeAsync(1440, 900);
        await page.GotoAsync(webUrl.ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        if (Environment.GetEnvironmentVariable("NETRATEL_BROWSER_SMOKE_EXPECT_CURRENT_SHELL") != "false")
        {
            var response = await page.Context.APIRequest.GetAsync(new Uri(webUrl, "api/v2/branding").ToString());
            Assert.True(response.Ok, $"Public branding returned HTTP {response.Status}.");
            using var branding = JsonDocument.Parse(await response.TextAsync());
            Assert.Equal("Browser branding example", branding.RootElement.GetProperty("applicationName").GetProperty("value").GetString());
            foreach (var (width, height) in new[] { (1440, 900), (390, 844) })
            {
                var previousWidth = page.ViewportSize?.Width ?? width;
                await page.SetViewportSizeAsync(width, height);
                var search = page.GetByTestId("global-search");
                await Assertions.Expect(search).ToBeVisibleAsync(new() { Timeout = 20_000 });
                await Assertions.Expect(search).ToHaveAttributeAsync("aria-label", "Search Browser branding example", new() { Timeout = 20_000 });
                await Assertions.Expect(search.Locator("span")).ToHaveTextAsync("Search Browser branding example", new() { Timeout = 20_000 });
                var drawer = page.Locator("#nav-drawer");
                if (previousWidth >= 1280 && width < 1280)
                    await Assertions.Expect(drawer).ToHaveClassAsync(new System.Text.RegularExpressions.Regex(@"(^|\s)mud-drawer--closed(\s|$)"), new() { Timeout = 20_000 });
                var navigation = page.GetByRole(AriaRole.Navigation, new() { Name = "Primary navigation", Exact = true });
                if (await drawer.EvaluateAsync<bool>("element => element.classList.contains('mud-drawer--closed')") || !await navigation.IsVisibleAsync())
                    await page.GetByTestId("navigation-toggle").ClickAsync();
                var dashboard = navigation.GetByRole(AriaRole.Link, new() { Name = "Dashboard", Exact = true });
                await Assertions.Expect(dashboard).ToBeVisibleAsync(new() { Timeout = 20_000 });
                await Assertions.Expect(dashboard).ToBeInViewportAsync(new() { Ratio = 0.9f, Timeout = 20_000 });
                await Assertions.Expect(dashboard).ToHaveAttributeAsync("href", "/", new() { Timeout = 20_000 });
                await dashboard.FocusAsync();
                await Assertions.Expect(dashboard).ToBeFocusedAsync(new() { Timeout = 20_000 });
                Assert.False(await page.EvaluateAsync<bool>("() => document.documentElement.scrollWidth > innerWidth"));
                await CaptureReviewScreenshotAsync(page, $"branding-navbar-{width}x{height}");
            }
        }
        else
        {
            var applicationBrand = page.Locator(".netratel-nav-brand img");
            await applicationBrand.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
            await Assertions.Expect(applicationBrand).ToHaveAttributeAsync("alt", "Browser branding example", new() { Timeout = 20_000 });
            // Let any overlapping prerender/interactive branding read complete. A
            // stale response must not revert the accepted persisted presentation.
            await page.WaitForTimeoutAsync(500);
            Assert.Equal("Browser branding example", await applicationBrand.GetAttributeAsync("alt"));
        }
        Assert.Equal(0, await page.Locator(".netratel-appbar-brand").CountAsync());
    }

    private static async Task<string> CreateIntegrationCredentialAsync(
        IPage page,
        Uri webUrl,
        string name,
        string permission,
        string? purpose = null,
        string? resource = null,
        string? instancePermission = null)
    {
        await page.GotoAsync(new Uri(webUrl, "account/integration-credentials?tab=credentials").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("integration-credentials-page").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByTestId("integration-credentials-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        var existingCredentials = await ReadCredentialCountAsync(page);
        await page.GetByTestId("open-create-integration").ClickAsync();
        if (name == "CI telemetry read") await AssertDialogLayoutAsync(page, "integration-connection", captureSafeContent: true);
        await page.GetByTestId("credential-name").FillAsync(name);
        await page.GetByTestId("credential-name").PressAsync("Tab");
        if (!string.IsNullOrWhiteSpace(purpose))
        {
            await page.GetByRole(AriaRole.Combobox, new PageGetByRoleOptions { Name = "Connection type" }).ClickAsync();
            await page.GetByRole(AriaRole.Option, new PageGetByRoleOptions { Name = purpose, Exact = true }).ClickAsync();
            await page.GetByTestId("credential-resource").FillAsync(resource ?? throw new InvalidOperationException("An HTTP MCP resource is required."));
        }
        await NextCredentialStepAsync(page, "Server access");
        if (!string.IsNullOrWhiteSpace(instancePermission))
            await page.GetByTestId($"credential-instance-permission-{instancePermission}").CheckAsync();
        await NextCredentialStepAsync(page, "Tenant access");
        var bootstrapTenantId = await SelectBootstrapTenantGrantAsync(page);
        if (name == "CI telemetry read") await AssertDialogLayoutAsync(page, "integration-access", captureSafeContent: true);
        if (name == "CI telemetry read")
        {
            await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Back" }).ClickAsync();
            await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Back" }).ClickAsync();
            Assert.Equal(name, await page.GetByTestId("credential-name").InputValueAsync());
            await NextCredentialStepAsync(page, "Server access");
            await NextCredentialStepAsync(page, "Tenant access");
        }
        await page.GetByTestId($"credential-permission-{bootstrapTenantId}-{permission}").CheckAsync();
        if (name == "CI telemetry read") await CaptureReviewScreenshotAsync(page, "integration-access-mobile");
        if (purpose == "HTTP MCP gateway")
        {
            await NextCredentialStepAsync(page, "Policies");
            await Assertions.Expect(page.GetByTestId("integration-base-policy"))
                .ToHaveCountAsync(string.IsNullOrWhiteSpace(instancePermission) ? 1 : 2);
        }
        await NextCredentialStepAsync(page, "Review & create");
        if (name == "CI telemetry read") await AssertDialogLayoutAsync(page, "integration-review", captureSafeContent: true);
        await ConfirmCredentialCreationAsync(page, existingCredentials);
        var reveal = page.GetByTestId("credential-one-time-secret");
        try
        {
            await reveal.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        }
        catch (TimeoutException)
        {
            var error = page.GetByTestId("credential-error");
            throw new InvalidOperationException(await error.CountAsync() == 1
                ? await error.TextContentAsync()
                : "Credential creation did not reveal a secret or report a safe error.");
        }
        if (name == "CI telemetry read") await AssertDialogLayoutAsync(page, "integration-secret", captureSafeContent: false);
        var secret = await page.GetByLabel("One-time secret").InputValueAsync();
        Assert.StartsWith("nrt_ic_", secret);
        await page.GetByText("I stored the secret", new PageGetByTextOptions { Exact = true }).ClickAsync();
        await page.GetByTestId("credential-one-time-secret").WaitForAsync(new() { State = WaitForSelectorState.Detached });
        return secret;
    }

    private static async Task NextCredentialStepAsync(IPage page, string step)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "Next", Exact = true }).ClickAsync();
        await Assertions.Expect(page.GetByTestId("credential-step")).ToContainTextAsync($"· {step}");
    }

    private static Task<int> ReadCredentialCountAsync(IPage page) => page.EvaluateAsync<int>("""
        async () => {
            const response = await fetch('/api/v2/account/integration-credentials', { cache: 'no-store' });
            if (response.status !== 200) throw new Error(`Credential list returned HTTP ${response.status}`);
            const credentials = await response.json();
            if (!Array.isArray(credentials)) throw new Error('Credential list is not an array.');
            return credentials.length;
        }
        """);

    private static async Task ConfirmCredentialCreationAsync(IPage page, int existingCredentials)
    {
        var create = page.GetByTestId("create-credential");
        await Assertions.Expect(create).ToBeDisabledAsync();
        Assert.Equal(existingCredentials, await ReadCredentialCountAsync(page));
        await page.GetByTestId("credential-review-confirm").CheckAsync();
        await Assertions.Expect(create).ToBeEnabledAsync();
        await create.ClickAsync();
    }

    private static async Task<int> SelectBootstrapTenantGrantAsync(IPage page)
    {
        // An unscoped credential starts without tenant grants. Choose the exact
        // bootstrap tenant rather than relying on authority-list ordering.
        await Assertions.Expect(page.GetByTestId("permission-scope").Locator("option")).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Combobox, new PageGetByRoleOptions { Name = "Add tenant", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Option, new PageGetByRoleOptions { Name = "Browser smoke tenant", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Add tenant", Exact = true }).ClickAsync();
        const string prefix = "credential-permission-";
        const string suffix = "-telemetry.read";
        var permission = page.Locator($"[data-testid^='{prefix}'][data-testid$='{suffix}']");
        await permission.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.Equal(1, await permission.CountAsync());
        var testId = await permission.GetAttributeAsync("data-testid")
            ?? throw new InvalidOperationException("The selected bootstrap permission has no test ID.");
        Assert.StartsWith(prefix, testId);
        Assert.EndsWith(suffix, testId);
        Assert.True(int.TryParse(testId.Substring(prefix.Length, testId.Length - prefix.Length - suffix.Length),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture,
            out var bootstrapTenantId) && bootstrapTenantId > 0, "The selected bootstrap tenant ID must be a positive integer.");
        return bootstrapTenantId;
    }

    private static async Task VerifyMultiGrantWizardAsync(IPage page, Uri webUrl)
    {
        await page.GotoAsync(new Uri(webUrl, "account/integration-credentials?tab=credentials").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("integration-credentials-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        var existingCredentials = await ReadCredentialCountAsync(page);
        await page.GetByTestId("open-create-integration").ClickAsync();
        await page.GetByTestId("credential-name").FillAsync("CI multi-grant");
        await page.GetByTestId("credential-name").PressAsync("Tab");
        await NextCredentialStepAsync(page, "Server access");
        await NextCredentialStepAsync(page, "Tenant access");
        var bootstrapTenantId = await SelectBootstrapTenantGrantAsync(page);
        await AssertDialogLayoutAsync(page, "integration-multi-grant-access", captureSafeContent: true);
        foreach (var permission in new[] { "telemetry.read", "file.read", "file.write" })
            await page.GetByTestId($"credential-permission-{bootstrapTenantId}-{permission}").CheckAsync();
        var search = page.GetByTestId("permission-search");
        await search.FillAsync("scripts");
        await page.GetByTestId($"credential-permission-{bootstrapTenantId}-telemetry.read").WaitForAsync(
            new LocatorWaitForOptions { State = WaitForSelectorState.Detached });
        await search.FillAsync(string.Empty);
        await page.GetByTestId($"credential-permission-{bootstrapTenantId}-telemetry.read").WaitForAsync(
            new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        foreach (var permission in new[] { "telemetry.read", "file.read", "file.write" })
            Assert.True(await page.GetByTestId($"credential-permission-{bootstrapTenantId}-{permission}").IsCheckedAsync());
        await NextCredentialStepAsync(page, "Review & create");
        await ConfirmCredentialCreationAsync(page, existingCredentials);
        await page.GetByTestId("credential-one-time-secret").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        var multiSecret = await page.GetByLabel("One-time secret").InputValueAsync();
        await page.GetByText("I stored the secret", new PageGetByTextOptions { Exact = true }).ClickAsync();
        await page.GetByTestId("credential-one-time-secret").WaitForAsync(new() { State = WaitForSelectorState.Detached });
        await Assertions.Expect(page.GetByTestId("credential-row").Filter(new() { HasText = "CI multi-grant" }))
            .ToContainTextAsync("3 tenant grants · 0 server grants");
        Assert.Equal(0, await page.GetByText(multiSecret, new PageGetByTextOptions { Exact = true }).CountAsync());
        existingCredentials++;

        await page.GetByTestId("open-create-integration").ClickAsync();
        await page.GetByTestId("credential-name").FillAsync("CI instance-only");
        await page.GetByTestId("credential-name").PressAsync("Tab");
        await NextCredentialStepAsync(page, "Server access");
        await page.GetByTestId("credential-instance-permission-mcp.discovery.read").CheckAsync();
        await NextCredentialStepAsync(page, "Tenant access");
        await Assertions.Expect(page.GetByTestId("permission-scope").Locator("option")).ToHaveCountAsync(0);
        await NextCredentialStepAsync(page, "Review & create");
        await ConfirmCredentialCreationAsync(page, existingCredentials);
        await page.GetByTestId("credential-one-time-secret").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByText("I stored the secret", new PageGetByTextOptions { Exact = true }).ClickAsync();
        await page.GetByTestId("credential-one-time-secret").WaitForAsync(new() { State = WaitForSelectorState.Detached });
        await Assertions.Expect(page.GetByTestId("credential-row").Filter(new() { HasText = "CI instance-only" }))
            .ToContainTextAsync("0 tenant grants · 1 server grants");
        existingCredentials++;

        var secondTenantId = await page.EvaluateAsync<int>("""
            async () => {
            const response = await fetch('/api/v1/tenants/', {
                method: 'POST', headers: { 'Content-Type': 'application/json' },
                body: JSON.stringify({ name: 'Browser second tenant' })
            });
            if (response.status !== 201) throw new Error(`Second tenant creation failed: ${response.status}`);
            return (await response.json()).tenantId;
            }
            """);
        await page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("integration-credentials-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await page.GetByTestId("open-create-integration").ClickAsync();
        await page.GetByTestId("credential-name").FillAsync("CI two-tenant draft");
        await page.GetByTestId("credential-name").PressAsync("Tab");
        await NextCredentialStepAsync(page, "Server access");
        await NextCredentialStepAsync(page, "Tenant access");
        Assert.NotEqual(bootstrapTenantId, secondTenantId);
        Assert.Equal(bootstrapTenantId, await SelectBootstrapTenantGrantAsync(page));
        await page.GetByTestId($"credential-permission-{bootstrapTenantId}-telemetry.read").CheckAsync();
        await page.GetByRole(AriaRole.Combobox, new PageGetByRoleOptions { Name = "Add tenant", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Option, new PageGetByRoleOptions { Name = "Browser second tenant", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Add tenant", Exact = true }).ClickAsync();
        await page.GetByTestId("permission-scope").SelectOptionAsync(secondTenantId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await page.GetByTestId($"credential-permission-{secondTenantId}-file.write").CheckAsync();
        await NextCredentialStepAsync(page, "Review & create");
        var review = page.GetByTestId("integration-setup-review");
        foreach (var (tenant, selected, absent) in new[]
                 {
                     ("Browser smoke tenant", "Read telemetry", "Write files"),
                     ("Browser second tenant", "Write files", "Read telemetry")
                 })
        {
            var scope = review.Locator(".mud-card").Filter(new() { Has = page.GetByText(tenant, new() { Exact = true }) });
            await Assertions.Expect(scope).ToHaveCountAsync(1);
            await scope.GetByText("Selected permissions", new() { Exact = true }).ClickAsync();
            await Assertions.Expect(scope.GetByText(selected, new() { Exact = true })).ToBeVisibleAsync();
            await Assertions.Expect(scope.GetByText(absent, new() { Exact = true })).ToHaveCountAsync(0);
        }
        await ConfirmCredentialCreationAsync(page, existingCredentials);
        await page.GetByTestId("credential-one-time-secret").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByText("I stored the secret", new PageGetByTextOptions { Exact = true }).ClickAsync();
        await page.GetByTestId("credential-one-time-secret").WaitForAsync(new() { State = WaitForSelectorState.Detached });
        await Assertions.Expect(page.GetByTestId("credential-row").Filter(new() { HasText = "CI two-tenant draft" }))
            .ToContainTextAsync("2 tenant grants · 0 server grants");
        existingCredentials++;

        await page.GetByTestId("open-create-integration").ClickAsync();
        await page.GetByTestId("credential-name").FillAsync("CI invalid endpoint");
        await page.GetByTestId("credential-name").PressAsync("Tab");
        await page.GetByRole(AriaRole.Combobox, new PageGetByRoleOptions { Name = "Connection type" }).ClickAsync();
        await page.GetByRole(AriaRole.Option, new PageGetByRoleOptions { Name = "HTTP MCP gateway", Exact = true }).ClickAsync();
        await page.GetByTestId("credential-resource").FillAsync("what ?");
        await page.GetByTestId("credential-resource").PressAsync("Tab");
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Next" }).ClickAsync();
        await page.GetByTestId("credential-error").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.Equal(existingCredentials, await ReadCredentialCountAsync(page));
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Cancel" }).ClickAsync();
        await page.GetByTestId("open-create-integration").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.WaitForFunctionAsync(
            "() => document.activeElement?.closest('[data-testid]')?.getAttribute('data-testid') === 'open-create-integration'");
        Assert.Equal("open-create-integration", await page.EvaluateAsync<string>(
            "() => document.activeElement?.closest('[data-testid]')?.getAttribute('data-testid') ?? ''"));
    }

    private static async Task VerifyLocalAccountSecurityJourneyAsync(IBrowser browser, IPage page, Uri webUrl)
    {
        var administratorPage = page;
        const string tenantAdministratorEmail = "browser-local-tenant-admin@example.test";
        const string tenantAdministratorPassword = "browser local tenant administrator passphrase";
        const string unprivilegedEmail = "browser-local-unprivileged@example.test";
        const string unprivilegedPassword = "browser local unprivileged passphrase";
        const string changedPassword = "browser tenant administrator changed passphrase";

        await page.GotoAsync(new Uri(webUrl, "admin/access").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("access-administration-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        // Create the pending membership in the tenant that will own the assignment.
        await page.GetByRole(AriaRole.Combobox, new() { Name = "Manage tenant", Exact = true }).ClickAsync();
        await page.GetByRole(AriaRole.Option, new() { Name = "Browser smoke tenant", Exact = true }).ClickAsync();
        await page.Locator("[data-testid='access-administration-client-ready'][data-scope-name='Browser smoke tenant']")
            .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        var createUser = page.GetByTestId("access-users-tabs").GetByRole(AriaRole.Tab, new() { Name = "Create user", Exact = true });
        await createUser.ClickAsync();
        await page.GetByTestId("create-local-user").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByTestId("local-user-display-name").FillAsync("Browser local tenant administrator");
        await page.GetByTestId("local-user-display-name").PressAsync("Tab");
        await page.GetByTestId("local-user-email").FillAsync(tenantAdministratorEmail);
        await page.GetByTestId("local-user-email").PressAsync("Tab");
        await page.GetByTestId("create-local-user").ClickAsync();
        var activation = page.GetByTestId("local-user-activation");
        await activation.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await activation.GetByText(tenantAdministratorEmail).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        var tenantAdministratorActivationToken = await page.GetByTestId("local-user-activation-token").InputValueAsync();
        Assert.False(string.IsNullOrWhiteSpace(tenantAdministratorActivationToken));

        await page.GetByRole(AriaRole.Tab, new() { Name = "Assignments", Exact = true }).ClickAsync();
        var assignments = page.GetByRole(AriaRole.Tabpanel, new() { Name = "Assignments", Exact = true });
        await assignments.GetByRole(AriaRole.Tab, new() { Name = "Local accounts", Exact = true }).ClickAsync();
        var localTenantAdministrator = assignments.GetByTestId("assignment-directory")
            .GetByText("Browser local tenant administrator", new() { Exact = true });
        await localTenantAdministrator.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await localTenantAdministrator.ClickAsync();
        await page.GetByTestId("access-assignment-scope").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.Equal("Browser smoke tenant", await page.GetByTestId("access-assignment-scope").InnerTextAsync());
        await assignments.GetByLabel("Find a role", new() { Exact = true }).FillAsync("TenantAdministrator");
        await page.GetByRole(AriaRole.Option, new PageGetByRoleOptions { Name = "TenantAdministrator", Exact = true }).ClickAsync();
        await page.GetByTestId("access-add-assignment").ClickAsync();
        var review = page.GetByRole(AriaRole.Dialog);
        await Assertions.Expect(review.GetByText("TenantAdministrator", new() { Exact = true })).ToBeVisibleAsync();
        await review.GetByRole(AriaRole.Button, new() { Name = "Assign role", Exact = true }).ClickAsync();
        var assignmentScope = page.Locator("[data-testid^='access-assignment-scope-assignment-']");
        await assignmentScope.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.Equal("Browser smoke tenant", await assignmentScope.InnerTextAsync());

        await page.GetByRole(AriaRole.Tab, new() { Name = "Users", Exact = true }).ClickAsync();
        await createUser.ClickAsync();
        await page.GetByTestId("local-user-display-name").FillAsync("Browser local user without a role");
        await page.GetByTestId("local-user-display-name").PressAsync("Tab");
        await page.GetByTestId("local-user-email").FillAsync(unprivilegedEmail);
        await page.GetByTestId("local-user-email").PressAsync("Tab");
        await page.GetByTestId("create-local-user").ClickAsync();
        await activation.GetByText(unprivilegedEmail).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        var unprivilegedActivationToken = await page.GetByTestId("local-user-activation-token").InputValueAsync();
        Assert.False(string.IsNullOrWhiteSpace(unprivilegedActivationToken));

        // Simulate a separate browser receiving the handoff. Clearing cookies on the
        // administrator's page would retain its interactive Blazor circuit.
        await using var tenantAdministratorContext = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = IgnoreSyntheticHttpsErrors,
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        });
        page = await tenantAdministratorContext.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        await page.GotoAsync(new Uri(webUrl, "activate").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("local-account-activation-page").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByTestId("local-activation-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await page.GetByTestId("activation-email").FillAsync(tenantAdministratorEmail);
        await page.GetByTestId("activation-email").PressAsync("Tab");
        await page.GetByTestId("activation-token").FillAsync(tenantAdministratorActivationToken);
        await page.GetByTestId("activation-token").PressAsync("Tab");
        await page.GetByTestId("activation-password").FillAsync(tenantAdministratorPassword);
        await page.GetByTestId("activation-password").PressAsync("Tab");
        await page.GetByTestId("activation-confirm-password").FillAsync(tenantAdministratorPassword);
        await page.GetByTestId("activation-confirm-password").PressAsync("Tab");
        var activated = page.WaitForURLAsync("**/login", new PageWaitForURLOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
        await page.GetByTestId("activate-local-account").ClickAsync();
        await activated;

        await SignInLocallyAsync(page, tenantAdministratorEmail, tenantAdministratorPassword);
        await AssertLocalTenantScopeAsync(page, webUrl, "Browser smoke tenant");
        var tenantOption = await page.Locator("[data-testid^='access-scope-tenant-']").GetAttributeAsync("data-testid");
        Assert.NotNull(tenantOption);
        var tenantId = tenantOption["access-scope-tenant-".Length..];
        Assert.True(int.TryParse(tenantId, out var id) && id > 0);

        // TenantAdministrator includes client management in this tenant. The
        // separate account without a role below exercises the denied circuit.
        await OidcComposeBrowserSmokeTests.VerifyClientDirectoryCircuitAsync(
            page,
            webUrl,
            "Local tenant administrator scoped to Browser smoke tenant",
            returnToOriginalPage: false);
        var cards = page.GetByTestId("client-card");
        if (Environment.GetEnvironmentVariable("NETRATEL_LOCAL_FIRST_NATIVE_INSTALL") == "true")
        {
            await Assertions.Expect(cards).ToHaveCountAsync(1);
            await Assertions.Expect(cards).ToHaveAttributeAsync("data-tenant-id", tenantId);
        }
        else
        {
            await Assertions.Expect(cards).ToHaveCountAsync(0);
            await Assertions.Expect(page.GetByText("No registered clients yet.", new() { Exact = false })).ToBeVisibleAsync();
        }

        await using var unprivilegedContext = await browser.NewContextAsync(new BrowserNewContextOptions
        {
            IgnoreHTTPSErrors = IgnoreSyntheticHttpsErrors,
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        });
        var unprivilegedPage = await unprivilegedContext.NewPageAsync();
        unprivilegedPage.SetDefaultTimeout(20_000);
        await unprivilegedPage.GotoAsync(new Uri(webUrl, "activate").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await unprivilegedPage.GetByTestId("local-account-activation-page").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await unprivilegedPage.GetByTestId("local-activation-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await unprivilegedPage.GetByTestId("activation-email").FillAsync(unprivilegedEmail);
        await unprivilegedPage.GetByTestId("activation-email").PressAsync("Tab");
        await unprivilegedPage.GetByTestId("activation-token").FillAsync(unprivilegedActivationToken);
        await unprivilegedPage.GetByTestId("activation-token").PressAsync("Tab");
        await unprivilegedPage.GetByTestId("activation-password").FillAsync(unprivilegedPassword);
        await unprivilegedPage.GetByTestId("activation-password").PressAsync("Tab");
        await unprivilegedPage.GetByTestId("activation-confirm-password").FillAsync(unprivilegedPassword);
        await unprivilegedPage.GetByTestId("activation-confirm-password").PressAsync("Tab");
        var unprivilegedActivated = unprivilegedPage.WaitForURLAsync("**/login", new PageWaitForURLOptions
        {
            WaitUntil = WaitUntilState.DOMContentLoaded,
            Timeout = 30_000
        });
        await unprivilegedPage.GetByTestId("activate-local-account").ClickAsync();
        await unprivilegedActivated;
        await SignInLocallyAsync(unprivilegedPage, unprivilegedEmail, unprivilegedPassword);
        await AssertLocalTenantScopeAsync(unprivilegedPage, webUrl, expectedTenantName: null);
        await OidcComposeBrowserSmokeTests.VerifyClientDirectoryDeniedCircuitAsync(
            unprivilegedPage,
            webUrl,
            "Local principal without an assigned role");

        await OidcComposeBrowserSmokeTests.VerifyClientDirectoryCircuitAsync(
            administratorPage,
            webUrl,
            "Local bootstrap administrator after restricted-user requests");

        await page.GotoAsync(new Uri(webUrl, "account/security").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("account-security-page").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByTestId("account-security-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await CaptureReviewScreenshotAsync(page, "security-mobile");
        await page.GetByTestId("open-password-dialog").ClickAsync();
        await AssertDialogLayoutAsync(page, "security-passphrase", captureSafeContent: true);
        await page.GetByTestId("change-password-current").FillAsync("incorrect current passphrase");
        await page.GetByTestId("change-password-current").PressAsync("Tab");
        await page.GetByTestId("change-password-new").FillAsync(changedPassword);
        await page.GetByTestId("change-password-new").PressAsync("Tab");
        await page.GetByTestId("change-password-confirm").FillAsync(changedPassword);
        await page.GetByTestId("change-password-confirm").PressAsync("Tab");
        await page.GetByTestId("change-local-password").ClickAsync();
        await page.GetByText("The current passphrase was not accepted, or the new one does not meet policy.").WaitForAsync(
            new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByRole(AriaRole.Button, new PageGetByRoleOptions { Name = "Cancel" }).ClickAsync();
        await page.WaitForFunctionAsync(
            "() => document.activeElement?.closest('[data-testid]')?.getAttribute('data-testid') === 'open-password-dialog'");
        Assert.Equal("open-password-dialog", await page.EvaluateAsync<string>(
            "() => document.activeElement?.closest('[data-testid]')?.getAttribute('data-testid') ?? ''"));
        await page.GetByTestId("open-password-dialog").ClickAsync();
        Assert.Equal(string.Empty, await page.GetByTestId("change-password-current").InputValueAsync());
        Assert.Equal(string.Empty, await page.GetByTestId("change-password-new").InputValueAsync());
        await page.GetByTestId("change-password-current").FillAsync(tenantAdministratorPassword);
        await page.GetByTestId("change-password-current").PressAsync("Tab");
        await page.GetByTestId("change-password-new").FillAsync(changedPassword);
        await page.GetByTestId("change-password-new").PressAsync("Tab");
        await page.GetByTestId("change-password-confirm").FillAsync(changedPassword);
        await page.GetByTestId("change-password-confirm").PressAsync("Tab");
        var signedOutAfterPasswordChange = page.WaitForURLAsync("**/login", new PageWaitForURLOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
        await page.GetByTestId("change-local-password").ClickAsync();
        await signedOutAfterPasswordChange;
        await SignInLocallyAsync(page, tenantAdministratorEmail, changedPassword);
        await page.GotoAsync(new Uri(webUrl, "account/security").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("account-security-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await page.GetByTestId("open-mfa-setup").ClickAsync();
        await AssertDialogLayoutAsync(page, "security-mfa-confirm", captureSafeContent: true);
        await page.GetByTestId("mfa-setup-current-password").FillAsync(changedPassword);
        await page.GetByTestId("mfa-setup-current-password").PressAsync("Tab");
        await page.GetByTestId("begin-mfa-setup").ClickAsync();
        var enrollmentSecret = page.GetByTestId("mfa-authenticator-secret");
        await enrollmentSecret.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await AssertDialogLayoutAsync(page, "security-mfa-qr", captureSafeContent: false);
        var sharedKey = await page.GetByLabel("Manual setup key").InputValueAsync();
        var enrollmentCode = CreateTotp(sharedKey);
        await page.GetByTestId("mfa-enrollment-code").FillAsync(enrollmentCode);
        await page.GetByTestId("mfa-enrollment-code").PressAsync("Tab");
        await page.GetByTestId("enable-mfa").ClickAsync();
        var recoveryCodes = page.GetByTestId("mfa-recovery-codes");
        await recoveryCodes.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await AssertDialogLayoutAsync(page, "security-mfa-recovery", captureSafeContent: false);
        var recoveryCode = await page.GetByTestId("mfa-recovery-code").First.InnerTextAsync();
        Assert.False(string.IsNullOrWhiteSpace(recoveryCode));
        var signedOutAfterEnrollment = page.WaitForURLAsync("**/login", new PageWaitForURLOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
        await page.GetByTestId("finish-mfa-enrollment").ClickAsync();
        await signedOutAfterEnrollment;

        await SignInWithSecondFactorAsync(page, tenantAdministratorEmail, changedPassword, recoveryCode, expectSuccess: true);
        await page.GotoAsync(new Uri(webUrl, "account/security").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("account-security-page").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByTestId("account-security-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await page.GetByTestId("manage-mfa").ClickAsync();
        await AssertDialogLayoutAsync(page, "security-mfa-disable", captureSafeContent: true);
        await page.GetByTestId("disable-mfa-current-password").FillAsync(changedPassword);
        await page.GetByTestId("disable-mfa-current-password").PressAsync("Tab");
        await page.GetByTestId("disable-mfa-code").FillAsync(CreateTotp(sharedKey));
        await page.GetByTestId("disable-mfa-code").PressAsync("Tab");
        var signedOutAfterDisable = page.WaitForURLAsync("**/login", new PageWaitForURLOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
        await page.GetByTestId("disable-mfa").ClickAsync();
        await signedOutAfterDisable;

        await SignInLocallyAsync(page, tenantAdministratorEmail, changedPassword);
    }

    private static async Task AssertLocalTenantScopeAsync(IPage page, Uri webUrl, string? expectedTenantName)
    {
        if (expectedTenantName is null)
        {
            await page.GotoAsync(new Uri(webUrl, "admin/access").ToString(),
                new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
            await page.GetByTestId("access-administration-client-ready").WaitForAsync(
                new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
            await page.GetByText("You do not have an access-administration tenant scope.", new() { Exact = true })
                .WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
            await page.GetByRole(AriaRole.Combobox, new PageGetByRoleOptions { Name = "Manage tenant", Exact = true }).ClickAsync();
            Assert.Equal(0, await page.Locator("[data-testid^='access-scope-tenant-']").CountAsync());
            return;
        }

        await page.GotoAsync(new Uri(webUrl, "admin/access").ToString(),
            new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await page.GetByTestId("access-administration-client-ready").WaitForAsync(
            new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await page.GetByRole(AriaRole.Combobox, new PageGetByRoleOptions { Name = "Manage tenant", Exact = true }).ClickAsync();
        var scopedTenants = page.Locator("[data-testid^='access-scope-tenant-']");
        await scopedTenants.First.WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        Assert.Equal(1, await scopedTenants.CountAsync());
        Assert.Equal(expectedTenantName, (await scopedTenants.First.InnerTextAsync()).Trim());
    }

    private static async Task SignInLocallyAsync(IPage page, string email, string password)
    {
        await page.GotoAsync(new Uri(RequireUri("NETRATEL_LOCAL_FIRST_WEB_URL"), "login").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await WaitForLocalLoginClientAsync(page);
        await page.GetByTestId("local-login-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await page.GetByTestId("local-login-email").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await page.GetByTestId("local-login-email").FillAsync(email);
        await page.GetByTestId("local-login-email").PressAsync("Tab");
        await page.GetByTestId("local-login-password").FillAsync(password);
        await page.GetByTestId("local-login-password").PressAsync("Tab");
        var loginResponse = page.WaitForResponseAsync(response =>
            response.Request.Method == "POST" &&
            new Uri(response.Url).AbsolutePath == "/api/v2/local-auth/login");
        var signedIn = page.WaitForURLAsync("**/", new PageWaitForURLOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
        await page.GetByTestId("local-login-submit").ClickAsync();
        Assert.Equal(204, (await loginResponse).Status);
        await signedIn;
    }

    private static async Task SignInWithSecondFactorAsync(IPage page, string email, string password, string code, bool expectSuccess)
    {
        await page.GotoAsync(new Uri(RequireUri("NETRATEL_LOCAL_FIRST_WEB_URL"), "login").ToString(), new PageGotoOptions { WaitUntil = WaitUntilState.DOMContentLoaded });
        await WaitForLocalLoginClientAsync(page);
        await page.GetByTestId("local-login-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await page.GetByTestId("local-login-email").FillAsync(email);
        await page.GetByTestId("local-login-email").PressAsync("Tab");
        await page.GetByTestId("local-login-password").FillAsync(password);
        await page.GetByTestId("local-login-password").PressAsync("Tab");
        var loginResponse = page.WaitForResponseAsync(response =>
            response.Request.Method == "POST" &&
            new Uri(response.Url).AbsolutePath == "/api/v2/local-auth/login");
        await page.GetByTestId("local-login-submit").ClickAsync();
        Assert.Equal(202, (await loginResponse).Status);
        await page.WaitForFunctionAsync("() => new URLSearchParams(location.search).get('localMfa') === 'true'");
        await page.GetByTestId("local-login-two-factor").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
        await WaitForLocalLoginClientAsync(page);
        await page.GetByTestId("local-login-client-ready").WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Attached });
        await page.GetByTestId("local-login-two-factor").FillAsync(code);
        await page.GetByTestId("local-login-two-factor").PressAsync("Tab");
        if (expectSuccess)
        {
            var twoFactorResponse = page.WaitForResponseAsync(response =>
                response.Request.Method == "POST" &&
                new Uri(response.Url).AbsolutePath == "/api/v2/local-auth/login/two-factor");
            var signedIn = page.WaitForURLAsync("**/", new PageWaitForURLOptions { WaitUntil = WaitUntilState.DOMContentLoaded, Timeout = 30_000 });
            await page.GetByTestId("local-login-two-factor-submit").ClickAsync();
            Assert.Equal(204, (await twoFactorResponse).Status);
            await signedIn;
            return;
        }

        await page.GetByTestId("local-login-two-factor-submit").ClickAsync();
        await page.GetByRole(AriaRole.Alert).WaitForAsync(new LocatorWaitForOptions { State = WaitForSelectorState.Visible });
    }

    private static async Task WaitForLocalLoginClientAsync(IPage page) =>
        await page.WaitForFunctionAsync("() => typeof window.netratelSetup?.localLogin === 'function'",
            null, new PageWaitForFunctionOptions { Timeout = 60_000 });

    private static string CreateTotp(string base32Secret)
    {
        var secret = DecodeBase32(base32Secret);
        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);
        using var hmac = new HMACSHA1(secret);
        var hash = hmac.ComputeHash(counter.ToArray());
        var offset = hash[^1] & 0x0f;
        var value = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset, 4)) & 0x7fffffff;
        return (value % 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static byte[] DecodeBase32(string value)
    {
        var buffer = 0;
        var bits = 0;
        var decoded = new List<byte>();
        foreach (var character in value.Where(character => character is not (' ' or '-')).Select(char.ToUpperInvariant))
        {
            var digit = character switch
            {
                >= 'A' and <= 'Z' => character - 'A',
                >= '2' and <= '7' => character - '2' + 26,
                _ => throw new InvalidOperationException("The authenticator secret was not valid Base32.")
            };
            buffer = (buffer << 5) | digit;
            bits += 5;
            if (bits < 8) continue;
            decoded.Add((byte)(buffer >> (bits - 8)));
            bits -= 8;
        }

        return decoded.ToArray();
    }
}
