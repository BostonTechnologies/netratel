using NetRatel.API.Services.Monitoring;
using NetRatel.Application.Monitoring;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Grpc.AspNetCore.Server;
using NetRatel.API.Realtime;
using NetRatel.API.Realtime.Operations;
using NetRatel.API.Services;
using NetRatel.API.Services.Jobs;
using NetRatel.API.Services.Flows;
using NetRatel.Application.Scripts;
using NetRatel.Application.Jobs;
using NetRatel.Application.Flows;
using NetRatel.API.Services.Terminal;
using NetRatel.API.Services.RemoteSupport;
using NetRatel.Akka.Configuration;
using NetRatel.Akka.Hosting;
using NetRatel.Akka.Observability;
using NetRatel.Application.Commands;
using NetRatel.Application.Presence;
using NetRatel.Application.RemoteSupport;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Application.Services;
using NetRatel.Shared.Contracts.ComputerUse;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Gateway;

public static class NetRatelAkkaRuntimeRegistration
{
    public static IServiceCollection AddNetRatelAkkaRuntime(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<NetRatelAkkaOptions>()
            .Bind(configuration.GetSection(NetRatelAkkaOptions.SectionName))
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<
            IValidateOptions<NetRatelAkkaOptions>,
            NetRatelAkkaOptionsValidator>());
        services.TryAddSingleton(serviceProvider =>
            serviceProvider.GetRequiredService<IOptions<NetRatelAkkaOptions>>().Value);

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(serviceProvider =>
        {
            var options = serviceProvider.GetRequiredService<NetRatelAkkaOptions>();
            return new OwnershipPolicy(TimeSpan.FromSeconds(options.GatewayAdmissionTimeoutSeconds),
                options.HeartbeatTimeout, options.AskTimeout).Validate();
        });
        services.AddNetRatelClientServicesPersistence();
        services.AddOptions<RemoteSupportV3Policy>()
            .Bind(configuration.GetSection(RemoteSupportV3Policy.SectionName))
            .Validate(policy => policy.IsValid, "Remote Support V3 deadlines are outside the supported bounds.")
            .ValidateOnStart();
        services.TryAddSingleton<RemoteSupportV3Admission>();
        services.TryAddSingleton<RemoteSupportV3Runtime>();
        services.TryAddSingleton<RemoteSupportV3Relay>();
        services.TryAddSingleton<RemoteSupportV3ControlRelay>();
        services.AddNetRatelAkkaActors(
            configuration[$"{NetRatelAkkaOptions.SectionName}:ActorSystemName"] ?? "NetRatel");
        services.AddGrpc();
        services.AddOptions<GrpcServiceOptions<AgentRemoteSupportV3ControlGatewayService>>().Configure(grpc =>
        {
            grpc.MaxReceiveMessageSize = RemoteSupportV3Protocol.MaximumControlBytes;
            grpc.MaxSendMessageSize = RemoteSupportV3Protocol.MaximumControlBytes;
        });
        services.AddOptions<GrpcServiceOptions<AgentRemoteSupportV3MediaGatewayService>>().Configure(grpc =>
        {
            grpc.MaxReceiveMessageSize = RemoteSupportV3Protocol.MaximumMediaMessageBytes;
            grpc.MaxSendMessageSize = 1024;
        });
        services.AddOptions<GrpcServiceOptions<AgentRemoteSupportV3InputGatewayService>>().Configure(grpc =>
        {
            grpc.MaxReceiveMessageSize = 1024;
            grpc.MaxSendMessageSize = 1024;
        });
        // CUA screenshots are bounded transient replies on the control stream.
        // Preserve the smaller global limits for presence and other RPCs.
        services.AddOptions<GrpcServiceOptions<AgentControlGatewayService>>().Configure(grpc =>
        {
            grpc.MaxReceiveMessageSize = ComputerUseContract.MaximumResponseBytes + 4096;
            grpc.MaxSendMessageSize = ComputerUseContract.MaximumRequestBytes + 4096;
        });
        services.AddOptions<GrpcServiceOptions>()
            .Configure<NetRatelAkkaOptions>((grpc, options) =>
        {
            grpc.EnableDetailedErrors = false;
            grpc.MaxReceiveMessageSize = options.MaxInboundMessageBytes;
            grpc.MaxSendMessageSize = options.MaxOutboundMessageBytes;
        });

