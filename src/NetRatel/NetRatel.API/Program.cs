using NetRatel.ServiceDefaults;
using NetRatel.API.Endpoints.Auth;
﻿using NetRatel.API.Endpoints.Client;
using NetRatel.Infrastructure.Netclaw;
using NetRatel.API.Services.Monitoring;
using NetRatel.API.Services.Sensors;
using NetRatel.API.Services.ClusterOperations;
using NetRatel.API.Endpoints.Monitoring;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.ResponseCompression;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using System.Security.Cryptography;
using System.Security.Claims;
using System.Linq;
using System.IO;
using System.Threading.RateLimiting;
using NetRatel.API.Endpoints;
using NetRatel.Application;
using NetRatel.Application.Abstractions;
using NetRatel.Application.Agents;
using NetRatel.Infrastructure;
using NetRatel.API.Realtime;
using NetRatel.API.Services;
using NetRatel.API.Services.Jobs;
using NetRatel.API.Services.Operations;
using NetRatel.API.Models;
using NetRatel.API.Security;
using NetRatel.API.Security.M2M;
using Microsoft.AspNetCore.Authorization;
using NetRatel.Shared.Connectivity;
using NetRatel.Shared.Operations;
using NetRatel.Application.Common;
using NetRatel.Application.Events;
using NetRatel.Infrastructure.Services;
using NetRatel.Infrastructure.Events;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Startup;
using Microsoft.OpenApi;
using NetRatel.API.Services.Orchestration;
using NetRatel.API.Services.Events;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.API.Services.Requests;
using NetRatel.API.Services.Search;
using NetRatel.API.Services.Terminal;
using NetRatel.API.Ops;
using NetRatel.API.Gateway;
using NetRatel.Akka.Configuration;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using HttpProtocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols;
using System.Net;
using System.Net.Security;
using NetRatel.API.Bootstrap;
using NetRatel.API.Security.Local;
using NetRatel.API.Security.Authorization;
using NetRatel.API.Security.Integration;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Identity.Branding;
using NetRatel.Infrastructure.Persistence;
using NetRatel.API.OpenApi;
using NetRatel.API.Endpoints.SystemPairing;
using NetRatel.Infrastructure.SystemPairing;
using Npgsql;

if (args is ["--gssapi-application-smoke"])
{
    // Keep the dependency check on the actual API assembly. This invokes the
    // .NET negotiated-authentication primitive that reaches the platform
    // GSSAPI implementation; it is deliberately separate from the image
    // liveness/native-loader check in tools/ci/test-api-runtime-dependency.sh.
    using var authentication = new NegotiateAuthentication(new NegotiateAuthenticationClientOptions
    {
        Package = "Negotiate",
        TargetName = "HTTP/netratel-gssapi-smoke",
        Credential = CredentialCache.DefaultNetworkCredentials
    });
    var outgoing = authentication.GetOutgoingBlob(ReadOnlySpan<byte>.Empty, out var status);
    // A disposable API image has no Kerberos ticket or domain credentials, so
    // UnknownCredentials is the expected terminal result after the native
    // GSSAPI exchange has been reached. Missing-library and unsupported-path
    // failures still throw or return a different status and fail the smoke.
    if (status is not (NegotiateAuthenticationStatusCode.ContinueNeeded or
        NegotiateAuthenticationStatusCode.Completed or
        NegotiateAuthenticationStatusCode.UnknownCredentials))
    {
        Console.Error.WriteLine($"GSSAPI application path returned unexpected status '{status}'.");
        Environment.ExitCode = 1;
        return;
    }

    Console.WriteLine($"GSSAPI application path reached: package={authentication.Package}; status={status}; outgoingBytes={outgoing?.Length ?? 0}");
    return;
}

var builder = WebApplication.CreateBuilder(args);
var secretKeyRing = new SecretKeyRing(builder.Configuration);
if (args is [SecretKeyRing.WrapCommand])
{
    var wrapped = secretKeyRing.WrapExistingKeys();
    Console.WriteLine($"Enrolled {wrapped} existing API key files.");
    return;
}
builder.AddNetRatelDiagnosticLogging();
// Public install URLs are bearer capabilities; framework request-start logs include raw paths.
builder.Logging.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
NetRatelDatabaseConfigurationResolver.ValidateProvider(builder.Configuration);

// Bootstrap reconciliation intentionally happens before any operational registration. A fresh or
// recovering installation must expose only the setup/liveness surface; it must not initialize a
// database, OIDC handler, agent gateway, scheduler, outbox, or Akka authority in the background.
var bootstrapOptions = BootstrapOptions.FromConfiguration(builder.Configuration);
if (BootstrapOperatorCommand.IsSupported(args))
{
    Environment.ExitCode = await BootstrapOperatorCommand.RunAsync(
        args[0], bootstrapOptions, Console.Out, Console.Error);
    return;
}

var startupDatabase = new Lazy<NetRatelDatabaseConfiguration>(() => NetRatelDatabaseConfigurationResolver.Resolve(builder.Configuration));
var bootstrapLifecycle = new BootstrapLifecycleService(new BootstrapStateStore(bootstrapOptions), builder.Configuration, startupDatabase);
var bootstrapDescriptor = await bootstrapLifecycle.InitializeAsync();
if (args is [UnattendedBootstrapCommand.CommandName])
{
    if (bootstrapDescriptor.State != BootstrapState.Unconfigured)
    {
        await Console.Error.WriteLineAsync("Unattended initialization is available only for an unconfigured NetRatel instance.");
        return;
    }

    var command = new UnattendedBootstrapCommand(
        bootstrapOptions,
        bootstrapLifecycle,
        new BootstrapInitializationService(
            new BootstrapStateStore(bootstrapOptions),
            builder.Configuration,
            new PasswordHasher<LocalUser>(),
            Options.Create(BootstrapApplicationExtensions.CreateBootstrapIdentityOptions())));
    var result = await command.InitializeAsync();
    if (!result.Succeeded)
    {
        await Console.Error.WriteLineAsync(result.Error ?? "Unattended initialization could not be completed.");
        return;
    }

    await Console.Out.WriteLineAsync("NetRatel initialization completed. Start the API normally to serve the application.");
    return;
}
if (args is [DeploymentLocalAdministratorRecoveryCommand.CommandName])
{
    if (bootstrapDescriptor.State != BootstrapState.Ready)
    {
        await Console.Error.WriteLineAsync("Deployment-local administrator recovery is available only for a ready NetRatel instance.");
        return;
    }

    var command = new DeploymentLocalAdministratorRecoveryCommand(
        bootstrapOptions,
        new BootstrapInitializationService(
            new BootstrapStateStore(bootstrapOptions),
            builder.Configuration,
            new PasswordHasher<LocalUser>(),
            Options.Create(BootstrapApplicationExtensions.CreateBootstrapIdentityOptions())));
    var result = await command.RecoverAsync();
    if (!result.Succeeded)
    {
        await Console.Error.WriteLineAsync(result.Error ?? "Deployment-local administrator recovery could not be completed.");
        return;
    }

    await Console.Out.WriteLineAsync("Local administrator recovery completed. Existing local sessions were invalidated.");
    return;
}
if (bootstrapDescriptor.State != BootstrapState.Ready)
{
    builder.Services.AddBootstrapRuntime(bootstrapOptions, builder.Configuration);
    if (bootstrapDescriptor is { State: BootstrapState.RecoveryRequired, RecoveryReason: "configured-storage-unavailable",
        SelectedProvider: "PostgreSQL", OperationId: null, AdoptedExistingInstallation: false })
        builder.Services.AddHostedService<BootstrapStorageRecovery>();
    builder.ConfigureBootstrapListener();
    var bootstrapApp = builder.Build();
    bootstrapApp.UseBootstrapRuntime();
    bootstrapApp.Run();
    return;
}

