using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using NetRatel.Application.ClientAuth;
using NetRatel.Client;
using NetRatel.Client.Service;
using NetRatel.Client.Service.Auth;
using NetRatel.Client.Service.Gateway;
using NetRatel.Client.Service.ComputerUse;
using NetRatel.Client.Service.Logging;
using NetRatel.Client.Service.Offboarding;
using NetRatel.Client.Service.RemoteDesktop;
using NetRatel.Client.Service.RemoteSupport.V3;
using NetRatel.Client.Service.Tasks;
using NetRatel.Client.Service.Terminal;
using NetRatel.Client.Service.Updates;
using NetRatel.Client.Services;
using NetRatel.Shared;
using NetRatel.Shared.Client;
using NetRatel.Shared.Service.ClientEnvironment;
using NetRatel.Shared.Utils;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.ServiceProcess;
using System.IO;
using System.Linq;
using System.Reflection;
using NetRatel.Shared.Contracts.RemoteSupport;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;
using System.Security.Authentication;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

// Use a thread-safe queue to handle input commands
var input_queue = new ConcurrentQueue<(string Command, string Args)>();

async Task RunClientAsync(CancellationToken nativeStopping)
{
    // *** MUST BE FIRST LINES IN Main() ***
    var runtimeBaseDir = AppContext.BaseDirectory ?? Environment.CurrentDirectory;
    var appBaseDir = ResolveExecutableDirectory(runtimeBaseDir);
    var cliArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
    if (cliArgs is [RemoteSupportV3Host.PackageProbeCommand])
    {
        var readiness = RemoteSupportV3Host.CheckPackage();
        Console.WriteLine(readiness);
        Environment.ExitCode = readiness == RemoteSupportV3Readiness.Ready ? 0 : 2;
        return;
    }
    if (cliArgs is [RemoteSupportV3Host.LogonProbeCommand])
    {
        var verified = RemoteSupportV3Host.CheckLogon();
        Console.WriteLine(verified ? "Windows logon SID verified." : "Windows user logon SID unavailable.");
        Environment.ExitCode = verified ? 0 : 2;
        return;
    }
    if (cliArgs is [RemoteSupportV3Host.SignInHostProbeCommand])
    {
        var host = RemoteSupportV3Host.CheckSignInHost();
        Console.WriteLine(host);
        Environment.ExitCode = host == RemoteSupportV3ManagedSignInHostStatus.Configured ? 0 : 2;
        return;
    }
    if (cliArgs.Any(argument => argument == RemoteSupportV3Host.ManagedDesktopAccountCommand))
    {
        if (cliArgs is [RemoteSupportV3Host.ManagedDesktopAccountCommand, var account] && !string.IsNullOrWhiteSpace(account))
            Environment.ExitCode = RemoteSupportV3Host.ConfigureManagedDesktopAccount(account);
        else
        {
            Console.Error.WriteLine("Usage: NetRatel.Client --managed-desktop-account <account name, SID, or --clear>");
            Environment.ExitCode = 2;
        }
        return;
    }
    if (cliArgs.Contains(ComputerUseHost.HelperCommand, StringComparer.OrdinalIgnoreCase))
    {
        Environment.ExitCode = cliArgs is [ComputerUseHost.HelperCommand, var pipe]
            ? await ComputerUseHost.RunHelperAsync(pipe, nativeStopping).ConfigureAwait(false) : 2;
        return;
    }
    if (cliArgs.Length == 2 && cliArgs[0] == RemoteSupportV3Host.HelperCommand)
    {
        Environment.ExitCode = await RemoteSupportV3Host.RunHelperAsync(cliArgs[1], nativeStopping).ConfigureAwait(false);
        return;
    }

    // Keep this probe before logging, configuration, and service initialization so packaged
    // Clients can be validated on every supported platform without credentials, network access,
    // or side effects.
    if (cliArgs.Any(a => string.Equals(a, "--version", StringComparison.OrdinalIgnoreCase)))
    {
        Console.WriteLine(GetAgentVersion());
        return;
    }

    if (cliArgs.Any(a => string.Equals(a, ClientOffboardingHelper.Command, StringComparison.Ordinal)))
    {
        Environment.ExitCode = cliArgs.Length == 2 && cliArgs[0] == ClientOffboardingHelper.Command
            ? await ClientOffboardingHelper.RunAsync(cliArgs[1], nativeStopping).ConfigureAwait(false) : 2;
        return;
    }

    if (OperatingSystem.IsWindows() && cliArgs.Any(argument => RemoteDesktopUserHelperConstants.RetiredCommands.Contains(argument, StringComparer.OrdinalIgnoreCase)))
    {
        Console.Error.WriteLine("Remote Support V2 is retired. Use attended Remote Support in Fleet.");
        Environment.ExitCode = 2;
        return;
    }

    var dotnetEnvironment = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT")
        ?? Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");

    // Keep packaged defaults separate from explicit deployment configuration. The client
    // loader uses this distinction to preserve a supported installation's legacy file.
    var packagedDefaults = ClientConfigurationLoader.BuildPackagedDefaults(appBaseDir, dotnetEnvironment);
    var deploymentOverrides = ClientConfigurationLoader.BuildDeploymentOverrides();
    var configuration = ClientConfigurationLoader.BuildEffectiveConfiguration(
        packagedDefaults,
        deploymentOverrides,
        appBaseDir,
        cliArgs);
    var loggingOptions = NetRatel.Shared.Service.Logging.NetRatelLoggingOptions.Load(configuration);
    LogManager.Configure(loggingOptions);
    NetRatel.Shared.Service.Logging.LogManager.Configure(loggingOptions);
    LogManager.Initialize(appBaseDir, ResolveLogDirectory(appBaseDir, cliArgs), ResolveLogFilePrefix(cliArgs));
    NetRatel.Shared.Service.Logging.LogManager.Initialize(LogManager.LogFilePath);
    LogStartupBlock(appBaseDir, cliArgs);
    using var applicationStopping = CancellationTokenSource.CreateLinkedTokenSource(nativeStopping);

    if (OperatingSystem.IsWindows() && IsWindowsServiceMode(cliArgs))
    {
        await RemoteDesktopUserHelperTask.RetireLegacyPocAsync(applicationStopping.Token).ConfigureAwait(false);
    }

    if (cliArgs.Any(a => string.Equals(a, "--terminal-pty-self-test", StringComparison.OrdinalIgnoreCase)) ||
        cliArgs.Any(a => string.Equals(a, "--terminal-pty-self-test-native", StringComparison.OrdinalIgnoreCase)) ||
        cliArgs.Any(a => string.Equals(a, "--terminal-pty-self-test-python", StringComparison.OrdinalIgnoreCase)))
    {
        var forceNative = cliArgs.Any(a => string.Equals(a, "--terminal-pty-self-test-native", StringComparison.OrdinalIgnoreCase));
        var forcePython = cliArgs.Any(a => string.Equals(a, "--terminal-pty-self-test-python", StringComparison.OrdinalIgnoreCase));
        Environment.ExitCode = await TerminalPtySelfTest.RunAsync(forceNative, forcePython, CancellationToken.None).ConfigureAwait(false);
        return;
    }

    AppDomain.CurrentDomain.UnhandledException += (s, e) =>
    {
        LogManager.WriteLog($"[FATAL] Unhandled: {e.ExceptionObject}");
    };

    Console.CancelKeyPress += (s, e) =>
    {
        LogManager.WriteLog("Ctrl+C received, shutting down.");
        e.Cancel = true;
        applicationStopping.Cancel();
    };

    var enrollOnly = cliArgs.Any(a => string.Equals(a, "--enroll", StringComparison.OrdinalIgnoreCase));
    var resetAgentIdentity = cliArgs.Any(a => string.Equals(a, "--reset-agent-identity", StringComparison.OrdinalIgnoreCase));
    var serviceMode = cliArgs.Any(a => string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase));
    var authCheckOnly = cliArgs.Any(a => string.Equals(a, "--auth-check", StringComparison.OrdinalIgnoreCase));
    var clientResolution = ClientConfigurationLoader.ResolveClientOptions(packagedDefaults, deploymentOverrides, appBaseDir, cliArgs);
    var cfg = clientResolution.Options;
    cfg.ApiBaseUrl = ClientEndpointAddress.NormalizeApiBase(cfg.ApiBaseUrl);
    GlobalContext.version = GetAgentVersion();

    LogManager.WriteLog($"[Client] RuntimeBaseDir={runtimeBaseDir}");
    LogManager.WriteLog($"[Client] AppBaseDir={appBaseDir}");
    LogManager.WriteLog($"[Client] LogFile={LogManager.LogFilePath}");
    LogManager.WriteLog($"[Client] Env={cfg.Environment}, API={cfg.ApiBaseUrl}, apiSource={clientResolution.ApiBaseUrlSource}");
    LogManager.WriteLog($"Application {GlobalContext.version} starting.");

    if (!enrollOnly && !authCheckOnly && !resetAgentIdentity)
    {
        await NativeServiceRecoveryPolicy.TryApplyAsync(cliArgs, nativeStopping).ConfigureAwait(false);
    }

    var services = new ServiceCollection();
    services.AddSingleton(clientResolution.ConfiguredOptions);
    services.AddSingleton(sp => sp.GetRequiredService<IOptions<ClientOptions>>().Value);
    services.AddSingleton(_ => ClientConfigurationLoader.ResolveGatewayOptions(
        configuration, cfg.ApiBaseUrl, packagedDefaults, deploymentOverrides, appBaseDir, cliArgs));
    services.AddSingleton(sp => sp.GetRequiredService<ClientConfigurationLoader.GatewayOptionsResolution>().ConfiguredOptions);
    services.AddSingleton<IAgentCredentialStore, AgentCredentialStore>();
    services.AddSingleton<IAgentDeviceKeyStore>(sp => (IAgentDeviceKeyStore)sp.GetRequiredService<IAgentCredentialStore>());
    services.AddHttpClient("AgentAuthApi", http =>
    {
        http.BaseAddress = new Uri(cfg.ApiBaseUrl.TrimEnd('/'));
        http.Timeout = TimeSpan.FromSeconds(30);
        http.MaxResponseContentBufferSize = 64 * 1024;
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    services.AddScoped<IAgentEnrollmentService>(sp =>
        new AgentEnrollmentService(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("AgentAuthApi"),
            sp.GetRequiredService<IAgentDeviceKeyStore>()));
    services.AddScoped<IAgentTokenService>(sp =>
        new ClientAgentTokenService(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("AgentAuthApi"),
            sp.GetRequiredService<IAgentCredentialStore>(),
            sp.GetRequiredService<IAgentDeviceKeyStore>()));

    using var rootProvider = services.BuildServiceProvider();
    var credentialStore = rootProvider.GetRequiredService<IAgentCredentialStore>();
    if (resetAgentIdentity)
    {
        if (!cliArgs.Any(a => string.Equals(a, "--confirm", StringComparison.OrdinalIgnoreCase)))
        {
            Console.Error.WriteLine("Refusing to reset the Agent installation identity without --confirm.");
            Environment.ExitCode = 2;
            return;
        }

        await credentialStore.ResetInstallationIdentityAsync().ConfigureAwait(false);
        LogManager.WriteLog("[Auth] Agent installation identity explicitly reset by local operator request.");
        Console.WriteLine("Agent installation identity reset. The next enrollment creates a new Agent identity.");
        Environment.ExitCode = 0;
        return;
    }

    var enrollmentService = rootProvider.GetRequiredService<IAgentEnrollmentService>();
    var tokenService = (ClientAgentTokenService)rootProvider.GetRequiredService<IAgentTokenService>();
    var injectedEnrollmentBootstrap = new InjectedEnrollmentBootstrap();
    var enrollmentCliCommand = new EnrollmentCliCommand();
    (string AgentId, string RefreshToken)? creds;
    try
    {
        creds = await credentialStore.LoadAsync(applicationStopping.Token);
    }
    catch (AgentCredentialStoreException ex)
    {
        LogManager.WriteLog($"[Auth] Stored installation credentials were preserved but could not be safely loaded: {ex.Message}");
        Environment.ExitCode = 12;
        return;
    }
    if (creds is null)
    {
        try
        {
            creds = await injectedEnrollmentBootstrap.TryEnrollAsync(cfg, enrollmentService, credentialStore, applicationStopping.Token);
            if (creds is not null)
            {
                LogManager.WriteLog($"[Auth] Auto-enrollment from netratel.enroll.json succeeded. AgentId={creds.Value.AgentId}");
            }
        }
        catch (AgentClientAuthException ex)
        {
            LogManager.WriteLog($"[Auth] Injected enrollment failed ({ex.Message}). Falling back to manual enrollment code entry.");
        }
    }

    var cliResult = await enrollmentCliCommand.TryExecuteAsync(
        enrollOnly,
        cfg.EnrollmentCode,
        creds,
        enrollmentService,
        credentialStore,
        Console.Out,
        Console.Error,
        applicationStopping.Token);
    if (cliResult.Handled)
    {
        Environment.ExitCode = cliResult.ExitCode;
        return;
    }

    var apiGuard = await ValidateApiBaseUrlAsync(cfg.ApiBaseUrl, applicationStopping.Token);
    if (!apiGuard.IsValid)
    {
        LogManager.WriteLog($"[Auth] {apiGuard.Message}");
        Environment.ExitCode = 14;
        return;
    }

    if (authCheckOnly)
    {
        var authCheckExitCode = await RunAuthCheckAsync(
            cfg,
            appBaseDir,
            creds,
            credentialStore,
            enrollmentService,
            tokenService,
            injectedEnrollmentBootstrap,
            applicationStopping.Token);
        Environment.ExitCode = authCheckExitCode;
        return;
    }

    if (creds is null)
    {
        var enrollmentCode = cfg.EnrollmentCode;
        if (EnrollmentStartupPolicy.ShouldPromptForEnrollment(serviceMode, enrollmentCode))
        {
            Console.Write("Enter enrollment code: ");
            enrollmentCode = Console.ReadLine();
        }

        if (string.IsNullOrWhiteSpace(enrollmentCode))
        {
            var exitCode = EnrollmentStartupPolicy.GetMissingEnrollmentExitCode(serviceMode);
            LogManager.WriteLog(Microsoft.Extensions.Logging.LogLevel.Warning, serviceMode
                ? "[Auth] Enrollment is required before starting the service. Run NetRatel.Client --enroll <code> --api <url>. Exiting."
                : "[Auth] Enrollment code is required for first run. Exiting.");
            Environment.ExitCode = exitCode;
            return;
        }

        try
        {
            creds = await enrollmentService.EnrollAsync(enrollmentCode, applicationStopping.Token);
            await credentialStore.SaveAsync(creds.Value.AgentId, creds.Value.RefreshToken, applicationStopping.Token);
            creds = await credentialStore.LoadAsync(applicationStopping.Token);
            if (creds is null)
            {
                LogManager.WriteLog(Microsoft.Extensions.Logging.LogLevel.Error, "[Auth] Enrollment credentials were not persisted. Exiting.");
                Environment.ExitCode = 11;
                return;
            }

            LogManager.WriteLog($"[Auth] Enrollment succeeded. AgentId={creds.Value.AgentId}");
            if (enrollOnly) Console.WriteLine("Enrollment succeeded.");
        }
        catch (AgentClientAuthException ex)
        {
            LogManager.WriteLog($"[Auth] Enrollment failed: {ex.Message}");
            Environment.ExitCode = 11;
            return;
        }
        catch (Exception ex)
        {
            LogManager.WriteLog($"[Auth] Enrollment persistence failed: {ex.Message}");
            Environment.ExitCode = 11;
            return;
        }
    }

    // Enrollment and auth-check commands only need the REST API. Resolve the
    // HTTPS gateway endpoint when this process is actually going to run the
    // operational agent session, so local HTTP enrollment remains supported.
    var gatewayResolution = rootProvider.GetRequiredService<ClientConfigurationLoader.GatewayOptionsResolution>();
    var gatewayOptions = rootProvider.GetRequiredService<IOptions<GatewayClientOptions>>().Value;

    try
    {
        creds = await credentialStore.LoadAsync(applicationStopping.Token);
    }
    catch (AgentCredentialStoreException ex)
    {
        LogManager.WriteLog($"[Gateway] Stored installation credentials were preserved but could not be safely loaded: {ex.Message}");
        Environment.ExitCode = 13;
        return;
    }
    if (creds is null || !Guid.TryParse(creds.Value.AgentId, out var agentId) || agentId == Guid.Empty)
    {
        LogManager.WriteLog("[Gateway] The enrolled agent ID is invalid. Exiting.");
        Environment.ExitCode = 13;
        return;
    }

    LogManager.WriteLog($"[Gateway] Starting authenticated Akka presence. AgentId={agentId}, TenantId=awaiting-authentication, endpointSource={gatewayResolution.Source}, Endpoint={gatewayOptions.Endpoint}");
    var telemetryPublisher = new AgentGatewayTelemetryPublisher(
        gatewayOptions,
        GetAgentVersion(),
        message => LogManager.WriteLog($"[Gateway] {message}"));
    var sensorGateway = new AgentSensorGatewayClient(gatewayOptions, GetAgentVersion(),
        message => LogManager.WriteLog($"[Gateway] {message}"));
    var fileGateway = new AgentFileGatewayClient(
        gatewayOptions,
        new FileSystemService(),
        message => LogManager.WriteLog($"[Gateway] {message}"));
    var logGateway = new AgentLogGatewayClient(gatewayOptions);
    var (viewOnlyGateway, remoteSupportReadiness) = RemoteSupportV3Host.CreateExtension(gatewayOptions,
        IsWindowsServiceMode(cliArgs), message => LogManager.WriteLog($"[Gateway] {message}"));
    var terminalShells = ShellInventoryDetector.NormalizeKeywords(ShellInventoryDetector.Detect());
    using var terminalGateway = new AgentTerminalGatewayClient(
        gatewayOptions,
        BuildTerminalHostOptions(cfg),
        terminalShells,
        message => LogManager.WriteLog($"[Gateway] {message}"));
    var commandGateway = new AgentCommandGatewayClient(
        gatewayOptions,
        message => LogManager.WriteLog($"[Gateway] {message}"));
    var jobGateway = new AgentJobGatewayClient(
        gatewayOptions,
        message => LogManager.WriteLog($"[Gateway] {message}"));
    await using var updateCoordinator = new AkkaClientAutoUpdateCoordinator(
        cfg,
        GetAgentVersion(),
        tokenService,
        rootProvider.GetRequiredService<IHttpClientFactory>().CreateClient("AgentAuthApi"));
    if (ClientOffboardingCoordinator.HasPendingUninstall) await updateCoordinator.DisposeAsync().ConfigureAwait(false);
    var offboarding = await ClientOffboardingCoordinator.TryCreateAsync(cfg, gatewayOptions, credentialStore,
        rootProvider.GetRequiredService<IAgentDeviceKeyStore>(), updateCoordinator,
        message => LogManager.WriteLog($"[Offboarding] {message}"), applicationStopping.Token).ConfigureAwait(false);
    var controlGateway = new AgentControlGatewayClient(gatewayOptions,
        message => LogManager.WriteLog($"[Gateway] {message}"), offboarding)
    {
        // A separate instance and nonce per control stream prevents inheritance
        // across reconnects, even under the same authenticated presence.
        BindComputerUse = tenantId => ComputerUseHost.Bind(configuration, IsWindowsServiceMode(cliArgs), tenantId)
    };
    var gatewayExtensionSupervisor = new GatewayPresenceExtensionSupervisor(
        message => LogManager.WriteLog($"[Gateway] {message}"));
    using var softwareHttp = rootProvider.GetRequiredService<IHttpClientFactory>().CreateClient("AgentAuthApi");
    softwareHttp.MaxResponseContentBufferSize = 4 * 1024 * 1024;
    var softwareInventory = new NetRatel.Client.Service.SoftwareInventory.SoftwareInventoryWorker(softwareHttp,
        string.IsNullOrWhiteSpace(cfg.AutoUpdate.StateDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NetRatel", "state")
            : cfg.AutoUpdate.StateDirectory,
        message => LogManager.WriteLog($"[SoftwareInventory] {message}"));
    var gatewayClient = new AgentGatewayPresenceClient(
        gatewayOptions,
        tokenService,
        0,
        agentId,
        GetAgentVersion(),
        terminalShells,
        message => LogManager.WriteLog($"[Gateway] {message}"),
        (session, accessToken, stoppingToken) => gatewayExtensionSupervisor.RunForPresenceSessionAsync(
            session,
            accessToken,
            stoppingToken,
            (viewOnlyGateway is not null
                    ? [viewOnlyGateway]
                    : Array.Empty<GatewayPresenceExtension>()).Concat(
            [
                new GatewayPresenceExtension("telemetry", telemetryPublisher.RunForPresenceSessionAsync),
                new GatewayPresenceExtension("sensors", sensorGateway.RunForPresenceSessionAsync),
                new GatewayPresenceExtension("software-inventory", softwareInventory.RunAsync),
                new GatewayPresenceExtension("control", controlGateway.RunForPresenceSessionAsync),
                new GatewayPresenceExtension("file", fileGateway.RunForPresenceSessionAsync),
                new GatewayPresenceExtension("log", logGateway.RunForPresenceSessionAsync),
                new GatewayPresenceExtension("terminal", terminalGateway.RunForPresenceSessionAsync),
                new GatewayPresenceExtension("command", commandGateway.RunForPresenceSessionAsync),
                new GatewayPresenceExtension("job", jobGateway.RunForPresenceSessionAsync)
            ]).ToArray()),
        updateCoordinator,
        recoveryOptions: cfg.OutageRecovery,
        recoveryStateStore: OperationalRecoveryStateStore.ForInstallation(cfg.AutoUpdate.StateDirectory,
            message => LogManager.WriteLog($"[Recovery] {message}")),
        acquireToken: stoppingToken => StartupTokenAcquisition.GetAccessTokenAsync(
            cfg, tokenService, enrollmentService, credentialStore, injectedEnrollmentBootstrap,
            message => LogManager.WriteLog($"[Auth] {message}"), stoppingToken),
        resolveTenantId: TryGetTenantId,
        resolveAgentId: async stoppingToken =>
        {
            var currentCredentials = await credentialStore.LoadAsync(stoppingToken).ConfigureAwait(false);
            return currentCredentials is { } current && Guid.TryParse(current.AgentId, out var currentAgentId)
                ? currentAgentId : throw new InvalidOperationException("The enrolled agent ID is invalid.");
        },
        pendingUpdateAttemptId: updateCoordinator.ReadPendingActivation(DateTimeOffset.UtcNow)?.AttemptId,
        supportsUninstall: offboarding is not null,
        remoteSupportV3Readiness: remoteSupportReadiness,
        managedSignInHostProbe: RemoteSupportV3Host.CheckSignInHost);
    await gatewayClient.RunAsync(applicationStopping.Token).ConfigureAwait(false);
    return;
}

static TerminalHostOptions BuildTerminalHostOptions(ClientOptions cfg)
{
    var preference = Enum.TryParse<TerminalBackendPreference>(cfg.TerminalBackendPreference, true, out var parsed)
        ? parsed
        : TerminalBackendPreference.Auto;

    return new TerminalHostOptions
    {
        BackendPreference = preference,
        EnableNativeUnixPty = cfg.EnableNativeUnixPty,
        GracefulExitTimeoutMs = cfg.TerminalGracefulExitTimeoutMs > 0 ? cfg.TerminalGracefulExitTimeoutMs : 1500,
        KillTimeoutMs = cfg.TerminalKillTimeoutMs > 0 ? cfg.TerminalKillTimeoutMs : 2000
    };
}

static async Task<int> RunAuthCheckAsync(
    ClientOptions cfg,
    string appBaseDir,
    (string AgentId, string RefreshToken)? existingCredentials,
    IAgentCredentialStore credentialStore,
    IAgentEnrollmentService enrollmentService,
    ClientAgentTokenService tokenService,
    IInjectedEnrollmentBootstrap injectedEnrollmentBootstrap,
    CancellationToken ct)
{
    Console.WriteLine("[AuthCheck] Starting auth readiness check.");
    Console.WriteLine($"[AuthCheck] appBaseDir={appBaseDir}");
    Console.WriteLine($"[AuthCheck] apiBaseUrl={cfg.ApiBaseUrl}");

    var creds = existingCredentials ?? await credentialStore.LoadAsync(ct);
    if (creds is null)
    {
        try
        {
            creds = await injectedEnrollmentBootstrap.TryEnrollAsync(cfg, enrollmentService, credentialStore, ct);
            if (creds is not null)
            {
                Console.WriteLine($"[AuthCheck] Auto-enrollment from netratel.enroll.json succeeded. agentId={creds.Value.AgentId}");
            }
        }
        catch (AgentClientAuthException ex)
        {
            Console.WriteLine($"[AuthCheck] Injected enrollment failed: {ex.Message}");
            return 11;
        }
    }

    if (creds is null && !string.IsNullOrWhiteSpace(cfg.EnrollmentCode))
    {
        try
        {
            creds = await enrollmentService.EnrollAsync(cfg.EnrollmentCode, ct);
            await credentialStore.SaveAsync(creds.Value.AgentId, creds.Value.RefreshToken, ct);
            creds = await credentialStore.LoadAsync(ct);
            if (creds is null)
            {
                Console.WriteLine("[AuthCheck] Enrollment credentials were not persisted.");
                return 11;
            }

            Console.WriteLine($"[AuthCheck] Enrollment succeeded. agentId={creds.Value.AgentId}");
        }
        catch (AgentClientAuthException ex)
        {
            Console.WriteLine($"[AuthCheck] Enrollment failed: {ex.Message}");
            return 11;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[AuthCheck] Enrollment persistence failed: {ex.Message}");
            return 11;
        }
    }

    if (creds is null)
    {
        Console.WriteLine("[AuthCheck] Need enrollment: no stored credentials and no enrollment code/netratel.enroll.json available.");
        return 10;
    }

    Console.WriteLine($"[AuthCheck] Using agentId={creds.Value.AgentId}");

    string accessToken;
    DateTimeOffset expiresAtUtc;
    try
    {
        var token = await StartupTokenAcquisition.GetAccessTokenAsync(
            cfg,
            tokenService,
            enrollmentService,
            credentialStore,
            injectedEnrollmentBootstrap,
            message => Console.WriteLine($"[AuthCheck] {message}"),
            ct);
        accessToken = token.AccessToken;
        expiresAtUtc = token.ExpiresAtUtc;
        Console.WriteLine($"[AuthCheck] Access token acquired. expiresAtUtc={expiresAtUtc:O}; {AccessTokenAuditMetadata.Describe(accessToken)}");
    }
    catch (AgentClientAuthException ex)
    {
        if (IsAgentDisabled(ex))
        {
            Console.WriteLine("[AuthCheck] Agent disabled by administrator.");
            return 3;
        }

        if (ex.ShouldClearCredentials)
        {
            try
            {
                await credentialStore.ClearRefreshCredentialsAsync();
            }
            catch (AgentCredentialStoreException storeError)
            {
                Console.WriteLine($"[AuthCheck] Refresh credentials were retained because the installation identity could not be preserved: {storeError.Message}");
                return 12;
            }
        }

        Console.WriteLine($"[AuthCheck] Token request failed: {ex.Message}");
        return 12;
    }

    using var pingClient = new HttpClient
    {
        BaseAddress = new Uri(cfg.ApiBaseUrl),
        Timeout = TimeSpan.FromSeconds(20)
    };
    pingClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

    try
    {
        using var pingResponse = await pingClient.GetAsync("/api/v1/agent-auth/ping", ct);
        var pingBody = await pingResponse.Content.ReadAsStringAsync(ct);
        if (!pingResponse.IsSuccessStatusCode)
        {
            Console.WriteLine($"[AuthCheck] Agent ping failed. status={(int)pingResponse.StatusCode}, body={TrimForLog(pingBody)}");
            return 13;
        }

        Console.WriteLine($"[AuthCheck] Agent ping succeeded. status={(int)pingResponse.StatusCode}, body={TrimForLog(pingBody)}");
    }
    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
    {
        Console.WriteLine($"[AuthCheck] Agent ping failed: {ex.Message}");
        return 13;
    }

    Console.WriteLine("[AuthCheck] PASS");
    return 0;
}

static Task<(bool IsValid, string Message)> ValidateApiBaseUrlAsync(string apiBaseUrl, CancellationToken ct)
{
    ct.ThrowIfCancellationRequested();
    // Reachability cannot invalidate a locally valid deployment. Signed token
    // acquisition belongs to the supervised operational recovery owner.
    var valid = Uri.TryCreate(apiBaseUrl, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
        string.IsNullOrEmpty(uri.UserInfo);
    return Task.FromResult((valid, valid ? "ApiBaseUrl local validation passed." :
        "ApiBaseUrl must be an absolute HTTP(S) URL without credentials."));
}

static string ResolveExecutableDirectory(string fallback)
{
    var processPath = Environment.ProcessPath;
    if (!string.IsNullOrWhiteSpace(processPath))
    {
        var dir = Path.GetDirectoryName(processPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            return dir;
        }
    }

    return fallback;
}

static void LogStartupBlock(string appBaseDir, IReadOnlyCollection<string> args)
{
    var mode = ResolveProcessMode(args);
    var sessionId = OperatingSystem.IsWindows() ? Process.GetCurrentProcess().SessionId.ToString() : "n/a";
    var user = "unknown";
    if (OperatingSystem.IsWindows())
    {
        try
        {
            user = WindowsIdentity.GetCurrent().Name;
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            LogManager.WriteLog($"[RemoteSupport] Unable to read helper diagnostic state: {exception.Message}");
            user = $"{Environment.UserDomainName}\\{Environment.UserName}";
        }
    }
    else
    {
        user = Environment.UserName;
    }

    LogManager.WriteLog($"[Startup] version={GetAgentVersion()} mode={mode} pid={Environment.ProcessId} sessionId={sessionId}");
    LogManager.WriteLog($"[Startup] executable={Environment.ProcessPath ?? "unknown"}");
    LogManager.WriteLog($"[Startup] commandLine={GetSafeCommandLine(args)}");
    LogManager.WriteLog($"[Startup] appBaseDir={appBaseDir}");
    LogManager.WriteLog($"[Startup] logPath={LogManager.LogFilePath}");
    LogManager.WriteLog($"[Startup] user={user}");
}

static string GetSafeCommandLine(IReadOnlyCollection<string> args)
{
    var safeArgs = new List<string>(args.Count);
    var redactNext = false;

    foreach (var arg in args)
    {
        if (redactNext)
        {
            safeArgs.Add("<redacted>");
            redactNext = false;
            continue;
        }

        if (arg.StartsWith("--enroll=", StringComparison.OrdinalIgnoreCase) ||
            arg.StartsWith("--enrollment-code=", StringComparison.OrdinalIgnoreCase))
        {
            safeArgs.Add(arg[..(arg.IndexOf('=') + 1)] + "<redacted>");
            continue;
        }

        safeArgs.Add(arg);
        redactNext = string.Equals(arg, "--enroll", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(arg, "--enrollment-code", StringComparison.OrdinalIgnoreCase);
    }

    return string.Join(' ', safeArgs);
}

static string ResolveProcessMode(IReadOnlyCollection<string> args)
{
    if (args.Any(a => string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase)) ||
        (OperatingSystem.IsWindows() && !Environment.UserInteractive))
    {
        return "service";
    }

    return "interactive";
}

static bool IsUtilityMode(IReadOnlyCollection<string> args)
{
#pragma warning disable CA1416
    return args.Any(a => NetRatelWindowsServiceHost.UtilityArgs.Contains(a, StringComparer.OrdinalIgnoreCase));
#pragma warning restore CA1416
}

static bool IsWindowsServiceMode(IReadOnlyCollection<string> args) =>
    !IsUtilityMode(args) &&
    (args.Any(a => string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase)) ||
     (OperatingSystem.IsWindows() && !Environment.UserInteractive));

static string ResolveLogDirectory(string appBaseDir, IReadOnlyCollection<string> args)
{
    var configured = Environment.GetEnvironmentVariable("NetRatel_CLIENT_LOG_DIR")
        ?? Environment.GetEnvironmentVariable("NetRatelCLIENT__Client__LogDirectory")
        ?? Environment.GetEnvironmentVariable("NetRatelCLIENT__LogDirectory");
    if (!string.IsNullOrWhiteSpace(configured))
    {
        return configured;
    }

    var container = string.Equals(Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER"), "true", StringComparison.OrdinalIgnoreCase)
        || File.Exists("/.dockerenv");
    if (container)
    {
        return Path.Combine(appBaseDir, "logs");
    }

    var serviceMode = IsWindowsServiceMode(args);
    if (!serviceMode)
    {
        if (OperatingSystem.IsWindows())
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                return Path.Combine(localAppData, "NetRatel", "Client", "logs");
            }
        }

        return Path.Combine(appBaseDir, "logs");
    }

    if (OperatingSystem.IsWindows())
    {
        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "NetRatel",
            "Client",
            "logs",
            "service");
    }

    return "/var/lib/netratel/logs";
}

