# Authorization inventory

The API enforces permissions and tenant scope using durable principals and the
effective-access evaluator. A Web page or a supported CLI or MCP operation may
project capabilities for navigation and discovery. Admission still runs at the
API, stream boundary or background dispatch site. [ADR 0002](../adr/0002-stable-principals-and-scoped-permissions.md)

The [API route inventory](authorization-api-routes.tsv) records method, route,
channel, declared policy and permission, scope anchor, handler and review status
for the ready Production and Development API. It includes documented REST v1/v2
and private endpoints, gRPC, SSE and WebSocket registrations. The
[managed-operation inventory](authorization-managed-operations.tsv) records the
exact operation, permission set and target requirements for the closed CLI and
MCP application dispatcher. The [Web page inventory](authorization-web-pages.tsv)
records component routes, page attributes and the responsible application
boundary. The [MCP operator inventory](authorization-mcp-operator-operations.tsv)
records the policy family, OAuth scope, minimum role, confirmation class and
idempotency for operations outside the managed application dispatcher. The
generated OpenAPI tests compare documented routes, policies, page keys and both
operation catalogs against the live registrations.

A scope anchor identifies where a handler receives a tenant or resource key.
Review the handler for authoritative resource ownership and visibility before
certifying an operation. A declarative permission and the route policy can be
one part of a decision. Consult the registration and handler where the route
uses default authentication, a protocol proof, or a discovery policy. The
inventory identifies entries with pending handler or regression review.
Handler reference notes identify permission constants and admission calls to
inspect at the recorded source, including calls reached from multiple route
families. Pending entries still require a review of the full decision path,
its compatibility treatment and its positive and negative regression coverage.
Request references identify the test files that exercise a matching HTTP method
and path. Check their assertions before marking authorization coverage complete.

## Shared API policies

Read a route's policy together with any handler decision in its status. The
following policies are shared across REST, Web proxies and supported tooling.

| Policy | Admission and scope | Regression evidence |
| --- | --- | --- |
| Default authenticated policy | `Program.cs` selects the Bearer authenticator. Accounts created with explicit access need instance administration or current legacy operator authority at this boundary. Integration credentials use permission-aware routes or the closed managed dispatcher. Handlers apply any permission, owner and target checks recorded in the route row. | `LocalOperationalAuthorizationIntegrationTests` and `ManagedOperationIngressTests` exercise the restricted default and permission-aware admission. |
| Fallback policy and `Operator` | `Program.cs` uses the configured legacy administrator claim. The telemetry compatibility routes further constrain any requested Client identifier. | `GatewayTelemetryCompatibilityRegistryTests` covers the compatibility data source. Individual legacy handler coverage remains open. |
| `InteractiveAccount` and `LocalUser` | `InteractiveAccount` requires authenticated OIDC or Local identity. `LocalUser` uses the local cookie handler. An interactive-only declaration must be read with the handler's own account or tenant decision. | `EffectiveAccessAuthorizationHandlerTests` and `LocalOperationalAuthorizationIntegrationTests` cover bound accounts and authorization. |
| `InstanceAdministrator` | `EffectiveAccessHandler` requires current instance administrator or applicable legacy operator authority. A tenant role grant cannot satisfy the instance branch. Individual routes may also require an interactive session. | `EffectiveAccessAuthorizationHandlerTests` covers the scope and permission distinction. |
| Monitoring and sensor discovery | `MonitoringFlowTenantDiscoveryHandler` records the tenant set admitted for the named permission. The handler intersects it with the requested query. An account with no qualifying scope receives the compatibility empty response. | `MonitoringFlowPermissionAuthorizationTests` covers account kinds and permission-bound discovery. |
| `M2MOnly` | `AllowedClientHandler` admits only the configured machine caller. V2 MCP operation handlers then enforce current caller attribution, operation catalog policy and tenant or target, or the specific reviewed setup or directory boundary. | `McpOperatorRouteAdmissionServiceTests` covers the current target and policy boundary. Each route row identifies the corresponding handler. |
| `ManagedOperationAccess` | `ManagedOperationCallerHandler` admits supported accounts or a configured relay with verified attribution. `ManagedOperationAdmission` checks current account grants, selected tenant or Client, and applicable MCP policy. The closed dispatcher evaluates every operation's exact tuple and rechecks before accepting confirmation. | `ManagedOperationAdmissionTests`, `ManagedOperationIngressTests` and `ManagedOperationsMcpTests` cover permissions, current attribution, confirmations and adapters. |
| `AgentGatewayAccess` | `AgentGatewayIdentityResolver` binds the native call to the authenticated Client's persisted identity. The gateway methods enforce current ownership and their operation-specific stream or receipt. | Native gateway tests are recorded alongside the route or protocol exception. |