var aiAgentOpsLogBuffer = new AiAgentOpsLogBuffer();

builder.AddServiceDefaults();
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddNpgsql());
builder.Services.AddNetRatelAkkaRuntime(builder.Configuration);
builder.Services.AddSingleton<AgentGatewayRenewalAuthenticator>();
builder.Services.AddSingleton<AgentGatewayAuthenticationLeaseRegistry>();
builder.Services.AddSingleton(aiAgentOpsLogBuffer);
builder.Logging.AddProvider(new AiAgentOpsLoggerProvider(aiAgentOpsLogBuffer));
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICorrelationContext, HttpCorrelationContext>();
var mcpDelegationOptions = McpOperatorDelegationOptions.FromConfiguration(builder.Configuration);
mcpDelegationOptions.EnsureValid();
builder.Services.AddSingleton(mcpDelegationOptions);
builder.Services.AddSingleton<McpOperatorDelegationTokenService>();
var mcpLocalAgentOptions = builder.Configuration.GetSection(McpOperatorLocalAgentOptions.SectionName).Get<McpOperatorLocalAgentOptions>()
    ?? new McpOperatorLocalAgentOptions();
mcpLocalAgentOptions.EnsureValid();
builder.Services.AddSingleton(mcpLocalAgentOptions);
builder.Services.AddScoped<McpOperatorClientObservabilityService>();
builder.Services.Configure<NetRatel.API.Services.ComputerUse.ComputerUseOptions>(
    builder.Configuration.GetSection(NetRatel.API.Services.ComputerUse.ComputerUseOptions.SectionName));
builder.Services.AddScoped<NetRatel.API.Endpoints.Client.ComputerUseOperatorService>();
builder.Services.AddSingleton<NetRatel.API.Services.ComputerUse.IComputerUseSessionInventory, NetRatel.API.Services.ComputerUse.ComputerUseSessionInventory>();
builder.Services.AddSingleton<NetRatel.API.Services.ComputerUse.IComputerUseGateway, NetRatel.API.Services.ComputerUse.ComputerUseGateway>();
builder.Services.AddScoped<NetRatel.API.Services.Operations.McpDevelopmentScriptAdapter>();
builder.Services.AddScoped<McpOperatorTaskReconciliationService>();
builder.Services.AddHostedService<McpOperatorTaskReconciliationHostedService>();
builder.Services.AddResponseCompression(options =>
{
    options.MimeTypes = ResponseCompressionDefaults.MimeTypes
        .Where(m => !string.Equals(m, "text/event-stream", StringComparison.OrdinalIgnoreCase));
    options.ExcludedMimeTypes = new[] { "text/event-stream" };
});


builder.Services.AddIntegrationPairing();

// Add services to the container.
builder.Services
  .AddCors(o => o.AddDefaultPolicy(p => p
    .AllowAnyOrigin()
    .AllowAnyHeader()
    .AllowAnyMethod()));