static string ResolveLogFilePrefix(IReadOnlyCollection<string> args)
{
    var version = GetAgentVersion();
    var mode = ResolveProcessMode(args);
    return mode switch
    {
        "service" => $"netratel-client-service-{version}-{Environment.ProcessId}",
        _ => $"netratel-client-{mode}-{version}-{Environment.ProcessId}"
    };
}

static string TrimForLog(string value)
{
    if (string.IsNullOrWhiteSpace(value))
    {
        return string.Empty;
    }

    const int max = 300;
    var compact = value.Replace(Environment.NewLine, " ").Trim();
    return compact.Length <= max ? compact : compact.Substring(0, max) + "...";
}

static bool IsAgentDisabled(AgentClientAuthException ex)
{
    if (string.Equals(ex.Code, "agent_disabled", StringComparison.OrdinalIgnoreCase))
    {
        return true;
    }

    return false;
}

static int? TryGetTenantId(string token)
{
    if (string.IsNullOrWhiteSpace(token))
    {
        return null;
    }

    try
    {
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(token);
        var rawTenantId = jwt.Claims.FirstOrDefault(c => c.Type == "tenant_id")?.Value;
        return int.TryParse(rawTenantId, out var tenantId) && tenantId > 0 ? tenantId : null;
    }
    catch
    {
        return null;
    }
}