The provider-backed vault's reveal operation requires `secret.reveal` and an
interactive identity. `SecretVaultEndpoints` records the entry locator and
version in the audit event. Metadata browsing uses the separate `secret.browse`
permission.

The four v1 telemetry compatibility reads and streams use the instance fallback
policy. Their per-Client routes filter the projection by a compatibility
identifier after admission. The v2 tenant/Client telemetry routes enforce the
tenant grant and current Client separately. Keep the v1 compatibility policy
and verify resource-scoped snapshots and stream revocation in #996.

For the native gateway, `AgentGatewayAccess` requires an authenticated Agent
identity resolvable to a tenant and Client. The registered unary and streaming
methods map to their services in the route inventory. Uninstall completion
authenticates its operation receipt because the native identity is revoked
during removal. Discovery, version and branding routes project public
metadata. The public-looking pairing, enrollment, activation and token routes
use their protocol-specific proofs. The Development system-token exchange
also checks its environment and explicit enablement independently of route
registration.

Global search resolves permissions for each result type. Script discovery
requires instance `script.edit`. Automation references scope a native request,
job or Flow before grouping and counting matches. The operations dashboard
counts across an authorized tenant, and its recent jobs query also requires
`job.manage` for that tenant. Test classes in the inventory document the
covered authorization, query shape and compatibility behavior for these
families. Typed resource filtering and exact target links remain in #994–#997.

## Web authentication and API forwarding

The [Web page inventory](authorization-web-pages.tsv) covers page routing. The
following Web controller and middleware routes serve sign-in, session and
forwarded actions. Their API counterparts retain their own authorization.

| Web route | Scope and enforcement | Compatibility and regression evidence |
| --- | --- | --- |
| `GET /auth/oidc`, `GET /auth/azure` | `AuthController` starts the configured OIDC challenge after normalizing the local return path. The identity provider and callback validate the identity. | Existing Azure alias and Hybrid/Local selection stay available under their configured modes. Provider mapping is tracked in #1002. |
| `GET /auth/logout`, `GET /logout` | `AuthController` signs out the caller's local, machine-token or OIDC session. | Preserve the two sign-out paths and current authentication scheme selection. |
| `POST /auth/machine-token/exchange`, `POST /auth/ai-agent/exchange` | `AuthController` requires the enabled machine-token mode and validates the submitted credential before binding the browser session. | Preserve the AI agent alias and machine-token scope. Per-route regression mapping remains open. |
| `GET /login-machine-token`, `GET /auth/development` | `Program.cs` checks whether machine-token login is enabled before returning exchange instructions. `AuthController` requires Development and explicit operator enablement before forwarding authentication to the development token service. | Preserve configured mode and environment gates. |
| `POST /auth/session/renew` | `SessionRenewalController` authenticates the current OIDC cookie and binds the renewal receipt to the session principal. | `BrowserSessionRenewalTests` covers the broker and session credential lifecycle. |
| `GET/HEAD /file-browser/content/{id}` | `FileBrowserContentController` matches a signed-in operator to an owned lease before forwarding the frozen tenant, Client and file version to the API's file-read path. | Keep lease expiry, version and range handling. `FileBrowserContentClassifierTests` covers supported preview types. |
| `GET /file-browser/transfers/antiforgery`, `PUT /file-browser/transfers/upload-entry`, `PUT /file-browser/transfers/upload` | `FileBrowserTransfersController` requires a browser account. Entry uploads additionally validate antiforgery. The API checks the target and file-write permission for both uploads. | Keep the existing transfer and overwrite contracts. `FileBrowserTransfersControllerTests` exercises the forwarding boundary. |
| `GET /file-browser/transfers/download`, `GET /file-browser/transfers/download/{id}/status`, `POST /file-browser/transfers/download/{id}/cancel` | Content requires the upstream API's file-read grant. The transfer registry binds status and cancellation to the caller's operator identifier. | Keep per-operator transfer state. `FileBrowserTransfersControllerTests` covers transfer behavior. |
| `GET /clients/mgmt/downloads/artifact`, `GET /clients/mgmt/downloads/package` | `ClientArtifactDownloadsController` requires the Web `Operator` role and forwards to the artifact download or tenant package API. | Preserve independent upstream admission. `ClientArtifactLocalAuthorizationIntegrationTests` covers Local API access and denial. |
| Remote Support viewer and control proxy, YARP routes and Scalar | The Remote Support proxy permits configured origin and session paths. The API separately authenticates the caller and admits each viewer or control endpoint. `Program.cs` maps configured YARP destinations and Scalar API documentation. | `RemoteSupportViewerProxyTests` and `NetRatelOpenApiTaxonomyTests` cover the proxy and documentation boundaries. |