builder.Services.AddRateLimiter(rateLimits =>
{
    rateLimits.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    rateLimits.GlobalLimiter = AgentAuthenticationRequestLimits.CreateRateLimiter();
    rateLimits.AddPolicy("local-login", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    rateLimits.AddPolicy("local-security", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.User.FindFirstValue(ClaimTypes.NameIdentifier)
                ?? context.Connection.RemoteIpAddress?.ToString()
                ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
    rateLimits.AddPolicy("public-client-install", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 60,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

#region Authentication & Authorization
// Normalize inbound claims (avoid legacy remapping)
JwtSecurityTokenHandler.DefaultInboundClaimTypeMap.Clear();
var localAuthenticationOptions = LocalAuthenticationOptions.FromConfiguration(builder.Configuration);
builder.Services.AddSingleton(localAuthenticationOptions);
var machineTokenConfiguration = builder.Configuration.GetSection("Authentication:MachineToken");
if (!machineTokenConfiguration.Exists())
{
    // Kept as a read-only compatibility alias for deployments that have not
    // migrated their configuration yet. New deployments use MachineToken.
    machineTokenConfiguration = builder.Configuration.GetSection("Authentication:OidcAiAgent");
}

var machineTokenOptions = machineTokenConfiguration.Get<MachineTokenAuthenticationOptions>()
    ?? new MachineTokenAuthenticationOptions();
machineTokenOptions.Validate();
if (machineTokenOptions.Enabled)
{
    var human = builder.Configuration.GetSection("Authentication:Oidc");
    if (!human.Exists())
        human = builder.Configuration.GetSection("Authentication:Azure");
    var humanAudiences = (human.GetSection("Audiences").Get<string[]>() ?? [])
        .Concat([human["Audience"], human["ClientId"], builder.Configuration["AzureAd:ClientId"],
            builder.Configuration["AzureAd:Audience"], builder.Configuration["AzureAd:AppIdUri"]]);
    if (humanAudiences.Contains(machineTokenOptions.Audience, StringComparer.Ordinal))
        throw new InvalidOperationException("Machine-token authentication requires a dedicated audience distinct from human OIDC audiences.");
}

// Multiple JWT bearer schemes:
builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultScheme = "Bearer";
        options.DefaultChallengeScheme = "Bearer";
    })
    .AddPolicyScheme("Bearer", "Bearer", options =>
    {
        options.ForwardDefaultSelector = context =>
        {
            var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
            if (string.IsNullOrWhiteSpace(authHeader) && localAuthenticationOptions.SupportsLocalAccounts &&
                context.Request.Cookies.ContainsKey(localAuthenticationOptions.CookieName))
            {
                return LocalAuthenticationOptions.Scheme;
            }
            var configuredAgentIssuer = builder.Configuration["AgentAuth:Issuer"]?.TrimEnd('/');
            var configuredSystemIssuer = builder.Configuration["SystemToken:Issuer"]?.TrimEnd('/');
            if (authHeader?.StartsWith("System ", StringComparison.OrdinalIgnoreCase) == true)
            {
                return "System";
            }

            if (!string.IsNullOrEmpty(authHeader) && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                var token = authHeader.Substring("Bearer ".Length);
                if (FileBrowserOidcCredential.IsWrapped(token.Trim()))
                {
                    return "Oidc";
                }
                if (token.StartsWith(IntegrationCredentialService.ApiTokenPrefix, StringComparison.Ordinal))
                {
                    return IntegrationCredentialAuthenticationHandler.SchemeName;
                }
                var handler = new JwtSecurityTokenHandler();
                try
                {
                    var jwt = handler.ReadJwtToken(token);
                    var issuer = jwt.Issuer ?? string.Empty;
                    var tokenUse = jwt.Claims.FirstOrDefault(c => c.Type == "token_use")?.Value;
                    if (ServiceIdentityAuthenticationHandler.SelectServiceIssuer(jwt, string.Empty))
                    {
                        return ServiceIdentityAuthenticationHandler.SchemeName;
                    }
                    var authMode = jwt.Claims.FirstOrDefault(c => c.Type == "auth_mode")?.Value;
                    var isSystemToken =
                        string.Equals(tokenUse, "system", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(authMode, "development", StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrWhiteSpace(configuredSystemIssuer) &&
                         string.Equals(issuer.TrimEnd('/'), configuredSystemIssuer, StringComparison.OrdinalIgnoreCase) &&
                         string.Equals(tokenUse, "system", StringComparison.OrdinalIgnoreCase));
                    if (isSystemToken)
                    {
                        return "System";
                    }

                    var isAgentToken =
                        !string.IsNullOrWhiteSpace(configuredAgentIssuer) &&
                        string.Equals(issuer.TrimEnd('/'), configuredAgentIssuer, StringComparison.OrdinalIgnoreCase) &&
                        (jwt.Claims.Any(c => c.Type == "agent_id")
                         || jwt.Claims.Any(c => c.Type == "role" && string.Equals(c.Value, "agent", StringComparison.OrdinalIgnoreCase)));
                    if (isAgentToken)
                    {
                        return "Agent";
                    }

                    if (MachineTokenAuthentication.IsCandidate(jwt, machineTokenOptions))
                    {
                        return "MachineToken";
                    }

                }
                catch (ArgumentException)
                {
                    return "Oidc";
                }
                catch (SecurityTokenException)
                {
                    return "Oidc";
                }
            }

            // All remaining bearer tokens are handled by the deployment's
            // provider-neutral OIDC configuration. Agent, system, and machine
            // credentials are selected above from their validated issuers.
            return "Oidc";
        };
    })
    .AddScheme<AuthenticationSchemeOptions, IntegrationCredentialAuthenticationHandler>(
        IntegrationCredentialAuthenticationHandler.SchemeName, _ => { })
    .AddJwtBearer("MachineToken", options =>
        MachineTokenAuthentication.Configure(options, machineTokenOptions, builder.Environment.IsDevelopment()))
    .AddJwtBearer("Oidc", options =>
    {
        var oidc = OidcApiConfiguration.Resolve(builder.Configuration);

        options.RequireHttpsMetadata = !builder.Environment.IsDevelopment();
        options.Authority = oidc.Authority;

        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuers = oidc.ValidIssuers.Length == 0 ? null : oidc.ValidIssuers,
            ValidateAudience = true,
            ValidAudiences = oidc.Audiences.Length == 0 ? null : oidc.Audiences,
            ValidAudience = oidc.Audiences.Length == 0 ? oidc.Audience : null,
            // LocalPrincipalClaimsTransformation accepts only the validated
            // OIDC identity. Keep this explicit rather than depending on the
            // IdentityModel default authentication type.
            AuthenticationType = "Oidc",
            RoleClaimType = oidc.RoleClaimType,
            NameClaimType = oidc.NameClaimType,
            ClockSkew = TimeSpan.FromMinutes(10)
        };
        options.MapInboundClaims = false;
        options.IncludeErrorDetails = builder.Environment.IsDevelopment();
        options.Events.OnMessageReceived = FileBrowserOidcAuthentication.ReadTokenAsync;
        options.Events.OnTokenValidated = context => context.HttpContext.RequestServices
            .GetRequiredService<NetRatel.API.Security.Local.OidcUserProfile>().EnrichAsync(context);
    })
    .AddJwtBearer("System", options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = builder.Configuration["SystemToken:Issuer"],
            ValidateAudience = true,
            ValidAudience = builder.Configuration["SystemToken:Audience"],
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(builder.Configuration["SystemTokenSecret"] ?? string.Empty)),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
            NameClaimType = "preferred_username",
            RoleClaimType = "groups"
        };
        options.IncludeErrorDetails = builder.Environment.IsDevelopment();
        options.RequireHttpsMetadata = false;
    })
    .AddJwtBearer("Agent", options =>
    {
        var agentAuth = builder.Configuration.GetSection("AgentAuth");
        var agentIssuer = agentAuth["Issuer"];
        var agentAudiences = (agentAuth.Get<AgentAuthOptions>() ?? new AgentAuthOptions()).GetAcceptedAudiences();

        options.RequireHttpsMetadata = false;
        options.IncludeErrorDetails = builder.Environment.IsDevelopment();
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = agentIssuer,
            ValidateAudience = true,
            ValidAudiences = agentAudiences,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeyResolver = (_, _, _, _) => ResolveAgentSigningValidationKeys(builder.Configuration),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
            NameClaimType = "sub",
            RoleClaimType = "role"
        };
    })
    .AddCookie(LocalAuthenticationOptions.Scheme, options =>
    {
        options.Cookie.Name = localAuthenticationOptions.CookieName;
        options.Cookie.HttpOnly = true;
        options.Cookie.Path = "/";
        options.Cookie.SameSite = SameSiteMode.Lax;
        // The only HTTP profile is an operator-opted-in, loopback-bound Compose evaluation.
        // Public deployments leave this false and always receive a Secure cookie.
        options.Cookie.SecurePolicy = localAuthenticationOptions.AllowInsecureLocalhost
            ? CookieSecurePolicy.SameAsRequest
            : CookieSecurePolicy.Always;
        options.ExpireTimeSpan = TimeSpan.FromHours(8);
        options.SlidingExpiration = true;
        options.Events.OnValidatePrincipal = async context =>
        {
            var userId = context.Principal?.FindFirstValue(ClaimTypes.NameIdentifier);
            if (!localAuthenticationOptions.SupportsLocalAccounts || string.IsNullOrWhiteSpace(userId))
            {
                context.RejectPrincipal();
                return;
            }

            var users = context.HttpContext.RequestServices.GetRequiredService<UserManager<LocalUser>>();
            LocalUser? user;
            try
            {
                user = await users.FindByIdAsync(userId).ConfigureAwait(false);
            }
            catch (Exception exception) when (DatabaseExceptionClassifier.IsAvailabilityFailure(exception))
            {
                throw new LocalAuthenticationUnavailableException();
            }

            if (user is null || !LocalSessionValidator.IsValid(context.Principal!, user))
            {
                context.RejectPrincipal();
                await context.HttpContext.SignOutAsync(LocalAuthenticationOptions.Scheme).ConfigureAwait(false);
            }
        };
        options.Events.OnRedirectToLogin = context =>
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
        options.Events.OnRedirectToAccessDenied = context =>
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        };
    });

ManagedOperationAuthorization.AddAuthentication(builder.Services.AddAuthentication());

