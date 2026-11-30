using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using NetRatel.Shared.Service.Logging;
using Serilog.Events;
using Microsoft.Extensions.ServiceDiscovery;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using Serilog;
using Serilog.Enrichers.Span;
using Serilog.Formatting.Compact;

namespace Microsoft.Extensions.Hosting;

// Adds common .NET Aspire services: service discovery, resilience, health checks, and OpenTelemetry.
// This project should be referenced by each service project in your solution.
// To learn more about using this project, see https://aka.ms/dotnet/aspire/service-defaults
public static class Extensions
{
    private const string HealthEndpointPath = "/health";
    private const string AlivenessEndpointPath = "/alive";
    private const string NetRatelMeterName = "NetRatel";
    private const string NetRatelActivitySourceName = "NetRatel";
    private const string NetRatelAkkaMeterName = "NetRatel.Akka";
    private const string NetRatelAkkaActivitySourceName = "NetRatel.Akka";
    private const string NetRatelFileBrowserMeterName = "NetRatel.FileBrowser";

    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.ConfigureOpenTelemetry();

        builder.AddDefaultHealthChecks();

        builder.Services.AddServiceDiscovery();

        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            // Turn on resilience by default
            http.AddStandardResilienceHandler();

            // Turn on service discovery by default
            http.AddServiceDiscovery();
        });

        // Uncomment the following to restrict the allowed schemes for service discovery.
        // builder.Services.Configure<ServiceDiscoveryOptions>(options =>
        // {
        //     options.AllowedSchemes = ["https"];
        // });

        return builder;
    }

    /// <summary>Also used by the API's restricted bootstrap host, before operational services exist.</summary>
    public static TBuilder AddNetRatelDiagnosticLogging<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        if (builder.Services.Any(descriptor => descriptor.ServiceType == typeof(DiagnosticLoggingRegistration))) return builder;
        _ = NetRatelLoggingOptions.Load(builder.Configuration);
        builder.Services.AddSingleton<DiagnosticLoggingRegistration>();
        builder.Services.AddOptions<NetRatelLoggingOptions>()
            .Bind(builder.Configuration.GetSection(NetRatelLoggingOptions.SectionName))
            .Validate(value => value.IsValid(), "Invalid NetRatel:Logging diagnostic thresholds.")
            .ValidateOnStart();
        var serviceAttributes = ResolveServiceAttributes(builder);
        // Serilog owns the console sink. Keep forwarding to OTEL and product
        // consumers, but remove the default console provider that would print
        // each forwarded event a second time. Do not ClearProviders().
        foreach (var descriptor in builder.Services.Where(descriptor =>
                     descriptor.ServiceType == typeof(ILoggerProvider) && descriptor.ImplementationType == typeof(ConsoleLoggerProvider)).ToArray())
            builder.Services.Remove(descriptor);
        builder.Services.AddSerilog((services, loggerConfiguration) =>
        {
            var options = services.GetRequiredService<IOptions<NetRatelLoggingOptions>>().Value;
            loggerConfiguration
                .MinimumLevel.Is(ToSerilog(options.MinimumLevel))
                .Filter.ByIncludingOnly(log => options.IsEnabled(
                    log.Properties.TryGetValue("SourceContext", out var source) && source is ScalarValue { Value: string category } ? category : null,
                    ToMicrosoft(log.Level)))
                .Enrich.FromLogContext()
                .Enrich.WithMachineName()
                .Enrich.WithEnvironmentName()
                .Enrich.WithThreadId()
                .Enrich.WithSpan()
                .Enrich.WithProperty("service.name", serviceAttributes.ServiceName)
                .Enrich.WithProperty("service.version", serviceAttributes.ServiceVersion)
                .Enrich.WithProperty("service.namespace", serviceAttributes.ServiceNamespace)
                .Enrich.WithProperty("deployment.environment", serviceAttributes.DeploymentEnvironment)
                .Enrich.WithProperty("host.name", serviceAttributes.HostName)
                .Enrich.WithProperty("client", serviceAttributes.ClientName)
                .WriteTo.Console(new CompactJsonFormatter());
            foreach (var (category, level) in options.Overrides)
                loggerConfiguration.MinimumLevel.Override(category, ToSerilog(level));
        }, writeToProviders: true);

        return builder;
    }

    private sealed class DiagnosticLoggingRegistration;

    private static LogEventLevel ToSerilog(LogLevel level) => level switch
    {
        LogLevel.Trace => LogEventLevel.Verbose,
        LogLevel.Debug => LogEventLevel.Debug,
        LogLevel.Information => LogEventLevel.Information,
        LogLevel.Warning => LogEventLevel.Warning,
        LogLevel.Error => LogEventLevel.Error,
        _ => LogEventLevel.Fatal
    };

    private static LogLevel ToMicrosoft(LogEventLevel level) => level switch
    {
        LogEventLevel.Verbose => LogLevel.Trace,
        LogEventLevel.Debug => LogLevel.Debug,
        LogEventLevel.Information => LogLevel.Information,
        LogEventLevel.Warning => LogLevel.Warning,
        LogEventLevel.Error => LogLevel.Error,
        _ => LogLevel.Critical
    };

    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        var serviceAttributes = ResolveServiceAttributes(builder);
        var resourceBuilder = CreateResourceBuilder(serviceAttributes);

        builder.AddNetRatelDiagnosticLogging();

        var useOtlpExporter = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            logging.ParseStateValues = true;
            logging.SetResourceBuilder(resourceBuilder);

            if (useOtlpExporter)
            {
                logging.AddOtlpExporter();
            }
        });

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource =>
            {
                resource
                    .AddService(
                        serviceName: serviceAttributes.ServiceName,
                        serviceVersion: serviceAttributes.ServiceVersion,
                        serviceInstanceId: serviceAttributes.HostName)
                    .AddAttributes(serviceAttributes.AsResourceAttributes());
            })
            .WithMetrics(metrics =>
            {
                metrics.AddMeter(NetRatelMeterName).AddMeter("NetRatel.Chat")
                    .AddMeter("NetRatel.Sensors")
                    .AddMeter(NetRatelAkkaMeterName)
                    .AddMeter(NetRatelFileBrowserMeterName)
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation()
                    .AddRuntimeInstrumentation();

                if (useOtlpExporter)
                {
                    metrics.AddOtlpExporter();
                }
            })
            .WithTracing(tracing =>
            {
                tracing.AddSource(builder.Environment.ApplicationName)
                    .AddSource(NetRatelActivitySourceName)
                    .AddSource(NetRatelAkkaActivitySourceName)
                    .AddAspNetCoreInstrumentation(tracing =>
                        tracing.Filter = context =>
                            !context.Request.Path.StartsWithSegments(HealthEndpointPath)
                            && !context.Request.Path.StartsWithSegments(AlivenessEndpointPath)
                            // Install URLs carry a bearer capability in the path. Do not
                            // export that path as a server span from either Web or API.
                            && !context.Request.Path.StartsWithSegments("/clients/install")
                    )
                    // Uncomment the following line to enable gRPC instrumentation (requires the OpenTelemetry.Instrumentation.GrpcNetClient package)
                    //.AddGrpcClientInstrumentation()
                    .AddHttpClientInstrumentation(options => options.FilterHttpRequestMessage = request =>
                        request.RequestUri is null ||
                        !request.RequestUri.AbsolutePath.StartsWith("/clients/install/", StringComparison.OrdinalIgnoreCase));

                if (useOtlpExporter)
                {
                    tracing.AddOtlpExporter();
                }
            });

        return builder;
    }

    public static NetRatelServiceAttributes ResolveServiceAttributes<TBuilder>(TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        var resourceAttributes = ParseResourceAttributes(builder.Configuration["OTEL_RESOURCE_ATTRIBUTES"]);
        var serviceName = FirstNonEmpty(
            builder.Configuration["OTEL_SERVICE_NAME"],
            builder.Configuration["Observability:ServiceName"],
            builder.Environment.ApplicationName);
        var serviceVersion = FirstNonEmpty(
            builder.Configuration["OTEL_SERVICE_VERSION"],
            typeof(Extensions).Assembly.GetName().Version?.ToString(),
            "1.0.0");
        var serviceNamespace = FirstNonEmpty(
            GetResourceAttribute(resourceAttributes, "service.namespace"),
            builder.Configuration["Observability:ServiceNamespace"],
            "netratel");
        var deploymentEnvironment = FirstNonEmpty(
            GetResourceAttribute(resourceAttributes, "deployment.environment"),
            builder.Environment.EnvironmentName,
            Environments.Production);
        var hostName = FirstNonEmpty(
            GetResourceAttribute(resourceAttributes, "host.name"),
            Environment.MachineName,
            "unknown-host");
        var clientName = FirstNonEmpty(
            GetResourceAttribute(resourceAttributes, "client.name"),
            builder.Configuration["Observability:ClientName"],
            "netratel");

        return new NetRatelServiceAttributes(
            serviceName,
            serviceVersion,
            serviceNamespace,
            deploymentEnvironment,
            hostName,
            clientName);
    }

    private static ResourceBuilder CreateResourceBuilder(NetRatelServiceAttributes serviceAttributes)
        => ResourceBuilder.CreateDefault()
            .AddService(
                serviceName: serviceAttributes.ServiceName,
                serviceVersion: serviceAttributes.ServiceVersion,
                serviceInstanceId: serviceAttributes.HostName)
            .AddAttributes(serviceAttributes.AsResourceAttributes());

    private static IReadOnlyDictionary<string, string> ParseResourceAttributes(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return new Dictionary<string, string>();

        return value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(part => part.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(parts => parts.Length == 2 && !string.IsNullOrWhiteSpace(parts[0]))
            .GroupBy(parts => parts[0], StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Last()[1], StringComparer.OrdinalIgnoreCase);
    }

    private static string GetResourceAttribute(IReadOnlyDictionary<string, string> attributes, string key)
        => attributes.TryGetValue(key, out var value) ? value : string.Empty;

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? string.Empty;

    public static TBuilder AddDefaultHealthChecks<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        builder.Services.AddHealthChecks()
            // Add a default liveness check to ensure app is responsive
            .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

        return builder;
    }

    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        // Adding health checks endpoints to applications in non-development environments has security implications.
        // See https://aka.ms/dotnet/aspire/healthchecks for details before enabling these endpoints in non-development environments.
        if (app.Environment.IsDevelopment())
        {
            // All health checks must pass for app to be considered ready to accept traffic after starting
            app.MapHealthChecks(HealthEndpointPath);

            // Only health checks tagged with the "live" tag must pass for app to be considered alive
            app.MapHealthChecks(AlivenessEndpointPath, new HealthCheckOptions
            {
                Predicate = r => r.Tags.Contains("live")
            });
        }

        return app;
    }
}

public sealed record NetRatelServiceAttributes(
    string ServiceName,
    string ServiceVersion,
    string ServiceNamespace,
    string DeploymentEnvironment,
    string HostName,
    string ClientName)
{
    public IReadOnlyList<KeyValuePair<string, object>> AsResourceAttributes()
        =>
        [
            new("service.namespace", ServiceNamespace),
            new("deployment.environment", DeploymentEnvironment),
            new("host.name", HostName),
            new("client.name", ClientName)
        ];
}