## Background execution and durable authority

| Operation | Current enforcement | Compatibility and regression evidence |
| --- | --- | --- |
| Schedule and dispatch a Job | `JobScheduleConfiguration` saves the configuring actor and schedule revision. `JobScheduleDispatcher` binds the occurrence to the saved admission and uses `IAkkaJobAuthorityService` or `JobAggregateOrchestrator` for the approved target plan. | `JobScheduleHttpTests` covers management and `JobTargetScheduleValidationTests` covers target admission. Continue separating coarse `job.manage` reads, mutations and execution in the later orchestration issues. |
| Process a Flow and dispatch a native Job or script | `FlowRunProcessor` verifies current authority for the leased tenant run. `FlowExecutionActionDispatcher` resolves a pinned definition and verifies the target, replay plan and source when applicable. | `FlowExecutionPinsPostgresTests` and `FlowExecutionContinuationPostgresTests` cover the pinned definition and continuation boundaries. |
| Run a scheduled or manual sensor probe | `SensorExecutor` and `SensorAdmission` verify the saved lease or supplied authority, current tenant execution grant and the approved sensor target. A probe with a protected credential also rechecks credential use. | `SensorPolicyTests` and `SensorStorePostgresTests` cover policy and stored lease behavior. Preserve the target policy when adding typed resource scopes. |
| Admit a V2 MCP operation for a Client | `McpOperatorRouteAdmissionService` resolves the catalog operation, required OAuth scopes and roles, current tenant visibility, exact Client and live target policy. Operation-specific handlers retain confirmation and replay rules. | The runtime `McpOperatorOperationCatalog` is the authority for operation descriptors. `McpOperatorRouteAdmissionServiceTests` covers the shared decision. Per-operation CLI, SDK and MCP assertions remain under review. |

## Entry points and exceptions