builder.Services.AddAuthorization(options =>
{
    MonitoringAuthorization.AddPolicies(options);
    SensorEndpoints.AddSensorPolicies(options);
    ManagedOperationAuthorization.AddPolicies(options);
    MonitoringFlowPermissionAuthorization.AddDiscoveryPolicy(options, JobEndpoints.ScheduleAccessPolicy, NetRatelPermissions.JobManagement);
    McpOperatorFileAuthorization.AddPolicies(options);
    ClientMetadataAuthorization.AddPolicies(options);
    NetclawAuthorization.AddPolicies(options);
    string? ResolveAdminId() => builder.Configuration["Authorization:Oidc:AdminGroupId"]
                                 ?? builder.Configuration["Authorization:Azure:AdminGroupId"]
                                 ?? builder.Configuration["AzureAd:AdminGroupId"]
                                 ?? builder.Configuration["Jwt:AdminGroupId"];

    var m2m = builder.Configuration.GetSection("M2M").Get<M2MOptions>() ?? new M2MOptions
    {
        Authority = string.Empty,
        Audience = string.Empty,
        AllowedCallerClientIds = Array.Empty<string>(),
        AccessTokenLifetimeMinutes = 10
    };

    // A bare RequireAuthorization() only proves authentication. Integration
    // credentials are deliberately attenuated and must therefore use a route
    // with an explicit EffectiveAccessRequirement or the closed managed-operation
    // admission that binds its typed operation to current grants and MCP policy.
    // Otherwise a newly added authenticated endpoint could accidentally bypass
    // their stored grant tuples. Existing OIDC, local, M2M, machine, and
    // native-agent paths keep the established default policy unchanged.
    options.DefaultPolicy = new AuthorizationPolicyBuilder("Bearer")
        .RequireAuthenticatedUser()
        .RequireAssertion(async context => IntegrationCredentialAuthorizationBoundary.AllowsDefaultAuthenticatedRoute(context.User) &&
            (!await RequiresExplicitAccountPermissionsAsync(context).ConfigureAwait(false) ||
             await HasInstanceAdministratorOrLegacyOperatorAsync(context).ConfigureAwait(false)))
        .Build();

    AiAgentSelfStatusEndpoints.AddHttpHostSelfStatusPolicy(options);
    options.AddPolicy(AiAgentSelfStatusEndpoints.Policy, policy =>
    {
        policy.AddAuthenticationSchemes("Bearer", "M2M");
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(async context =>
        {
            if (context.User.HasClaim("auth_mode", "integration_credential"))
                return await AiAgentSelfStatusEndpoints.HasCurrentIntegrationGrantAsync(context).ConfigureAwait(false);
            if (IsAgentPrincipal(context.User) || context.User.HasClaim("token_use", "netratel_service") ||
                context.User.HasClaim("auth_mode", "service") || context.User.HasClaim("token_use", "system")) return false;
            if (HasAllowedM2MClient(context.User, m2m.AllowedCallerClientIds, m2m.Audience)) return true;
            return context.User.HasClaim("auth_mode", "machine_token") || context.User.Identities.Any(identity => identity.IsAuthenticated &&
                (identity.AuthenticationType == "Oidc" || identity.AuthenticationType == LocalAuthenticationOptions.Scheme));
        });
    });

    options.AddPolicy("McpLocalDelegationExchange", policy =>
    {
        policy.AddAuthenticationSchemes(IntegrationCredentialAuthenticationHandler.SchemeName);
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context => string.Equals(
            context.User.FindFirst("integration_credential_purpose")?.Value,
            "http_mcp",
            StringComparison.Ordinal));
    });

    options.AddPolicy("Operator", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(ctx => HasAdminClaim(ctx.User, ResolveAdminId()));
    });

    options.AddPolicy("OperationsLogAccess", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.TelemetryRead, instanceScope: true));
    });

    options.AddPolicy("InstanceAdministrator", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.UserRoleAdministration, instanceScope: true));
    });

    options.AddPolicy("AccessAdministration", policy =>
    {
        policy.RequireAuthenticatedUser();
    });

    options.AddPolicy("TenantAdministrator", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.TenantAdministration));
    });

    options.AddPolicy("ClientManager", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.ClientManagement));
    });

    MonitoringFlowPermissionAuthorization.AddDiscoveryPolicy(options, "SoftwareInventoryDiscovery", NetRatel.Infrastructure.Identity.Authorization.NetRatelPermissions.TelemetryRead);
    options.AddPolicy("TelemetryReader", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.TelemetryRead));
    });

    options.AddPolicy("TerminalOperator", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.TerminalAccess,
            resourceKind: NetRatel.Shared.Contracts.Access.AccessResourceKind.Client));
    });

    options.AddPolicy("TerminalSessionAccess", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new TerminalSessionAccessRequirement());
    });

    options.AddPolicy("RemoteSupportOperator", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.RemoteSupport));
    });
    MonitoringFlowPermissionAuthorization.AddResourceAccountPolicy(options, AgentRemoteSupportV3Endpoints.AuthorizationPolicy);

    options.AddPolicy("ScriptEditor", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.ScriptEdit));
    });
    options.AddPolicy(ScriptLibraryAuthorization.PolicyName, policy => policy.RequireAuthenticatedUser());

    options.AddPolicy("EventDeliveryManager", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.EventDeliveryManage));
    });

    options.AddPolicy("AuditReader", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.AuditRead));
    });

    options.AddPolicy("CommandOperator", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.ScriptExecute));
    });

    options.AddPolicy("FileReader", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.FileRead, resourceKind: NetRatel.Shared.Contracts.Access.AccessResourceKind.Client));
    });

    options.AddPolicy("FileWriter", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.FileWrite, resourceKind: NetRatel.Shared.Contracts.Access.AccessResourceKind.Client));
    });

    options.AddPolicy("FileDeleter", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.FileDelete, resourceKind: NetRatel.Shared.Contracts.Access.AccessResourceKind.Client));
    });
    options.AddPolicy(AgentFileGatewayEndpoints.EntryMutationPolicy, AgentFileGatewayEndpoints.ConfigureEntryMutationPolicy);

    options.AddPolicy("ArtifactPublisher", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.ArtifactPublication));
    });

    options.AddPolicy("McpOperatorPolicyAdmin", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.McpPolicyAdministration, legacyRequiredScope: "netratel.mcp.admin"));
    });

    options.AddPolicy("RealtimeAccess", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.ClientManagement, instanceScope: true));
    });

    options.AddPolicy("ClientArtifactsWrite", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new EffectiveAccessRequirement(NetRatelPermissions.ClientManagement, instanceScope: true));
    });

    options.AddPolicy("ClientArtifactsUpload", policy =>
    {
        policy.AddAuthenticationSchemes("Bearer", "M2M");
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(async ctx =>
        {
            if (HasAllowedM2MClient(ctx.User, m2m.AllowedCallerClientIds, m2m.Audience))
                return true;
            return await HasInstanceAdministratorOrLegacyOperatorAsync(ctx).ConfigureAwait(false);
        });
    });

    options.AddPolicy("HealthRead", policy =>
    {
        policy.AddAuthenticationSchemes("Bearer", "M2M");
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(async ctx =>
        {
            if (HasAllowedM2MClient(ctx.User, m2m.AllowedCallerClientIds, m2m.Audience))
                return true;
            return await HasInstanceAdministratorOrLegacyOperatorAsync(ctx).ConfigureAwait(false);
        });
    });

    options.AddPolicy("ClientArtifactsDownload", policy =>
    {
        policy.AddAuthenticationSchemes("Bearer", "M2M", "Agent");
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(async ctx =>
            HasAllowedM2MClient(ctx.User, m2m.AllowedCallerClientIds, m2m.Audience) ||
            (IsAgentPrincipal(ctx.User) && HasScope(ctx.User, "netratel:connect")) ||
            await HasInstanceAdministratorOrLegacyOperatorAsync(ctx).ConfigureAwait(false));
    });

    // Require Operator by default (unless [AllowAnonymous])
    options.FallbackPolicy = new AuthorizationPolicyBuilder()
        .RequireAuthenticatedUser()
        .RequireAssertion(ctx => HasAdminClaim(ctx.User, ResolveAdminId()))
        .Build();

    options.AddPolicy("M2MOnly", policy =>
    {
        policy.AddAuthenticationSchemes("M2M");
        policy.RequireAuthenticatedUser();
        policy.AddRequirements(new AllowedClientRequirement(m2m.AllowedCallerClientIds));
    });

    options.AddPolicy("AgentAccess", policy =>
    {
        policy.AddAuthenticationSchemes("Agent");
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(ctx => IsAgentPrincipal(ctx.User));
    });

    options.AddPolicy("AgentGatewayAccess", policy =>
    {
        policy.AddAuthenticationSchemes("Agent");
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(ctx =>
            AgentGatewayIdentityResolver.TryResolve(ctx.User, out _, out _));
    });

    options.AddPolicy("MachineTokenApi", policy =>
    {
        policy.AddAuthenticationSchemes("MachineToken");
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(_ => machineTokenOptions.Enabled);
        policy.RequireClaim("auth_mode", "machine_token");
    });

    options.AddPolicy(LocalAuthenticationOptions.LocalUserPolicy, policy =>
    {
        policy.AddAuthenticationSchemes(LocalAuthenticationOptions.Scheme);
        policy.RequireAuthenticatedUser();
    });

    options.AddPolicy("InteractiveAccount", policy =>
    {
        policy.RequireAuthenticatedUser();
        policy.RequireAssertion(context =>
            context.User.Identities.Any(identity => identity.IsAuthenticated &&
                (string.Equals(identity.AuthenticationType, "Oidc", StringComparison.Ordinal) ||
                 string.Equals(identity.AuthenticationType, LocalAuthenticationOptions.Scheme, StringComparison.Ordinal))));
    });
});