        services.Configure<TelemetryInteractiveOptions>(
            configuration.GetSection(TelemetryInteractiveOptions.SectionName));
        services.TryAddSingleton<TelemetryInteractiveDemandRegistry>();
        services.TryAddSingleton<ITelemetryInteractiveDemandRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<TelemetryInteractiveDemandRegistry>());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, TelemetryInteractiveDemandHostedService>());
        services.TryAddSingleton<GatewayTelemetryLiveRegistry>();
        services.TryAddSingleton<IGatewayTelemetryLiveRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<GatewayTelemetryLiveRegistry>());
        services.TryAddSingleton<AgentTelemetryGatewaySessionRegistry>();
        services.TryAddSingleton<IAgentTelemetryGatewaySessionRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<AgentTelemetryGatewaySessionRegistry>());
        services.TryAddSingleton<IClientServiceWatchPolicySource, EmptyClientServiceWatchPolicySource>();
        services.TryAddSingleton<ClientServicesCoordinator>();
        services.TryAddScoped<ClientServiceControlService>();
        services.TryAddScoped<ClientOffboardingService>();
        services.TryAddSingleton<IMonitoringClientDirectory, MonitoringClientDirectory>();
        services.TryAddSingleton<IMonitoringPublishedFlowProvider, UnavailableMonitoringPublishedFlowProvider>();
        services.TryAddScoped<IMonitoringResourceAuthorizer, MonitoringResourceAuthorizer>();
        services.TryAddScoped<IMonitoringTenantCatalog, MonitoringTenantCatalog>();
        services.TryAddScoped<MonitoringApiService>();
        services.TryAddScoped<NetRatel.API.Services.Dashboard.OperationsDashboardService>();
        services.TryAddScoped<NetRatel.API.Services.Dashboard.OperationsRecentJobsService>();
        services.Replace(ServiceDescriptor.Singleton<IClientServiceWatchPolicySource, MonitoringServiceWatchPolicySource>());
        services.TryAddSingleton<MonitoringWatchPolicyReconciler>();
        services.AddSingleton<IHostedService>(provider => provider.GetRequiredService<MonitoringWatchPolicyReconciler>());


        services.TryAddSingleton<AgentControlSessionRegistry>();
        services.TryAddSingleton<IAgentControlSessionRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<AgentControlSessionRegistry>());
        services.TryAddSingleton<AgentFileGatewaySessionRegistry>();
        services.TryAddSingleton<IAgentFileGatewaySessionRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<AgentFileGatewaySessionRegistry>());
        services.TryAddSingleton<AgentLogGatewaySessionRegistry>();
        services.TryAddSingleton<IAgentLogGatewaySessionRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<AgentLogGatewaySessionRegistry>());
        services.TryAddSingleton<IAgentLogGatewayQueryDispatcher, AgentLogGatewayQueryDispatcher>();

        services.TryAddSingleton<AgentCommandGatewaySessionRegistry>();
        services.TryAddSingleton<IAgentCommandGatewaySessionRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<AgentCommandGatewaySessionRegistry>());
        services.TryAddSingleton<IAgentCommandAuthorityDispatcher, AgentCommandAuthorityDispatcher>();
        services.TryAddScoped<IAkkaJobAuthorityService, AkkaJobAuthorityService>();
        services.AddHttpContextAccessor();
        services.AddOptions<JobAggregateOptions>().Bind(configuration.GetSection(JobAggregateOptions.SectionName))
            .Validate(value => value.MaximumActiveNodes is >= 1 and <= 100, "Aggregate node capacity must be between 1 and 100.")
            .ValidateOnStart();
        services.TryAddScoped<JobAggregateOrchestrator>();
        services.TryAddScoped<JobShellCompatibility>();
        services.TryAddScoped<IJobShellCompatibility>(provider => provider.GetRequiredService<JobShellCompatibility>());
        services.TryAddScoped<JobProviderExecutionInputs>();
        services.TryAddScoped<NetRatel.API.Services.Secrets.ExecutionAccountService>();
        services.TryAddScoped<HaGroupWorkerSelector>();
        services.TryAddScoped<IJobAggregatePump>(provider => provider.GetRequiredService<JobAggregateOrchestrator>());
        services.AddHostedService<JobAggregateRecoveryWorker>();
        services.AddOptions<JobScheduleSettings>().Bind(configuration.GetSection(JobScheduleSettings.SectionName))
            .Validate(value => value.IsValid(), "Scheduler settings must be within their bounds and polling and leases must fit inside the admission window and cadence.")
            .ValidateOnStart();
        services.TryAddSingleton<JobScheduleCron>();
        services.TryAddScoped<JobScheduleClock>();
        services.TryAddScoped<JobScheduleConfiguration>();
        services.TryAddScoped<JobScheduleMcpPolicy>();
        services.TryAddScoped<JobScheduleStore>();
        services.TryAddScoped<JobScheduleDispatcher>();
        services.AddHostedService<JobScheduleWorker>();
        services.TryAddScoped<IKeyedScriptExecutionService, KeyedScriptExecutionService>();
        services.TryAddScoped<IFlowExecutionActionDispatcher, FlowExecutionActionDispatcher>();
        services.TryAddSingleton<AgentJobGatewaySessionRegistry>();
        services.TryAddSingleton<IAgentJobGatewaySessionRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<AgentJobGatewaySessionRegistry>());

        services.TryAddSingleton<RemoteSupportV2PreparationRegistry>();
        services.TryAddSingleton<IRemoteSupportV2PreparationRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<RemoteSupportV2PreparationRegistry>());
        services.TryAddSingleton<RemoteSupportV2AgentEdgeRegistry>();
        services.TryAddSingleton<IRemoteSupportV2AgentEdgeRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<RemoteSupportV2AgentEdgeRegistry>());

        services.TryAddSingleton<TerminalTimingRecorder>();
        services.TryAddSingleton<AgentTerminalSessionRegistry>();
        services.TryAddSingleton<IAgentTerminalSessionRegistry>(serviceProvider =>
            serviceProvider.GetRequiredService<AgentTerminalSessionRegistry>());
        services.TryAddSingleton<GatewayTerminalBrowserAttachmentLeaseRegistry>();
        services.AddHostedService<GatewayTerminalBrowserAttachmentExpiryService>();
        services.AddHostedService<ProductionMcpTerminalExpiryService>();

        services.TryAddScoped<IOperationsLogTenantAuthorizer, OperationsLogTenantAccessAuthorizer>();
        services.TryAddSingleton<OperationsLogSubscriptionRegistry>();
        services.AddSignalR(signalR =>
        {
            signalR.EnableDetailedErrors = false;
            signalR.MaximumReceiveMessageSize = 8 * 1024;
            signalR.StreamBufferCapacity = 4;
            signalR.MaximumParallelInvocationsPerClient = 1;
        });
        services.TryAddScoped<IRealtimeTenantAuthorizer, RealtimeTenantAccessAuthorizer>();
        services.TryAddSingleton<RealtimeSubscriptionRegistry>();
        services.TryAddSingleton<RealtimeFanoutBridge>();
        services.TryAddSingleton<IRealtimeFanoutSink>(serviceProvider =>
            serviceProvider.GetRequiredService<RealtimeFanoutBridge>());
        services.TryAddSingleton<IRealtimeFanoutSnapshotSource>(serviceProvider =>
            serviceProvider.GetRequiredService<RealtimeFanoutBridge>());
        services.AddSingleton<IHostedService>(serviceProvider =>
            serviceProvider.GetRequiredService<RealtimeFanoutBridge>());
        services.TryAddSingleton<OperationsLogFanoutBridge>();
        services.AddSingleton<IHostedService>(serviceProvider =>
            serviceProvider.GetRequiredService<OperationsLogFanoutBridge>());

        services.AddHealthChecks()
            .AddCheck<AgentGatewayHealthCheck>("akka-presence", tags: ["ready", "akka"])
            .AddCheck<OidcSigningKeyHealthCheck>("agent-auth-signing", tags: ["ready", "auth"])
            .AddCheck<TelemetryRuntimeHealthCheck>("akka-telemetry", tags: ["ready", "akka"])
            .AddCheck<CommandRuntimeHealthCheck>("akka-command", tags: ["ready", "akka"])
            .AddCheck<CommandLifecyclePersistenceHealthCheck>("akka-command-persistence", tags: ["ready", "akka", "persistence"])
            .AddCheck<JobRuntimeHealthCheck>("akka-job", tags: ["ready", "akka", "persistence"])
            .AddCheck<SignalRFanoutHealthCheck>("akka-signalr", tags: ["ready", "akka"]);

        return services;
    }

    public static IEndpointRouteBuilder MapAgentGatewayEndpoints(this IEndpointRouteBuilder endpoints)
    {
        ArgumentNullException.ThrowIfNull(endpoints);

        endpoints.MapGrpcService<AgentGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentTelemetryGatewayV2Service>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentSensorGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentCommandGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentJobGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentControlGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentFileGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentLogGatewayService>().RequireAuthorization("AgentGatewayAccess");
        // The service carries the existing V2 lifecycle, preparation, and edge
        // RPCs together with compatible protocol frames used by existing agents.
        endpoints.MapGrpcService<AgentRemoteSupportGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentRemoteSupportPreparationGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentRemoteSupportV3ControlGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentRemoteSupportV3MediaGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentRemoteSupportV3InputGatewayService>().RequireAuthorization("AgentGatewayAccess");
        endpoints.MapGrpcService<AgentTerminalGatewayService>().RequireAuthorization("AgentGatewayAccess");

        return endpoints;
    }
}

internal sealed class TelemetryInteractiveDemandHostedService(
    TelemetryInteractiveDemandRegistry registry) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) => registry.StartAsync(cancellationToken);
    public Task StopAsync(CancellationToken cancellationToken) => registry.StopAsync(cancellationToken);
}