| Entry point | Current authorization and scope | Compatibility and regression evidence |
| --- | --- | --- |
| Bootstrap liveness, readiness, setup status | The bootstrap host reports lifecycle state. Initialization and claim mutations require the currently valid setup proof or adoption authority. | Preserve the bootstrap and restart procedures. `BootstrapLegacyAdoptionPostgresTests` covers Local and Hybrid setup and administrator handover. |
| Local sign-in, activation and security | Passwords, one-time challenges and the security stamp validate local sessions. Local account settings require the current cookie identity. | Keep existing sign-in, activation and security-stamp behavior. `LocalIdentityPostgresMigrationTests` covers retained local accounts. |
| OIDC sign-in and browser session | The validated issuer and subject resolve the durable principal. Existing configured and legacy operator mappings retain their current authorization behavior. | Keep the existing identity links and review provider mapping during #1002. `EffectiveAccessAuthorizationHandlerTests` covers bound administrators. |
| Identity and access | The administrator check governs instance changes. Delegated role assignments combine `identity.admin`, active tenant authority, the role's permissions and delegation rank. | `/access/self` projects the registered permissions of an enabled administrator. Membership provides independent discovery. `AccessAdministrationEndpointTests` covers the API boundary and `InstanceAdministratorInvariantPostgresTests` covers simultaneous removals. |
| Web pages, navigation, YARP and browser proxies | `Routes.razor` uses the signed-in route view except for Login, Setup and Activate. `NavMenu` adds feature projections. The upstream API checks the caller and scope for YARP and browser forwarding. Viewer proxy routes also enforce origin and session binding. | Maintain API checks for direct calls and projected discovery. `NetRatelOpenApiTaxonomyTests` verifies Web's API document projection and `RemoteSupportViewerProxyTests` covers the viewer boundary. Per-page data review remains open. |
| Fleet, tenants and discovery | Client and tenant routes evaluate their existing instance or tenant grant. Most agent routes carry a tenant and agent ID or resolve the authoritative tenant from the record. | Keep current enrollment and presence checks for native Clients. Review list counts, projections and audit streams before restricted onboarding. |
| Monitoring, rules, sensor targets and metrics | Tenant policies distinguish monitoring and sensor reads, management, tests, run and response actions. Target policies and Client eligibility constrain sensor probes. Retained metrics use monitoring visibility and live telemetry has its own grant. | Keep target policy enforcement. Batch B must filter by authorized resource before list, count, metrics, exports and streams. `MonitoringOpenApiProductionAuthorizationTests` covers representative generated policies. |
| Global search and dashboards | Search and dashboard handlers resolve visibility for their data sources. Their UI projections and derived links inherit the API's result sets. | Review each source, count and linked object in Batch B or C before enabling restricted discovery. |
| Flows, notifications and integrations | Existing Flow read, edit, delete, publish and execute permissions apply to tenant definitions. Connector and delivery rules add their own scopes and secret policies. | Preserve role grants and reviewed credentials. Batch B covers filtered links, delivery targets and event visibility. |
| Jobs, requests, tasks and Script Library | Existing coarse management permissions coexist with execution and reviewed dispatch rules. Scheduled work, run-as, target resolution and integration execution apply independent checks. | Preserve existing grants and require an explicit audit of future restricted reads and executions. Batch C owns additional operation separation. |
| AI Ops, investigations and prompts | The tenant and AI connection policies apply at the route and service boundaries. Context and tool invocation can also require the linked resource, current grants and a secret-use policy. | Keep connection pairing and current dispatch checks. Batch C owns a review of context and tools available to restricted identities. |
| Remote support, terminal, files and Computer Use | Admission checks the authoritative Client and tenant. Remote viewing and control use separate permissions and live session gates. Terminal and Computer Use add their operation and execution policies. | Keep separate Windows control approval, session lifetimes and native and human identity checks. `RemoteSupportV3GatewayTests` covers the assisted session and `EffectiveAccessAuthorizationHandlerTests` covers attenuation. |
| Secrets, credential profiles and run-as | Metadata browse, use, reveal, provider management and run-as are distinct. Sensitive payloads and execution accounts have additional target, account and human-session checks. | Keep the existing secret and execution boundaries. Review each dependent operation independently of secret listing. |
| Native Agent, service and system identities | Agent enrollment, bearer tokens, gRPC and service identity proofs are bound to their purpose. Purpose-specific token admission and current target policy apply independently of human access. | Keep these separate protocol exceptions in the inventory. Integration credentials remain limited to the explicit grant allowlist and owner authority. |
| REST, SDK, CLI and MCP | Tooling calls the corresponding API. The closed application dispatcher specifies its exact permissions and target keys. Other MCP operations use the reviewed operator catalog and policy. Human account recovery and attended input have interactive gates. | Audit remaining tooling and direct REST parity per operation before claiming feature coverage. The managed-operation inventory regression checks the closed dispatcher in fast CI. |
| Background jobs, flows, sensors and dispatch | Scheduling and background executors use persisted target and owner or service authority applicable to that operation. They re-evaluate current policy on admission or dispatch where supported. | Trace owner changes, revocation, queued work and linked targets throughout B and C. Keep service, target and review policy intersection. |

## Updating the inventory

When changing an operation, update its row with the current policy, permission,
scope, enforcement point and regression evidence. For JavaScript and other
non-HTTP entry points, record the API or protocol boundary they reach. Mark
pending handler review explicitly and preserve the safe legacy paths until
their replacement is verified. Resource-scoped third-party access depends on
typed scopes and negative tests across every reachable surface in #994–#997
and #1001. [RBAC epic](https://github.com/BostonTechnologies/netratel/issues/989)