#endregion

#region DataProtection keys
secretKeyRing.Configure(builder.Services);
builder.Services.AddSingleton<FileBrowserOidcCredential>();
builder.Services.AddSingleton<ManagedPolicyProof>();
builder.Services.AddSingleton<NetRatel.Application.RatelDesk.IRatelDeskCredentialProtector,
    NetRatel.API.Services.RatelDesk.RatelDeskCredentialProtector>();
#endregion

builder.Services.AddSingleton<IAuthorizationHandler, AllowedClientHandler>();
builder.Services.AddScoped<IAuthorizationHandler, EffectiveAccessHandler>();
MonitoringFlowPermissionAuthorization.AddHandlers(builder.Services);
ManagedOperationAuthorization.AddHandlers(builder.Services);
McpOperatorFileAuthorization.AddHandlers(builder.Services);
builder.Services.AddScoped<IAuthorizationHandler, TerminalSessionAccessHandler>();
builder.Services.AddScoped<InstanceAdministratorInvariant>();

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi(options =>
{
    options.AddDocumentTransformer((document, context, cancellationToken) =>
    {
        document.Components ??= new OpenApiComponents();
        document.Components.SecuritySchemes ??= new Dictionary<string, IOpenApiSecurityScheme>();
        document.Components.SecuritySchemes["Bearer"] = new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "Bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "OIDC bearer token. Local browser sessions and opaque API credentials are documented as separate alternatives where supported."
        };

        document.Components.SecuritySchemes["M2M"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "Bearer", BearerFormat = "JWT", Description = "Machine-to-machine access token." };
        document.Components.SecuritySchemes[ServiceIdentityAuthenticationHandler.SchemeName] = new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.Http,
            Scheme = "Bearer",
            BearerFormat = "JWT",
            Description = "Service access token constrained by the current saved connection, real tenant, credential revision and approved business scope."
        };
        document.Components.SecuritySchemes[PairingEndpoints.SetupAuthenticationScheme] = new OpenApiSecurityScheme
        {
            Name = "Authorization", Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header,
            Description = "Pairing <setup-secret> with X-Pairing-Peer and X-Pairing-Caller generation proof. Setup access cannot authorize incident or automation business operations."
        };
        document.Components.SecuritySchemes["Agent"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "Bearer", BearerFormat = "JWT", Description = "Native NetRatel Client token." };
        document.Components.SecuritySchemes["MachineToken"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "Bearer", BearerFormat = "JWT", Description = "Machine-token API credential." };
        document.Components.SecuritySchemes["IntegrationCredential"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.Http, Scheme = "Bearer", Description = "Opaque API credential constrained by its durable grants. Purpose-bound local HTTP-MCP ingress credentials require pairing and are excluded from interactive API documentation." };
        document.Components.SecuritySchemes["LocalSession"] = new OpenApiSecurityScheme { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Cookie, Name = localAuthenticationOptions.CookieName, Description = "Local-account browser session cookie." };

        return Task.CompletedTask;
    });

    options.AddOperationTransformer(NetRatelOpenApiCatalog.TransformOperationAsync);
    options.AddDocumentTransformer(NetRatelOpenApiCatalog.TransformDocumentAsync);

});

builder.Services.AddSingleton<JobRunExecutionRegistry>();
builder.Services.AddHostedService<AgentUpdateScriptSeedService>();
builder.Services.AddHostedService<McpOperatorFileArtifactRetentionService>();
builder.Services.AddHostedService<RemoteSupportV3MetadataRetention>();
if (builder.Environment.IsDevelopment())
{
    builder.Services.AddHostedService<DevelopmentMcpFileArtifactRetentionService>();
}
builder.Services.AddSingleton<ClientUpdateBroadcaster>();
builder.Services.AddSingleton<ClientLogBroadcaster>();
builder.Services.AddSingleton<IAgentTelemetryCompatibilityRegistry, GatewayTelemetryCompatibilityRegistry>();
builder.Services.AddScoped<ITenantLookupService, PostgresTenantLookupService>();
builder.Services.AddScoped<IClientScriptService, ClientScriptService>();
builder.Services.Configure<ClientArtifactsOptions>(builder.Configuration.GetSection("ClientArtifacts"));
builder.Services.Configure<AgentAuthOptions>(builder.Configuration.GetSection("AgentAuth"));
builder.Services.Configure<SecurityHardeningOptions>(builder.Configuration.GetSection("Security"));
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection("StorageOptions"));
builder.Services.AddClientInstallationOptions(builder.Configuration);
builder.Services.AddSingleton<StorageInitializer>();
builder.Services.AddScoped<IClientArtifactsService, ClientArtifactsService>();
builder.Services.AddScoped<ClientInstallLinkService>();
builder.Services.AddHttpClient("GitHubClientReleases", http =>
    {
        http.BaseAddress = new Uri("https://api.github.com/");
        http.Timeout = TimeSpan.FromSeconds(15);
    })
    .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = System.Net.DecompressionMethods.GZip | System.Net.DecompressionMethods.Deflate,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
builder.Services.AddSingleton<IGitHubClientReleaseCatalog>(services =>
    new GitHubClientReleaseCatalog(
        services.GetRequiredService<IHttpClientFactory>().CreateClient("GitHubClientReleases"),
        services.GetRequiredService<IConfiguration>(),
        services.GetRequiredService<TimeProvider>(),
        services.GetRequiredService<ILogger<GitHubClientReleaseCatalog>>()));
builder.Services.AddHttpClient("GitHubClientAssets", http => http.Timeout = Timeout.InfiniteTimeSpan)
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped(services => new GitHubClientAssetDownloader(
    services.GetRequiredService<IHttpClientFactory>().CreateClient("GitHubClientAssets"),
    services.GetRequiredService<IConfiguration>()));
builder.Services.AddScoped<ClientReleaseImportService>();
builder.Services.AddScoped<ClientReleaseDeletionService>();
builder.Services.AddScoped<ClientReleaseRetentionService>();
builder.Services.AddScoped<ClientReleaseManagementService>();
builder.Services.AddOptions<ClientReleaseRetentionOptions>().BindConfiguration(ClientReleaseRetentionOptions.Section)
    .Validate(options => options.KeepStablePerRuntime is >= 1 and <= 100 &&
        options.KeepPrereleasePerRuntime is >= 1 and <= 100 && options.MaximumBatchSize is >= 1 and <= 20,
        "Artifact retention requires 1–100 releases per channel and a batch size of 1–20.")
    .ValidateOnStart();
