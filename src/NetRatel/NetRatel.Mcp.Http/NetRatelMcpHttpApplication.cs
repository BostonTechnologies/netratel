using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol;
using ModelContextProtocol.Authentication;
using NetRatel.AgentClient;
using NetRatel.Mcp.Core;
using NetRatel.Mcp.Core.Prompts;
using NetRatel.Shared.Operations;
using System.Diagnostics;
using System.Security.Claims;
using System.Threading.RateLimiting;
using System.Text.Json;
using ModelContextProtocol.Protocol;

namespace NetRatel.Mcp.Http;

/// <summary>Configures the stateless, bearer-protected HTTP MCP boundary.</summary>
public static class NetRatelMcpHttpApplication
{
    public const string McpScheme = "NetRatelMcp";
    public const string JwtScheme = "NetRatelMcpJwt";
    public const string PolicyName = "NetRatelMcpRemote";
    public const string RateLimitPolicy = "NetRatelMcp";

    public static void ConfigureServices(WebApplicationBuilder builder)
    {
        builder.AddServiceDefaults();

        var httpOptions = NetRatelMcpHttpOptions.FromConfiguration(builder.Configuration);
        NetRatelMcpHttpOptionsValidator.ThrowIfInvalid(httpOptions);
        if (!httpOptions.RequireHttpsMetadata && !builder.Environment.IsDevelopment())
        {
            throw new InvalidOperationException(
                "NetRatel:Mcp:Http:RequireHttpsMetadata=false is allowed only in the Development environment for isolated disposable test authorities.");
        }
        builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = httpOptions.MaxRequestBodyBytes);

        builder.Services.AddSingleton<IValidateOptions<NetRatelMcpHttpOptions>, NetRatelMcpHttpOptionsValidator>();
        builder.Services.AddOptions<NetRatelMcpHttpOptions>()
            .Configure(options => Copy(httpOptions, options))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        builder.Services.AddSingleton(httpOptions);

        var delegationOptions = McpOperatorDelegationOptions.FromConfiguration(builder.Configuration);
        delegationOptions.EnsureValid();
        if (httpOptions.IsOperatorSurfaceEnabled && !delegationOptions.Enabled)
        {
            throw new InvalidOperationException(
                "The Production MCP host requires NetRatel:Mcp:Delegation:Enabled=true; any host that publishes V2 operator routes requires the same setting.");
        }
        if (httpOptions.LocalCredentialMode && !delegationOptions.Enabled)
        {
            throw new InvalidOperationException(
                "Local HTTP MCP credential mode requires NetRatel:Mcp:Delegation:Enabled=true so the paired API exchange remains authenticated.");
        }

        var targetBinding = NetRatelMcpHttpTargetBinding.Resolve(httpOptions);
        var hostContext = new NetRatelMcpHostContext(
            targetBinding.Target,
            NetRatelMcpTransport.StreamableHttp,
            "NetRatel.Mcp.Http",
            httpOptions.IsOperatorSurfaceEnabled)
        {
            ReleaseIdentity = NetRatelMcpReleaseIdentity.ReadAssemblyMetadata(typeof(NetRatelMcpHttpApplication).Assembly)
        };
        builder.Services.AddNetRatelMcpCore(hostContext);
        builder.Services.AddSingleton(targetBinding);
        builder.Services.AddSingleton(delegationOptions);
        builder.Services.AddSingleton<McpOperatorDelegationTokenService>();
        builder.Services.AddSingleton<IMcpOperatorDelegationContext, McpOperatorDelegationContext>();
        builder.Services.AddSingleton<McpOperatorDelegationPropagation>();
        builder.Services.AddNetRatelMcpOutboundClient(targetBinding.OutboundOptions);
#pragma warning disable EXTEXP0001
        // Long-polling MCP reads are deliberately bounded to 15 seconds. The
        // shared resilience defaults impose a shorter per-attempt timeout, so
        // keep this isolated API client on its explicit 60-second budget.
        builder.Services.AddHttpClient(NetRatelMcpOutboundClient.ApiHttpClientName)
            .RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
        builder.Services.AddSingleton<INetRatelMcpApiClient, NetRatelMcpHttpApiClient>();

