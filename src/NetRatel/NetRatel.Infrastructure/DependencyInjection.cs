using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NetRatel.Application.Events;
using NetRatel.Application.Abstractions;
using NetRatel.Application.Agents;
using NetRatel.Application.Artifacts;
using NetRatel.Application.Notifications;
using NetRatel.Application.Operations;
using NetRatel.Application.Jobs;
using NetRatel.Application.Requests;
using NetRatel.Application.Secrets;
using NetRatel.Application.Scripts;
using NetRatel.Application.Tenants;
using NetRatel.Infrastructure.Events;
using NetRatel.Infrastructure.Identity;
using NetRatel.Infrastructure.Identity.Authorization;
using NetRatel.Infrastructure.Identity.Branding;
using NetRatel.Infrastructure.Artifacts;
using NetRatel.Infrastructure.Notifications;
using NetRatel.Infrastructure.Persistence;
using NetRatel.Infrastructure.Flows;
using NetRatel.Infrastructure.Requests;
using NetRatel.Infrastructure.Services;
using NetRatel.Infrastructure.Secrets;
using NetRatel.Infrastructure.RatelDesk;
using NetRatel.Shared.Operations;
using Npgsql;

namespace NetRatel.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddNetRatelInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        var database = NetRatelDatabaseConfigurationResolver.Resolve(configuration);

        services.AddLogging();
        services.AddSingleton(database);
        services.AddSingleton<DatabaseAvailabilityLoggerFactory>();
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(database.ConnectionString)
        {
            Name = "netratel.application"
        }.Build());
        services.AddScoped<DomainEventsToOutboxInterceptor>();
        services.AddScoped<DatabaseCommandMetricsInterceptor>();
        services.AddSingleton<DatabaseCheckoutMetricsInterceptor>();
        services.AddDbContext<OrchestratorDbContext>((sp, options) =>
        {
            options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>());
            options.UseLoggerFactory(sp.GetRequiredService<DatabaseAvailabilityLoggerFactory>());
            options.AddInterceptors(
                sp.GetRequiredService<DomainEventsToOutboxInterceptor>(),
                sp.GetRequiredService<DatabaseCommandMetricsInterceptor>(),
                sp.GetRequiredService<DatabaseCheckoutMetricsInterceptor>());
        });
        services.AddDbContext<NetRatelIdentityDbContext>((sp, options) => options
            .UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>())
            .UseLoggerFactory(sp.GetRequiredService<DatabaseAvailabilityLoggerFactory>())
            .AddInterceptors(sp.GetRequiredService<DatabaseCommandMetricsInterceptor>(),
                sp.GetRequiredService<DatabaseCheckoutMetricsInterceptor>()));
        services.AddScoped<IApplicationPrincipalResolver, ApplicationPrincipalResolver>();
        services.AddScoped<IEffectiveAccessService, EffectiveAccessService>();
        services.AddScoped<IIntegrationCredentialService, IntegrationCredentialService>();
        services.AddScoped<IntegrationCredentialLifecycle>();
        services.AddScoped<IIntegrationCredentialGrantValidator, IntegrationCredentialGrantValidator>();
        services.AddScoped<IntegrationPairingService>();
        services.AddScoped<IntegrationAllAccessReconciliation>();
        services.AddScoped<HttpHostSetupService>();
        services.AddScoped<IIntegrationCredentialCurrentVerifier, IntegrationCredentialService>();
        services.AddScoped<IMcpOperationObjectTargetResolver, McpOperationObjectTargetResolver>();
        services.AddScoped<IDeploymentBrandingService, DeploymentBrandingService>();
        services.AddNetRatelCommandPersistence();
        services.AddNetRatelJobObservationPersistence();
        services.AddNetRatelClientServicesPersistence();
        services.AddNetRatelMonitoringPersistence();
        services.AddNetRatelFlows();
        services.AddRatelDeskConnector();
        services.AddNetRatelRemoteSupportLifecycle();

        services.AddSingleton<INetRatelNotificationEventBus, NetRatelNotificationEventBus>();
        services.AddSingleton<IRequestEventBus, RequestEventBus>();
        services.AddScoped<IClientDisplayNameResolver, LegacyClientIdentityRedactionResolver>();
        services.AddScoped<NetRatelNotificationDisplaySanitizer>();
        services.AddScoped<NetRatelNotificationAudience>();
        services.AddScoped<INetRatelNotificationService, NetRatelNotificationService>();
        services.AddScoped<IEventRecorder, OutboxEventRecorder>();
        services.AddScoped<IEventPublisher, InternalEventPublisher>();
        services.AddScoped<IExecutionGroupService, ExecutionGroupService>();
        services.AddScoped<IExecutionGroupReferenceProvider, PublishedFlowExecutionGroupReferences>();
        services.AddScoped<IJobNodeDirectory, JobNodeDirectory>();
        services.AddScoped<IJobTargetResolver, JobTargetResolver>();
        services.AddScoped<IJobDefinitionService, JobDefinitionService>();
        services.AddScoped<JobSecretDefaultProtection>();
        services.AddScoped<IJobRunService, JobRunService>();
        services.AddScoped<IExecutionAdmissionStore, ExecutionAdmissionStore>();
        services.AddScoped<IScriptExecutionReplayStore, ScriptExecutionReplayStore>();
        services.AddScoped<NetRatel.Infrastructure.Flows.FlowExecutionAuthority>();
        services.AddScoped<IKeyedExecutionAuthority>(provider => provider.GetRequiredService<NetRatel.Infrastructure.Flows.FlowExecutionAuthority>());
        services.AddScoped<IJobExecutionSnapshotCapture, PinnedJobExecutionSnapshotCapture>();
        services.AddScoped<NetRatel.Application.Flows.IFlowExecutionDefinitionPins, NetRatel.Infrastructure.Flows.FlowExecutionDefinitionPins>();
        services.AddScoped<NetRatel.Application.Flows.IFlowExecutionDefinitionCatalog, NetRatel.Infrastructure.Flows.FlowExecutionDefinitionCatalog>();
        services.AddScoped<IRequestService, RequestService>();
        services.AddScoped<ITenantService, TenantService>();
        services.AddScoped<SecretService>();
        services.AddScoped<ISecretService>(provider => provider.GetRequiredService<SecretService>());
        services.AddSingleton<SecretProviderNetworkPolicy>();
        services.AddSingleton<SecretProviderTokenCache>();
        services.AddHttpClient<SecretProviderHttp>()
            .ConfigurePrimaryHttpMessageHandler(sp => SecretProviderHttp.CreateHandler(sp.GetRequiredService<SecretProviderNetworkPolicy>()))
            .RemoveAllLoggers();
        services.AddScoped<ISecretProvider, LocalSecretProvider>();
        services.AddScoped<ISecretProvider, OpenBaoSecretProvider>();
        services.AddScoped<ISecretProvider, InfisicalSecretProvider>();
        services.AddSingleton<ISecretProvider, AzureKeyVaultSecretProvider>();
        services.AddScoped<ITenantSecretService, TenantSecretService>();
        services.AddScoped<IScriptService, ScriptService>();

        services.AddScoped<IM2MConnectivityService, NetRatel.Infrastructure.SystemPairing.PairingConnectivityService>();
        services.AddScoped<IEnrollmentService, EnrollmentService>();
        services.AddScoped<IEnrollmentCodeIssueService, EnrollmentCodeIssueService>();
        services.AddScoped<IAgentTokenService, AgentTokenService>();
        services.AddScoped<IAgentManagementService, AgentManagementService>();
        services.AddScoped<IPrimaryClientAgentBindingService, PrimaryClientAgentBindingService>();
        services.AddScoped<IDevelopmentOperatorTargetAuthority, DevelopmentOperatorTargetAuthority>();
        services.AddScoped<IMcpOperatorAuthorization, McpOperatorAuthorization>();
        services.AddScoped<IMcpOperatorSearchAuthorization, McpOperatorSearchAuthorization>();
        services.AddScoped<IMcpOperatorRouteAdmission, McpOperatorRouteAdmissionService>();
        services.AddScoped<IMcpOperatorAccessEvaluation, McpOperatorAccessEvaluationService>();
        services.AddScoped<McpOperatorPolicyAdministration>();
        services.AddScoped<IMcpOperatorPolicyAdministration>(serviceProvider => serviceProvider.GetRequiredService<McpOperatorPolicyAdministration>());
        services.AddScoped<IMcpOperatorPolicyRevocation>(serviceProvider => serviceProvider.GetRequiredService<McpOperatorPolicyAdministration>());
        services.AddScoped<IMcpOperatorPolicyDeletion>(serviceProvider => serviceProvider.GetRequiredService<McpOperatorPolicyAdministration>());
        services.AddScoped<IntegrationSetupService>();
        services.AddScoped<IntegrationPolicyConsolidation>();
        services.AddScoped<IMcpOperatorConfirmationService, McpOperatorConfirmationService>();
        services.AddScoped<IMcpOperatorFileArtifactStore, McpOperatorFileArtifactStore>();
        services.AddScoped<IMcpOperatorTerminalSessionRecovery, McpOperatorTerminalSessionRecoveryService>();
        services.AddScoped<IMcpOperatorTerminalSessionStore, McpOperatorTerminalSessionStore>();
        services.AddScoped<IComputerUseSessionStore, ComputerUseSessionStore>();
        services.AddScoped<IMcpOperatorTerminalActionStore, McpOperatorTerminalActionStore>();
        services.AddScoped<IMcpOperatorCommandStore, McpOperatorCommandStore>();
        services.AddScoped<IMcpOperatorScriptStore, McpOperatorScriptStore>();
        services.AddScoped<IMcpOperatorJobStore, McpOperatorJobStore>();
        services.AddScoped<IMcpOperatorTaskStore, McpOperatorTaskStore>();
        services.AddScoped<IMcpOperatorRequestStore, McpOperatorRequestStore>();
        services.AddScoped<AgentNonceReplayService>();
        services.AddScoped<IArtifactZipInjectionService, ZipInjectionService>();
        services.AddScoped<IScriptTemplateService, ScriptTemplateService>();
        services.AddScoped<OidcSigningService>();

        return services;
    }

    public static async Task MigrateNetRatelInfrastructureAsync(this IServiceProvider services, CancellationToken ct = default)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<OrchestratorDbContext>();
        await db.Database.MigrateAsync(ct);

        var identityDb = scope.ServiceProvider.GetRequiredService<NetRatelIdentityDbContext>();
        await identityDb.Database.MigrateAsync(ct);
        await scope.ServiceProvider.GetRequiredService<IEffectiveAccessService>()
            .ReconcileBuiltInRolesAsync(ct);

        await scope.ServiceProvider.GetRequiredService<IntegrationAllAccessReconciliation>().ReconcileAsync(ct);

    }
}