builder.Services.AddScoped<ClientReleaseWorkspaceService>();
builder.Services.AddHostedService<ClientReleaseDeletionWorker>();
builder.Services.AddScoped<ClientReleaseAutomationService>();
builder.Services.AddHostedService<ClientReleaseAutomationWorker>();
builder.Services.AddHostedService<ClientReleaseImportWorker>();
builder.Services.AddScoped<ClientUpdateAuthorityService>();
builder.Services.AddSingleton<ClientUpdateActivityBroker>();
builder.Services.AddHostedService<ClientUpdateActivityListener>();
builder.Services.AddSingleton<ExecutionActivityBroker>();
builder.Services.AddHostedService<ExecutionActivityListener>();
builder.Services.AddScoped<IClientUpdateActivationAuthority>(services => services.GetRequiredService<ClientUpdateAuthorityService>());
builder.Services.AddScoped<IClientUpdatePublisher>(services => services.GetRequiredService<ClientUpdateAuthorityService>());
builder.Services.AddScoped<IClientUpdateOperatorAuthority>(services => services.GetRequiredService<ClientUpdateAuthorityService>());
builder.Services.AddScoped<IMcpOperatorEventAuthority, McpOperatorEventAuthority>();
builder.Services.AddScoped<IMcpOperatorConnectivityAuthority, McpOperatorConnectivityAuthority>();
builder.Services.AddSingleton<ClientUpdateCatalog>();
builder.Services.AddSingleton<IClientUpdateCatalog>(services => services.GetRequiredService<ClientUpdateCatalog>());
builder.Services.AddHostedService<ClientUpdateCatalogRefreshService>();
builder.Services.AddHealthChecks().AddCheck<ClientUpdateCatalogHealthCheck>(
    "client-update-catalog", tags: ["ready", "client-updates", "akka-authority"]);
builder.Services.AddScoped<JobTargetApiService>();
builder.Services.AddScoped<JobTaskBridge>();
builder.Services.AddSingleton<JobAuthorityIdGenerator>();
builder.Services.AddScoped<INetRatelExternalServiceCallbackClient, NetRatelExternalServiceCallbackClient>();
// M2M (machine-to-machine) configuration and services
builder.Services.Configure<M2MOptions>(builder.Configuration.GetSection("M2M"));
builder.Services.AddSingleton<IClientCredentialsTokenService, ClientCredentialsTokenService>();
builder.Services.AddHttpClient("oidc"); // discovery & token requests
builder.Services.AddHttpClient("oidc-profile").ConfigurePrimaryHttpMessageHandler(() =>
    new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
builder.Services.AddSingleton<NetRatel.API.Security.Local.OidcUserProfile>();

// Dedicated M2M JWT bearer scheme (audience-scoped)
builder.Services.AddAuthentication()
    .AddJwtBearer("M2M", _ => { });
builder.Services.AddSingleton<IConfigureOptions<JwtBearerOptions>, M2MJwtBearerOptionsConfigurator>();

builder.Services.AddHostedService<OutboxProcessor>();
builder.Services.AddHostedService<NetRatel.Infrastructure.Flows.FlowRunWorker>();
builder.Services.AddHostedService<GlobalSearchQueryWarmupService>();
builder.Services.AddNetRatelApplication();
builder.Services.AddNetRatelInfrastructure(startupDatabase.Value);
builder.Services.AddScoped<NetRatel.API.Services.SoftwareInventoryService>();
var inventoryLimits = builder.Configuration.GetSection("SoftwareInventory").Get<InventoryLimits>() ?? new();
var inventoryDatabase = startupDatabase.Value;
var poolSize = new Npgsql.NpgsqlConnectionStringBuilder(inventoryDatabase.ConnectionString).MaxPoolSize - inventoryDatabase.PooledListenerSlots;
inventoryLimits = inventoryLimits.Budget(poolSize);
builder.Services.AddSingleton(inventoryLimits);
builder.Services.AddSingleton<InventoryPipeline>();
builder.Services.AddHostedService<InventoryFinalizer>();
builder.Services.AddSingleton<RuntimeSignals>();
builder.Services.AddSingleton<ClusterMonitor>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<ClusterMonitor>());
builder.Services.AddMonitoringFlowBridge();
builder.Services.AddOptions<SensorRuntimeOptions>().BindConfiguration(SensorRuntimeOptions.SectionName).ValidateOnStart();
builder.Services.AddSingleton<IValidateOptions<SensorRuntimeOptions>, SensorRuntimeOptionsValidator>();
builder.Services.AddScoped<SensorStore>();
builder.Services.AddScoped<SensorAdmission>();
builder.Services.AddScoped<SensorMcpPolicy>();
builder.Services.AddScoped<SensorApiService>();
builder.Services.AddScoped<SensorExecutor>();
builder.Services.AddScoped<SensorClientTestTransport>();
builder.Services.AddSingleton<SensorTestQueue>();
builder.Services.AddSingleton<NetRatel.Shared.Sensors.SensorProbeRunner>();
builder.Services.AddHostedService<SensorWorker>();
builder.Services.AddScoped<NetRatel.Infrastructure.Metrics.MetricHistoryStore>();
builder.Services.AddSingleton<NetRatel.Infrastructure.Metrics.MetricHistoryWorker>();
builder.Services.AddSingleton<NetRatel.Application.Metrics.IMetricHistoryIngestion>(provider =>
    provider.GetRequiredService<NetRatel.Infrastructure.Metrics.MetricHistoryWorker>());
builder.Services.AddHostedService(provider => provider.GetRequiredService<NetRatel.Infrastructure.Metrics.MetricHistoryWorker>());
builder.Services.AddHostedService<NetRatel.Infrastructure.Metrics.MetricHistoryMaintenance>();
builder.Services.AddScoped<NetRatel.Infrastructure.Services.JobRetentionStore>();
builder.Services.AddHostedService<NetRatel.API.Services.Jobs.JobRetentionWorker>();
builder.Services.AddScoped<MetricHistoryApiService>();
builder.Services.AddNetRatelServiceIdentityApi(builder.Configuration);
builder.Services.AddSystemPairing(builder.Configuration);
builder.Services.AddPairingApi();
builder.Services.AddOrchestrationManagedServices();
builder.Services.AddRatelDeskReceiverAdapter(builder.Configuration);
builder.Services.AddNotificationConnectors();
builder.Services.AddNetclawInvestigations();
builder.Services.AddScoped<ManagedOperationAdmission>();
builder.Services.ConfigureHttpJsonOptions(JobTargetHttpJson.Configure);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.TypeInfoResolverChain.Insert(0,
    NetRatel.Shared.Contracts.Monitoring.MetricHistoryJsonContext.Default));
builder.Services.AddScoped<McpJobTargetPolicyReader>();
builder.Services.AddScoped<McpAggregateExecutionAuthority>();
builder.Services.AddScoped<McpReviewedJobAdmissionRecovery>();
builder.Services.AddHostedService<McpReviewedJobAdmissionRecoveryWorker>();
builder.Services.AddScoped<NetRatel.Application.Jobs.IMcpAggregateExecutionAuthority>(services => services.GetRequiredService<McpAggregateExecutionAuthority>());
builder.Services.AddIdentityCore<LocalUser>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.SignIn.RequireConfirmedEmail = false;
        options.Lockout.AllowedForNewUsers = true;
        options.Lockout.MaxFailedAccessAttempts = 5;
        options.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(15);
        options.Password.RequiredLength = 15;
        options.Password.RequiredUniqueChars = 1;
        options.Password.RequireDigit = false;
        options.Password.RequireLowercase = false;
        options.Password.RequireUppercase = false;
        options.Password.RequireNonAlphanumeric = false;
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<NetRatelIdentityDbContext>()
    .AddDefaultTokenProviders();
builder.Services.AddScoped<Microsoft.AspNetCore.Authentication.IClaimsTransformation, LocalPrincipalClaimsTransformation>();
builder.Services.AddScoped<IM2MConnectivityService, NetRatel.Infrastructure.SystemPairing.PairingConnectivityService>();

// Increase upload limits (for large client artifacts)
builder.Services.Configure<FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = 1_000_000_000; // ~1 GB; set as needed
    o.MemoryBufferThreshold = 32 * 1024 * 1024;
});