        var authorizationServer = $"{httpOptions.Authority.TrimEnd('/')}/";
        var resourceMetadataUri = new Uri(new Uri(httpOptions.PublicResourceUri, UriKind.Absolute), "/.well-known/oauth-protected-resource/mcp");
        var protectedResourceMetadata = new ProtectedResourceMetadata
        {
            Resource = httpOptions.PublicResourceUri.TrimEnd('/'),
            AuthorizationServers = [authorizationServer],
            ScopesSupported = httpOptions.AdvertisedScopes.ToArray(),
            BearerMethodsSupported = ["header"]
        };
        builder.Services.AddSingleton(new NetRatelMcpHttpRuntimeConfiguration(httpOptions, httpOptions.LocalCredentialMode ? null : protectedResourceMetadata));

        builder.Services.AddAuthentication(options =>
            {
                options.DefaultChallengeScheme = httpOptions.LocalCredentialMode ? McpLocalCredentialAuthenticationHandler.SchemeName : McpScheme;
                options.DefaultAuthenticateScheme = httpOptions.LocalCredentialMode ? McpLocalCredentialAuthenticationHandler.SchemeName : McpScheme;
            })
            .AddJwtBearer(JwtScheme, jwtOptions =>
            {
                jwtOptions.Authority = httpOptions.Authority.TrimEnd('/');
                jwtOptions.Audience = httpOptions.Audience.TrimEnd('/');
                jwtOptions.RequireHttpsMetadata = httpOptions.RequireHttpsMetadata;
                jwtOptions.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = httpOptions.Authority.TrimEnd('/'),
                    ValidateAudience = true,
                    ValidAudience = httpOptions.Audience.TrimEnd('/'),
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    NameClaimType = "preferred_username",
                    RoleClaimType = "roles"
                };
            })
            .AddMcp(McpScheme, "NetRatel MCP", options =>
            {
                options.ForwardAuthenticate = JwtScheme;
                options.ResourceMetadataUri = resourceMetadataUri;
                options.ResourceMetadata = protectedResourceMetadata;
            });

        if (httpOptions.LocalCredentialMode)
        {
            builder.Services.AddHttpContextAccessor();
            builder.Services.AddHttpClient(McpLocalCredentialAuthenticationHandler.ApiHttpClientName, client =>
            {
                client.BaseAddress = targetBinding.Target.ApiBaseUri;
                client.Timeout = TimeSpan.FromSeconds(15);
            });
            builder.Services.AddSingleton<McpLocalCredentialPairingService>();
            builder.Services.AddAuthentication().AddScheme<AuthenticationSchemeOptions, McpLocalCredentialAuthenticationHandler>(
                McpLocalCredentialAuthenticationHandler.SchemeName, _ => { });
        }

        builder.Services.AddSingleton<IAuthorizationHandler, RequiredMcpClaimsHandler>();
        builder.Services.AddAuthorization(options => options.AddPolicy(PolicyName, policy =>
        {
            policy.AddAuthenticationSchemes(httpOptions.LocalCredentialMode ? McpLocalCredentialAuthenticationHandler.SchemeName : McpScheme);
            policy.RequireAuthenticatedUser();
            if (!httpOptions.LocalCredentialMode)
                policy.Requirements.Add(new RequiredMcpClaimsRequirement(
                    httpOptions.RequiredScopes.ToHashSet(StringComparer.Ordinal),
                    httpOptions.RequiredGroups.ToHashSet(StringComparer.Ordinal)));
        }));
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(RateLimitPolicy, context => RateLimitPartition.GetConcurrencyLimiter(
                GetCallerPartition(context, httpOptions.LocalCredentialMode),
                _ => new ConcurrencyLimiterOptions { PermitLimit = 4, QueueLimit = 0 }));
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                context.GetEndpoint()?.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName == RateLimitPolicy
                    ? RateLimitPartition.GetConcurrencyLimiter(RateLimitPolicy,
                        _ => new ConcurrencyLimiterOptions { PermitLimit = 32, QueueLimit = 0 })
                    : RateLimitPartition.GetNoLimiter("other"));
        });
        builder.Services.AddSingleton<McpToolInvocationAudit>();
        builder.Services.AddSingleton<McpOperationScopeAuthorization>();
        var httpTools = NetRatelMcpToolDefinitions.CreateForHttp(hostContext);
        builder.Services.AddSingleton(new NetRatelMcpInputValidator(httpTools));
        builder.Services.AddMcpServer(options => options.ServerInfo = new Implementation
            {
                Name = hostContext.ServerName,
                Version = hostContext.ReleaseIdentity?.ProductVersion ?? "unknown"
            })
            .WithHttpTransport(options => options.Stateless = true)
            .WithTools(httpTools)
            .WithResources<NetRatelMcpCatalogResources>()
            .WithPrompts<NetRatelPrompts>()
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => (context, cancellationToken) =>
            {
                var services = context.Services ?? throw new InvalidOperationException("MCP request context does not have a service provider.");
                var operationAuthorization = services.GetRequiredService<McpOperationScopeAuthorization>();
                return services.GetRequiredService<McpToolInvocationAudit>().InvokeAsync(
                    async (nextContext, nextCancellationToken) =>
                    {
                        var inputFailure = services.GetRequiredService<NetRatelMcpInputValidator>()
                            .Validate(nextContext.Params.Name, nextContext.Params.Arguments);
                        if (inputFailure is not null)
                            return ToolFailure(inputFailure);
                        var tool = nextContext.Params.Name;
                        var arguments = nextContext.Params.Arguments;
                        operationAuthorization.EnsureAuthorized(nextContext.User, tool, arguments);
                        var propagation = services.GetRequiredService<McpOperatorDelegationPropagation>();
                        string? assertion;
                        try
                        {
                            assertion = await propagation
                                .CreateAssertionAsync(nextContext.User, tool, arguments, nextCancellationToken)
                                .ConfigureAwait(false);
                        }
                        catch (McpLocalCredentialExchangeException exception)
                        {
                            var operation = ReadOperation(arguments);
                            var failure = exception.Failure;
                            var safe = McpDelegationFailure.ForCode(failure.Code);
                            var response = new NetRatelToolResponse(false, "failed", "Local HTTP MCP delegation was not admitted.",
                                JsonSerializer.SerializeToNode(new
                                {
                                    requiredPermission = McpLocalOperationAuthorizationCatalog.RequiredPermission(tool, operation),
                                    additionalPermissions = McpLocalOperationAuthorizationCatalog.AdditionalPermissions(tool, operation),
                                    retryAfterSeconds = failure.RetryAfterSeconds
                                }), Error: new NetRatelToolError(failure.Code, safe?.Retryable ?? false, (int)failure.StatusCode))
                                .WithFailureContext(tool, operation, correlationId: failure.CorrelationId);
                            return ToolFailure(response);
                        }
                        catch (InvalidOperationException exception)
                        {
                            var operation = ReadOperation(arguments);
                            var correlationId = Activity.Current?.TraceId.ToString() ?? Guid.NewGuid().ToString("N");
                            services.GetRequiredService<ILogger<McpOperatorDelegationPropagation>>().LogWarning(
                                "MCP delegation preparation failed for {Tool}/{Operation}. FailureType={FailureType} TraceId={TraceId}",
                                tool, operation, exception.GetType().Name, correlationId);
                            return ToolFailure(new NetRatelToolResponse(false, "failed", "The HTTP MCP host could not prepare a signed delegation. The operation was not dispatched.",
                                Error: new NetRatelToolError("delegated_identity_invalid", false))
                                .WithFailureContext(tool, operation, correlationId: correlationId));
                        }
                        using (propagation.Begin(assertion))
                            return await next(nextContext, nextCancellationToken).ConfigureAwait(false);
                    },
                    context,
                    cancellationToken);
            }).AddGetPromptFilter(next => (context, cancellationToken) =>
            {
                McpPromptArgumentValidation.Validate(context.Params);
                return next(context, cancellationToken);
            }))
            .AddAuthorizationFilters();
    }

    private static string ReadOperation(IDictionary<string, JsonElement>? arguments) =>
        arguments is not null && arguments.TryGetValue("operation", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()! : "not_available";

    private static CallToolResult ToolFailure(NetRatelToolResponse response)
    {
        var payload = JsonSerializer.SerializeToElement(response, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        return new CallToolResult
        {
            IsError = true,
            StructuredContent = payload,
            Content = [new TextContentBlock { Text = payload.GetRawText() }]
        };
    }

    public static void ConfigurePipeline(WebApplication app)
    {
        var runtime = app.Services.GetRequiredService<NetRatelMcpHttpRuntimeConfiguration>();
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/mcp") && context.Request.Headers.Origin is { Count: > 0 } origin &&
                !runtime.Options.AllowedOrigins.Contains(origin.ToString(), StringComparer.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            await next(context);
        });
        if (runtime.Options.LocalCredentialMode)
            app.Use((context, next) => McpLocalCredentialExchangeFailureResponses.InvokeAsync(context, next));
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions { Predicate = check => check.Tags.Contains("live") });
        app.MapHealthChecks("/health/ready");
        if (runtime.ProtectedResourceMetadata is not null)
            app.MapGet("/.well-known/oauth-protected-resource/mcp", () => Results.Json(runtime.ProtectedResourceMetadata)).AllowAnonymous();
        app.MapMcpReviewedSetup(runtime.Options.LocalCredentialMode);
        app.MapMcp("/mcp").RequireAuthorization(PolicyName).RequireRateLimiting(RateLimitPolicy);
    }

    private static (string Kind, string Issuer, string Id) GetCallerPartition(HttpContext context, bool localCredentialMode)
    {
        if (localCredentialMode && context.User.FindFirstValue("netratel_integration_credential_id") is { Length: > 0 } credential)
            return ("credential", "", credential);

        var subject = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        var issuer = context.User.FindFirstValue("iss");
        if (!string.IsNullOrEmpty(subject) && !string.IsNullOrEmpty(issuer))
            return ("subject", issuer, subject);

        return ("network", "", context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown");
    }

    private static void Copy(NetRatelMcpHttpOptions source, NetRatelMcpHttpOptions destination)
    {
        destination.Instance = source.Instance;
        destination.OperatorSurfaceEnabled = source.OperatorSurfaceEnabled;
        destination.ConfigurationPath = source.ConfigurationPath;
        destination.DevApiBaseUrl = source.DevApiBaseUrl;
        destination.ProdApiBaseUrl = source.ProdApiBaseUrl;
        destination.PublicResourceUri = source.PublicResourceUri;
        destination.LocalCredentialMode = source.LocalCredentialMode;
        destination.Authority = source.Authority;
        destination.RequireHttpsMetadata = source.RequireHttpsMetadata;
        destination.Audience = source.Audience;
        destination.RequiredGroups = source.RequiredGroups;
        destination.RequiredScopes = source.RequiredScopes;
        destination.DevelopmentWriteScope = source.DevelopmentWriteScope;
        destination.DevelopmentOnboardingScope = source.DevelopmentOnboardingScope;
        destination.ReadScope = source.ReadScope;
        destination.ObserveScope = source.ObserveScope;
        destination.FilesScope = source.FilesScope;
        destination.ExecuteScope = source.ExecuteScope;
        destination.AdminScope = source.AdminScope;
        destination.CuaViewScope = source.CuaViewScope;
        destination.CuaControlScope = source.CuaControlScope;
        destination.AllowedOrigins = source.AllowedOrigins;
        destination.MaxRequestBodyBytes = source.MaxRequestBodyBytes;
    }
}

public sealed record NetRatelMcpHttpRuntimeConfiguration(
    NetRatelMcpHttpOptions Options,
    ProtectedResourceMetadata? ProtectedResourceMetadata);