static string GetAgentVersion()
{
    var assembly = Assembly.GetEntryAssembly() ?? typeof(GlobalContext).Assembly;
    var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
    if (!string.IsNullOrWhiteSpace(informational))
    {
        return informational;
    }

    return assembly.GetName().Version?.ToString() ?? "Unknown";
}

var startupArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();
if (OperatingSystem.IsWindows() && NetRatelWindowsServiceHost.ShouldRunAsService(startupArgs))
{
    NetRatelWindowsServiceHost.Run(RunClientAsync);
}
else
{
    using var nativeLifetime = new NativeConsoleLifetime();
    RunClientAsync(nativeLifetime.Stopping).GetAwaiter().GetResult();
}

[SupportedOSPlatform("windows")]
public sealed class NetRatelWindowsServiceHost : ServiceBase
{
    public static readonly string[] UtilityArgs =
    [
        "--enroll",
        "--auth-check",
        "--help",
        "-h",
        "/?",
        "--version",
        RemoteSupportV3Host.PackageProbeCommand,
        RemoteSupportV3Host.LogonProbeCommand,
        RemoteSupportV3Host.SignInHostProbeCommand,
        RemoteSupportV3Host.ManagedDesktopAccountCommand,
        RemoteSupportV3Host.HelperCommand,
        ComputerUseHost.HelperCommand,
        ClientOffboardingHelper.Command,
        .. RemoteDesktopUserHelperConstants.RetiredCommands
    ];