var remoteSupportPeers = RemoteSupportV3ReplicaPeers.Read(builder.Configuration);
if (builder.Configuration.GetValue<bool>("Gateway:ReplicaRouting:Enabled"))
{
    if (remoteSupportPeers is null)
        throw new InvalidOperationException("Gateway replica routing requires the configured private replica listener.");
    builder.Services.AddSingleton<GatewayCapabilityDirectory>();
    builder.Services.AddSingleton<IGatewayCapabilityReadinessReader>(services => services.GetRequiredService<GatewayCapabilityDirectory>());
    builder.Services.AddSingleton<IGatewayCapabilityEnqueueFence>(services => services.GetRequiredService<GatewayCapabilityDirectory>());
    builder.Services.AddSingleton<IGatewayBrowserTerminalDirectory, GatewayBrowserTerminalDirectory>();
    builder.Services.AddSingleton(services => new GatewayCapabilityRouter(
        remoteSupportPeers.Replica, remoteSupportPeers.Instance, remoteSupportPeers.Port, remoteSupportPeers.CreateTransports(),
        services.GetRequiredService<GatewayCapabilityDirectory>().FindAsync,
        services.GetRequiredService<Yarp.ReverseProxy.Forwarder.IHttpForwarder>(),
        services.GetRequiredService<ILogger<GatewayCapabilityRouter>>()));
    builder.Services.AddSingleton(services => new GatewayCapabilityLeasePublisher(
        services.GetRequiredService<GatewayCapabilityDirectory>(), remoteSupportPeers.Replica, remoteSupportPeers.Instance,
        services.GetRequiredService<TimeProvider>(), services.GetRequiredService<ILogger<GatewayCapabilityLeasePublisher>>()));
}
if (remoteSupportPeers is not null)
{
    builder.Services.AddSingleton(_ => remoteSupportPeers);
    builder.Services.AddSingleton<RemoteSupportV3EdgeDirectory>();
    builder.Services.AddSingleton<RemoteSupportV3ReplicaRelay>();
    builder.Services.AddHttpForwarder();
}

var ingressReadiness = IngressReadinessProbe.Read(builder.Configuration);

// If hosting behind Kestrel and you need more:
builder.WebHost.ConfigureKestrel(k =>
{
    var httpPort = builder.Configuration.GetValue<int>("NetRatel_HTTP_PORT", 9222);
    if (httpPort is < 1 or > 65535)
    {
        throw new InvalidOperationException("NetRatel_HTTP_PORT must be between 1 and 65535.");
    }

    var akkaGrpcPort = builder.Configuration.GetValue<int>(
        $"{NetRatel.Akka.Configuration.NetRatelAkkaOptions.SectionName}:GatewayGrpcPort",
        9223);
    if (akkaGrpcPort is < 1 or > 65535)
    {
        throw new InvalidOperationException("NetRatelAkka:GatewayGrpcPort must be between 1 and 65535.");
    }

    // h2c and HTTP/1.1 use separate listeners so REST and legacy clients remain unchanged.
    k.ListenAnyIP(httpPort, listen => listen.Protocols = HttpProtocols.Http1);
    k.ListenAnyIP(
        akkaGrpcPort,
        listen => listen.Protocols = HttpProtocols.Http2);

    var hardening = builder.Configuration.GetSection("Security").Get<SecurityHardeningOptions>() ?? new SecurityHardeningOptions();
    k.Limits.MaxRequestBodySize = 1_000_000_000; // same limit
    if (hardening.EnableMTls)
    {
        k.ConfigureHttpsDefaults(https =>
        {
            https.ClientCertificateMode = hardening.RequireMTls
                ? ClientCertificateMode.RequireCertificate
                : ClientCertificateMode.AllowCertificate;
        });
    }
    remoteSupportPeers?.Listen(k, httpPort, akkaGrpcPort);
    ingressReadiness?.Listen(k, httpPort, akkaGrpcPort, remoteSupportPeers?.Port);
});

var app = builder.Build();
secretKeyRing.VerifyRestoredKeys(app.Services);
await using (var keyScope = app.Services.CreateAsyncScope())
{
    await secretKeyRing.RequireRingForProtectedVaultAsync(keyScope.ServiceProvider.GetRequiredService<NetRatel.Infrastructure.Persistence.OrchestratorDbContext>(),
        app.Lifetime.ApplicationStopping);
}

var storageInit = app.Services.GetRequiredService<StorageInitializer>();
storageInit.EnsureCreated();

ingressReadiness?.Use(app, () => !app.Lifetime.ApplicationStopping.IsCancellationRequested &&
    app.Services.GetRequiredService<ClusterMonitor>().IsIngressReady());
app.UseForwardedHeaders();
app.UseWebSockets();
app.UseResponseCompression();

app.UseMiddleware<NetRatel.API.Middleware.CorrelationIdMiddleware>();
app.UseMiddleware<NetRatel.API.Middleware.CorrelationLoggingMiddleware>();
app.UseMiddleware<NetRatel.API.Middleware.FlowRequestBodyLimitMiddleware>();
app.UseMiddleware<NetRatel.API.Middleware.PairingRequestBodyLimitMiddleware>();

app.MapApiEndpoints();
app.MapClientUpdateActivityEndpoints();
app.MapClusterOperations();
var runtimeSignals = app.Services.GetRequiredService<RuntimeSignals>();
app.Use(async (context, next) =>
{
    var started = System.Diagnostics.Stopwatch.GetTimestamp();
    await next(context);
    if (context.Request.Path.StartsWithSegments("/api") && context.Response.ContentType?.StartsWith("text/event-stream", StringComparison.Ordinal) != true)
        runtimeSignals.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, context.Response.StatusCode >= 500);
});
app.MapTaskExecutionStreamEndpoints();
app.MapManagedOperationEndpoints();
app.MapReadyBootstrapStatus(bootstrapDescriptor);

app.UseExceptionHandler(errorApp =>
{
    errorApp.Run(async context =>
    {
        var feature = context.Features.Get<Microsoft.AspNetCore.Diagnostics.IExceptionHandlerFeature>();
        var ex = feature?.Error;

        var (status, title) = ex switch
        {
            LocalAuthenticationUnavailableException => (StatusCodes.Status503ServiceUnavailable, "Local authentication is temporarily unavailable."),
            RequestValidationException => (StatusCodes.Status400BadRequest, "Validation error"),
            FileNotFoundException => (StatusCodes.Status404NotFound, "Resource not found"),
            BadHttpRequestException => (StatusCodes.Status400BadRequest, "Invalid request"),
            _ => (StatusCodes.Status500InternalServerError, "Unexpected error")
        };

        var corr = context.Request.Headers["X-Correlation-Id"].FirstOrDefault() ?? context.TraceIdentifier;
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/problem+json";
        context.Response.Headers["X-Correlation-Id"] = corr;

        object problem = ex is LocalAuthenticationUnavailableException
            ? new
            {
                type = $"https://httpstatuses.com/{status}",
                title,
                status,
                code = "local_authentication_unavailable",
                traceId = context.TraceIdentifier,
                extensions = new { correlationId = corr }
            }
            : new
            {
                type = $"https://httpstatuses.com/{status}",
                title,
                status,
                detail = status >= 500 ? "The operation failed. Use the correlation reference to inspect server logs." : ex?.Message,
                traceId = context.TraceIdentifier,
                extensions = new { correlationId = corr }
            };

        await context.Response.WriteAsJsonAsync(problem);
    });
});
app.UseAgentAuthenticationRequestLimits();
app.UseMiddleware<NetRatel.API.Middleware.ExceptionNotificationMiddleware>();
app.UseMiddleware<NetRatel.API.Middleware.MonitoringHttpBoundsMiddleware>();
app.UseMiddleware<NetRatel.API.Middleware.ComputerUseRequestBodyLimitMiddleware>();
app.UseHttpsRedirection();
app.UseCors();
app.UseWebSockets();
app.UseAuthentication();
app.UseRateLimiter();
app.UseMiddleware<NetRatel.API.Middleware.McpOperatorDelegationMiddleware>();
app.UseAuthorization();
if (remoteSupportPeers is not null)
{
    var relay = app.Services.GetRequiredService<RemoteSupportV3ReplicaRelay>();
    var gatewayReads = app.Services.GetService<GatewayCapabilityRouter>();
    app.Use((http, next) => gatewayReads is not null && GatewayCapabilityRouter.Handles(http)
        ? gatewayReads.InvokeAsync(http, inner => BrowserTerminalRoutingMiddleware.InvokeAsync(inner, next))
        : relay.InvokeAsync(http, next));
}
var applyMigrationsOnStartup = app.Environment.IsDevelopment() ||
    app.Configuration.GetValue<bool>("Database:ApplyMigrationsOnStartup") ||
    string.Equals(app.Configuration["OTEL_SERVICE_NAME"], "netratel-api-dev", StringComparison.OrdinalIgnoreCase);
