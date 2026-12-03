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
boundary. The generated OpenAPI tests check route, policy and page coverage
and compare managed operations and grants against the live catalog.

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