    private readonly Func<CancellationToken, Task> _runAsync;
    private readonly CancellationTokenSource _stopping = new();
    private Task? _runTask;

    private NetRatelWindowsServiceHost(Func<CancellationToken, Task> runAsync)
    {
        _runAsync = runAsync;
        ServiceName = "NetRatel.Client";
        CanStop = true;
        CanShutdown = true;
    }

    public static bool ShouldRunAsService(IReadOnlyCollection<string> args)
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (args.Any(a => UtilityArgs.Contains(a, StringComparer.OrdinalIgnoreCase)))
        {
            return false;
        }

        return args.Any(a => string.Equals(a, "--service", StringComparison.OrdinalIgnoreCase))
            || !Environment.UserInteractive;
    }

    public static void Run(Func<CancellationToken, Task> runAsync)
    {
        ServiceBase.Run(new NetRatelWindowsServiceHost(runAsync));
    }

    protected override void OnStart(string[] args)
    {
        LogManager.WriteLog("[Service] Windows service start requested.");
        _runTask = Task.Run(async () =>
        {
            var failureExitCode = await NativeServiceWorker.ObserveAsync(_runAsync, _stopping.Token,
                () => Environment.ExitCode).ConfigureAwait(false);
            // Terminating while SCM still owns SERVICE_RUNNING is a real failure,
            // including on installations whose noncrash failure flag is still off.
            if (failureExitCode.HasValue && !_stopping.IsCancellationRequested)
                Environment.Exit(failureExitCode.Value);
        });
    }

    protected override void OnStop() => StopWorker("stop");
    protected override void OnShutdown() => StopWorker("shutdown");

    private void StopWorker(string reason)
    {
        LogManager.WriteLog($"[Service] Windows {reason} requested.");
        _stopping.Cancel();
        if (reason == "stop") RequestAdditionalTime(15000);
        try
        {
            if (_runTask is not null && !_runTask.Wait(TimeSpan.FromSeconds(10)))
                LogManager.WriteLog("[Service] Bounded worker shutdown join expired.");
        }
        catch (AggregateException ex)
        {
            LogManager.WriteLog($"[Service] Worker shutdown observed {ex.InnerException?.GetType().Name}.");
        }
        ExitCode = 0;
        Environment.ExitCode = 0;
        // Returning reports successful SERVICE_STOPPED; deliberate stop never
        // masquerades as a worker crash. ServiceBase.Run then returns normally.
    }

}

public static class GlobalContext
{
    public static string version = "Unknown";
    public static string? ClientName = null;
    public static string? HostName = null;
    public static string? IpAddress = null;
}