if (applyMigrationsOnStartup)
{
    try
    {
        await app.Services.MigrateNetRatelInfrastructureAsync();
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "NetRatel infrastructure migration failed during startup.");
    }
}

try
{
    using var keyScope = app.Services.CreateScope();
    var signingService = keyScope.ServiceProvider.GetRequiredService<OidcSigningService>();
    await signingService.GetActiveSigningKeyAsync(app.Lifetime.ApplicationStopping);
    app.Logger.LogInformation("Agent-auth signing key loaded.");
}
catch (Exception ex)
{
    app.Logger.LogCritical(ex, "Agent-auth signing key probe failed; application will continue serving while token issuance reports the configuration failure.");
}

// The API owns the data-protection key ring. Protect existing values after schema
// migration, before requests can read or change secrets.
await using (var secretMigrationScope = app.Services.CreateAsyncScope())
{
    await secretMigrationScope.ServiceProvider
        .GetRequiredService<NetRatel.Infrastructure.Services.SecretService>()
        .ProtectLegacyValuesAsync(app.Lifetime.ApplicationStopping);
    await secretMigrationScope.ServiceProvider.GetRequiredService<NetRatel.Infrastructure.Services.JobSecretDefaultProtection>()
        .ProtectLegacyDefaultsAsync(app.Lifetime.ApplicationStopping);
}

app.Run();

static bool HasAdminClaim(ClaimsPrincipal user, string? adminGroupId)
{
    if (user.HasClaim("token_use", "netratel_service") || user.HasClaim("auth_mode", "service")) return false;
    var hasRole = user.Claims.Any(c =>
        (c.Type == "roles" || c.Type == ClaimTypes.Role) &&
        string.Equals(c.Value, "Operator", StringComparison.OrdinalIgnoreCase));

    var hasGroupByName = user.Claims.Any(c =>
        c.Type == "groups" && string.Equals(c.Value, "Operator", StringComparison.OrdinalIgnoreCase));

    var hasGroupById = !string.IsNullOrWhiteSpace(adminGroupId) && user.Claims.Any(c =>
        c.Type == "groups" && string.Equals(c.Value, adminGroupId, StringComparison.OrdinalIgnoreCase));

    return hasRole || hasGroupByName || hasGroupById;
}

static async Task<bool> HasInstanceAdministratorOrLegacyOperatorAsync(AuthorizationHandlerContext context)
{
    if (context.Resource is not HttpContext http) return false;
    var access = http.RequestServices.GetRequiredService<IEffectiveAccessService>();
    var snapshot = await access.GetSnapshotAsync(context.User, tenantId: null, http.RequestAborted).ConfigureAwait(false);
    return snapshot.IsLegacyOperator || snapshot.IsInstanceAdministrator;
}

static Task<bool> RequiresExplicitAccountPermissionsAsync(AuthorizationHandlerContext context)
{
    if (context.User.HasClaim("netratel_explicit_access", "true")) return Task.FromResult(true);
    return context.Resource is HttpContext http
        ? http.RequestServices.GetRequiredService<IEffectiveAccessService>().HasRestrictedGrantsAsync(context.User, http.RequestAborted)
        : Task.FromResult(false);
}

static bool HasAllowedM2MClient(ClaimsPrincipal user, IEnumerable<string> allowedClientIds, string? requiredScope)
{
    if (user.HasClaim("token_use", "netratel_service") || user.HasClaim("auth_mode", "service")) return false;
    var candidates = new[]
    {
        user.FindFirst("client_id")?.Value,
        user.FindFirst("azp")?.Value,
        user.FindFirst(JwtRegisteredClaimNames.Sub)?.Value,
        user.FindFirst(ClaimTypes.NameIdentifier)?.Value
    }.Where(v => !string.IsNullOrWhiteSpace(v));

    var allowed = allowedClientIds.ToHashSet(StringComparer.Ordinal);
    if (!candidates.Any(v => allowed.Contains(v!)))
    {
        return false;
    }

    if (string.IsNullOrWhiteSpace(requiredScope))
    {
        return true;
    }

    return user.Claims
        .Where(c => string.Equals(c.Type, "scope", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.Type, "scp", StringComparison.OrdinalIgnoreCase))
        .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Any(scope => string.Equals(scope, requiredScope, StringComparison.Ordinal));
}

static bool IsAgentPrincipal(ClaimsPrincipal user)
{
    var hasAgentRole = user.Claims.Any(c =>
        (c.Type == "role" || c.Type == "roles" || c.Type == ClaimTypes.Role) &&
        string.Equals(c.Value, "agent", StringComparison.OrdinalIgnoreCase));

    var hasAgentId = user.Claims.Any(c =>
        string.Equals(c.Type, "agent_id", StringComparison.Ordinal) &&
        !string.IsNullOrWhiteSpace(c.Value));

    return hasAgentRole || hasAgentId;
}

static bool HasScope(ClaimsPrincipal user, string requiredScope)
    => user.Claims
        .Where(c => string.Equals(c.Type, "scope", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(c.Type, "scp", StringComparison.OrdinalIgnoreCase))
        .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Any(scope => string.Equals(scope, requiredScope, StringComparison.Ordinal));

static IEnumerable<SecurityKey> ResolveAgentSigningValidationKeys(IConfiguration configuration)
{
    var options = configuration.GetSection("AgentAuth").Get<AgentAuthOptions>() ?? new AgentAuthOptions();
    var configuredPath = options.PrivateKeyPath;
    var signingKeyIds = options.GetAcceptedSigningKeyIds();

    var candidatePaths = new List<string>();
    if (!string.IsNullOrWhiteSpace(configuredPath))
    {
        candidatePaths.Add(configuredPath);
    }
    candidatePaths.Add("/app/storage/keys/netratel-agent-es256-private.pem");
    candidatePaths.Add("/app/storage/keys/spacetime-es256-private.pem");

    var keyPath = candidatePaths.FirstOrDefault(File.Exists);
    if (string.IsNullOrWhiteSpace(keyPath))
    {
        return Array.Empty<SecurityKey>();
    }

    try
    {
        var pem = File.ReadAllText(keyPath);
        var ecdsa = ECDsa.Create();
        ecdsa.ImportFromPem(pem);
        return signingKeyIds
            .Select(keyId => new ECDsaSecurityKey(ecdsa) { KeyId = keyId })
            .Cast<SecurityKey>()
            .ToArray();
    }
    catch
    {
        return Array.Empty<SecurityKey>();
    }
}
