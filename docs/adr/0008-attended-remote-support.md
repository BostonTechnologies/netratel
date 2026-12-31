# ADR 0008 — Attended Remote Support V3

Proposed for review under [#902](https://github.com/BostonTechnologies/netratel/issues/902). The source inventory uses `376592e54ffd5609f1f1d9479db9eedd49093be1`, which includes the epic's `35bf7eb2a492087db8782cc164c47891605f2756` baseline.

## Decision

Use Akka Cluster Sharding for session authority and independent Akka.Streams graphs for disposable media on the Windows Client and API. The Client opens TLS gRPC connections to the existing gateway ingress. The browser receives binary WebSocket messages from the same HTTPS origin as NetRatel.Web. NetRatel API replicas forward streams to a single fenced media owner over private, mutually authenticated TLS. No service on the endpoint listens on a network interface.

| Plane | Authority and transport |
| --- | --- |
| Lifecycle | Human-authenticated REST and SSE, and an enrolled-agent control stream. The sharded session entity owns transitions and grants. PostgreSQL commits the current projection and its ordered audit together. |
| Media | Approved Windows user helper → restricted local IPC → lazy Client Akka.Streams → dedicated outbound gRPC → owner API Akka.Streams → binary WebSocket → Canvas. The owner holds disposable frames and credits only for the current epoch. |
| Input | Separately authorized controller and locally granted lease, following verified native view-only acceptance. An ordered, bounded control channel carries keyboard and mouse transitions and acknowledgements. Local Stop acts in the helper immediately and uses the lifecycle channel to revoke the session. |

### Optional text and voice channels

The [input and voice lab](../operations/remote-support-input-and-voice.md) tracks #1153–#1157 separately from core attendance. A Mac or PC runs the browser. Each target is Windows. Explicit role grants and per-mode tenant settings intersect with existing device eligibility, live authority and negotiated capabilities.

* Native paste is an ordered control event with a fresh render, display generation, sequence, issue time and strict UTF-8 body. The helper owns the Windows clipboard write and at most one optional chord. Acknowledgements describe the write and shortcut outcome. The application may still refuse insertion.
* An attended call requires a separate one-time ticket and helper approval. The sharded session entity checks operator, tenant, Client connection, Windows target, route owner, epoch and call generation. It holds only ephemeral call state. Losing the owner or the media attachment invalidates the grant. A 30-second invitation and a separate 30-second start deadline bound setup. While connected, a one-second monitor checks authority with a one-second deadline. The shard expires unrenewed signaling after four seconds. Each direction has a separate disposable Akka.Streams graph. Replica forwarding has independent voice connections and admission limits.
* A Windows sign-in session uses its existing single-owner tunnel lease, selected mapping revision, NLA and listener pin. Direction and lifecycle share the voice state machine. Only the API constructs Guacamole streams. A provider ACK authorizes the next stage on a single stream. CLIPRDR format acceptance permits one optional chord. AUDIN open permits browser capture and PCM ACKs return flow credit. Microphone data checks a fresh authorization at first use and at most every 500 ms while active. Paste checks before the first blob, before publishing the completed stream and before the optional chord. The existing three-second authorization loop closes the tunnel if either negotiated grant is lost.

No content enters session commands, durable events or diagnostics. Lifecycle logs contain correlation IDs and state or outcome. Browser TLS terminates at the trusted ingress. The Web proxy and owner API can process plaintext. Use TLS between separated services. Private replica forwarding uses mutual TLS. Client gRPC terminates at the gateway and Client service. Restricted, peer-checked pipes connect the service and interactive helper. Managed sign-in uses private loopback guacd and an RDP TLS session from FreeRDP to the pinned Windows listener through the existing Client relay. This design trusts the ingress, Web, API, guacd and endpoint. It provides no participant-to-participant end-to-end encryption.

WebRTC needs endpoint peer negotiation, NAT traversal, a separately managed relay for some networks, and a native video stack. Raw TCP or public Akka.Remote would add a new exposed protocol and an ingress and identity model for browsers. gRPC and WebSocket reuse outbound firewall policy, NetRatel identities and the existing ingress. TCP head-of-line blocking still affects the media stream during packet loss. Full independent frames, shallow buffers and one render credit bound latency and discarded work. Carry lifecycle and input on independent connections. A first-party relay costs approximately 75 Mbps inbound and 75 Mbps outbound for 25 active one-viewer sessions at 3 Mbps each, before overhead. Measure before setting the canary quotas.

## Session authority

- Route every command by tenant, enrolled agent GUID and support session GUID. Bind it to the authenticated operator subject and login session or to the current enrolled-agent connection ID and epoch. Verify effective tenant and client admission at request, attach, renew and stop. View requires `remote-support.access`. Control also requires a distinct control permission and a local control grant. CUA permissions authorize only the CUA surface.
- Inventory identifies an exact connected WTS session and includes a short-lived generation and an opaque logon fingerprint. The service derives the fingerprint from the Windows token's logon identity and a service-instance nonce. It rechecks the full token identity and active user desktop at launch and capture. Restart changes the nonce and requires new consent. Never fall back to the active console or a different user. Monitor topology has an independent generation and every frame names the selected display.
- Requests are idempotent for an unchanged operator, target and request ID. Reserve the active WTS slot using a PostgreSQL uniqueness constraint on the tenant, agent and WTS session ID for nonterminal V3 rows. Expiry releases the reservation via an audited compare-and-swap (CAS) transition. Protect each mutation with the expected revision and the applicable agent or route fence. Use a stable shard hash across API processes. Count audit sequences transactionally. Keep V2 history readable and distinguish both contracts on mixed-version deployments.
- The public state sequence is Requested → AwaitingConsent → Preparing → AwaitingFirstFrame → Viewing. Explicit elevation permits Controlling. Disconnection or temporary target loss yields Suspended or Reconnecting. Ended, Denied, Failed and Expired are terminal. A current-generation render acknowledgement, matching the delivered frame, is the readiness event. Failure and stop remove rights before further capture or input.
- Default to a 30-minute absolute lifetime, at most 60 seconds of disconnect grace and one viewer/controller. Short leases and a default-off tenant allowlist gate all runtime admission. Use database time for owner lease decisions and a local monotonic deadline derived from the remaining lease. Authorization or authority loss ends the lease. Reconnect needs a fresh route epoch, fresh tickets, still-valid consent for the exact logon and a newly rendered full frame. A different or independently authenticated browser cannot inherit a lease.
- The local consent prompt identifies the operator, organization, target, reason, requested mode and expiry. The service launches one verified helper for the selected logon on demand. Local IPC restricts the Windows pipe to System and the approved logon SID and verifies the launched process and peer identity on each connection. Use a kill-on-close job for helper ownership and use parent disconnect and bounded local deadlines for fail-closed cleanup. Verify the protected installation path and the executable SHA-256 from the authenticated release archive before advertising readiness and before launching the helper. Isolate Windows interop from non-Windows startup. Publisher signing is tracked in [#942](https://github.com/BostonTechnologies/netratel/issues/942).

## Media and ingress contract

- Use a distinct V3 protobuf service under the existing `netratel.gateway.v1.` ingress prefix. Bind it to enrolled agent authentication and a one-use grant in the first bounded protocol message. Explicit protocol version and message types allow compatible additive fields. Reject unknown versions. Restrict the service's gRPC message size independently of the other gateways. Keep presence, preparation and Stop off the bulk media connection.
- Use `/api/v2/agents/{tenantId}/{agentId}/remote-support/v3` for capabilities, inventory and session metadata, with a session-scoped viewer ticket POST, SSE and viewer WebSocket. Keep the documented REST calls in the existing Scalar Remote Operations group. The Web proxy authenticates the browser, enforces an exact Origin and applies the existing forwarded header trust boundary. Issue a short-lived, one-use audience-bound ticket on the authenticated, CSRF-protected POST. Bind it to the login session, session tuple, route epoch and target. Consume it on the initial bounded WebSocket message. Keep it in memory and redact it from telemetry, request logs, URLs and close reasons.
- Start with complete JPEG snapshots using the existing Windows imaging dependency. Limit the complete encoded frame to 4 MiB and the decoded dimensions to at most 1920 on either side and 2,073,600 pixels. Check the encoded dimensions against the envelope before browser decode. Carry codec, display ID and generation, route epoch, monotonically increasing sequence, capture timestamp and dimensions. Use binary framing for the browser and no transport compression of images. Require a new full frame on any route or display change.
- Allow one outstanding render credit. Sample only under demand and discard stale independent snapshots before they reach the socket. Cap each stage, per-viewer encoded bytes at 8 MiB, and per-tenant and global bytes across admitted graphs including in-flight ownership. Keep one writer per connection and one outstanding queue offer. Terminate stalled writes and missing acknowledgements. Authenticate and account for any request that can consume a frame allocation. Cancel the graph and reclaim its budget on every exit.
- The sharded entity assigns the owner by replica identity using a monotonically increasing PostgreSQL route epoch and an expiring CAS lease. Each ingress resolves an allowed replica address from trusted server configuration. Agent and viewer edges entering elsewhere proxy binary streams over the configured private TLS peers and check the owner identity and current lease. Never resolve an address supplied by the caller. Proxies must use deadline-bound reads and writes, propagate credit and cancellation, and reject forwarding loops. Existing external HTTPS retains gRPC HTTP/2 ALPN and WebSocket upgrade. Keep media routes on unbuffered streaming paths and test proxy timeouts and drain.

## Failure handling

| Condition | Required result |
| --- | --- |
| Consent denied, deadline reached, local Stop, lock or logoff | End or suspend as appropriate, stop capture locally, revoke grants and audit a reason code. New logon requires a new request. |
| Windows session recycled, helper spoofed, executable integrity check failed or desktop changed | Fail closed before launch/capture. Report target drift, helper authentication, package integrity or unsupported desktop. |
| Viewer loses focus, hides the tab or has a stale frame | Suspend foreground input, clear pending browser input and release held Windows input. A live attachment can resume within its original controller lease after the authority confirms the same grant and route, a new frame is rendered, and Windows acknowledges activation. Hidden tabs pause media credits. |
| Viewer or input transport closes | End input and reclaim the attachment. Recovered viewing uses a new route and ticket when the viewer transport closes. Input requires a fresh local approval after transport teardown. |
| Media owner drains, disappears or loses access to authority | Cancel streams by the fenced deadline. A new owner obtains a newer epoch after the prior lease is relinquished or expires. |
| Database, cluster, agent presence or policy unavailable | Refuse requests and renewals. End local rights at the last confirmed deadline. |
| Malformed packet, over-budget queue, wrong audience, duplicate attach or stale epoch | Refuse the packet or close the affected route. Do not expand buffers or change another session. |
| Previous Client or server, or V3 switched off | Show upgrade required or disabled. Preserve independent presence, jobs, commands, terminal, files, logs and updates. |

## Retired transport

The V2 browser negotiation assets, API and Client signalling streams, ICE
configuration, and Client WebRTC and FFmpeg runtime packages are retired. The
historical projection and audit records remain readable through the lifecycle
store. Browser upgrade responses and Client capability negotiation direct
operators to attended V3. Computer Use keeps its separate permissions and
existing session-management operations. The [Windows Computer Use canary](../client/computer-use.md)
uses its own per-stream logon references, caller-bound application inventory,
local approval and short-lived process. V3 shares Windows token, verified
package, process and dialog primitives. Human sessions take priority.
Computer Use never inherits a human authorization or V3 relay route.
[Deployment migration](../deployment/CONFIGURATION.md#upgrade-from-remote-support-v2)

## Historical source inventory

Paths describe the pinned baseline at the start of this ADR and are relative to
`src/NetRatel` unless they are in the repository root.

| Decision | Source |
| --- | --- |
| Evolve the existing authority and projection | `NetRatel.Akka/RemoteSupport/RemoteSupportSessionRouterActor.cs`, `RemoteSupportSessionActor.cs`, `RemoteSupportBrowserEdgeActor.cs` and `NetRatel.Akka/Hosting/NetRatelAkkaActorRegistration.cs`. Keep `NetRatel.Application/RemoteSupport/RemoteSupportLifecycleAuthorityContracts.cs` as the application boundary. Extend `NetRatel.Infrastructure/Persistence/RemoteSupportLifecycleStore.cs`, `RemoteSupportSessionRecord.cs`, `RemoteSupportAuditEventRecord.cs` and `OrchestratorDbContext.cs` additively. Retain migrations `20260619101901_AddRemoteSupportWindowsSessionInventoryCache` and `20260820171115_AddRemoteSupportV2LifecycleContracts`. |
| Reuse authentication, presence and exact-target primitives | `NetRatel.AgentGateway.Contracts/Protos/agent_gateway.proto` and `NetRatel.API/Gateway/NetRatelAkkaRuntimeRegistration.cs` provide the gateway entry points. Rework `NetRatel.Client/Service/RemoteSupport/RemoteSupportV2TargetSupervisor.cs`, `RemoteSupportWindowsSessionInventory.cs`, `RemoteSupportSessionIdentityCache.cs`, `RemoteSupportInteractiveDesktopContext.cs` and `NetRatel.Client/Service/RemoteDesktop/WindowsInteractiveProcessLauncher.cs` only where isolated native tests support reuse. |
| Replace negotiation and target handover | `NetRatel.API/Gateway/AgentRemoteSupportGatewayService.cs`, `AgentRemoteSupportPreparationGatewayService.cs`, `RemoteSupportV2AgentEdgeRegistry.cs`, `RemoteSupportV2PreparationRegistry.cs`, `NetRatel.Akka/RemoteSupport/RemoteSupportAgentEdgeActor.cs`, `RemoteSupportBrowserNegotiationEdgeActor.cs`, `RemoteSupportTargetTransitionCoordinator.cs` and the Client `Service/Gateway/AgentRemoteSupport{,Preparation}GatewayClient.cs`. Retain the authenticated and sequenced metadata patterns. V3 does not switch users within a session. |
| Replace desktop and browser runtime | `NetRatel.Client/Service/RemoteSupport/RemoteSupportInteractiveWebRtcManager.cs`, `RemoteSupportSessionManager.cs`, `RemoteSupportCaptureProviders.cs`, `RemoteSupportPipeContracts.cs`, `NetRatel.Client/Service/RemoteDesktop/RemoteDesktopInteractiveHelper.cs`, `RemoteDesktopUserHelperPipeHost.cs` and `InteractiveHelperRegistry.cs`. Replace `NetRatel.Web/wwwroot/js/remote-support-dialog.js`, `Components/Dialogs/GatewayRemoteSupportDialog.razor` and `Services/RemoteSupport/GatewayRemoteSupportApiService.cs` and related workflow code with a render-acknowledged viewer. |
| Retire old media and privileged options after rollback proof | `NetRatel.API/Services/RemoteSupport/RemoteSupportIceConfigurationProvider.cs`, both API and Web `RemoteSupportIceServerOptions.cs`, API `appsettings.json` `RemoteSupport:Ice`, Client `Program.cs` legacy helper/firewall/SAS entry points, `WindowsRemoteSupportFirewall.cs`, `RemoteSupportConsoleHelper.cs`, `RemoteSupportConsoleProviderPipeHost.cs`, `RemoteSupportSasController.cs`, and `RemoteSupportSasPolicyRemediator.cs`. Retire exact owned Task Scheduler/Run/launcher registrations through `RemoteDesktopUserHelperTask.cs`, preserve the installer/recovery contract and verify `tools/ci/test-windows-legacy-acl.ps1`. Keep the V2 POC disabled throughout. |
| Retain the deployment and packaging boundary | `NetRatel.Web/Configuration/WebGatewayConfiguration.cs`, `release/nginx.public-https.conf`, `release/compose.public-https.yaml` and the [Web gateway guide](../deployment/web-gateway.md). The shipped Compose files have no Coturn service. Removing an external Coturn deployment and revoking its credentials are operator migration steps. |
| Preserve or explicitly gate CUA | `NetRatel.API/Endpoints/{Client/McpOperatorComputerUseEndpoints,RemoteAccess/ComputerUseOperatorEndpoints}.cs`, `NetRatel.Client/Service/ComputerUse/ComputerUseServiceBridge.cs`, and `NetRatel.Web/Services/RemoteSupport/GatewayRemoteSupportComputerUseApiService.cs`. The bridge uses the legacy interactive pipe. Replace that dependency only within a separately accepted CUA design. Report unavailable where retirement removes its provider. Preserve dedicated CUA policy, tenant checks and audit. [#417](https://github.com/BostonTechnologies/netratel/issues/417) does not authorize human lease reuse by machine clients. |
| Adapt tests by layer | `NetRatel.Tests/{Akka,API,Client,Shared,Web}/RemoteSupport*`, `NetRatel.API.IntegrationTests`, `NetRatel.Web.ComponentTests/RemoteSupport*`, `tests/fixtures/remote-support-v2-scenarios.json` and `tools/ci/test-release-validation.py`. Preserve historical evidence and unrelated regression assertions. |

### Existing route map

| Public interface at the baseline | Disposition |
| --- | --- |
| `/netratel.gateway.v1.AgentRemoteSupportGateway/Connect` and `/netratel.gateway.v1.AgentRemoteSupportPreparationGateway/Connect` | Versioned lifecycle and inventory successor. V3 media has its own outbound connection. |
| `/api/v2/agents/{tenantId}/{agentId}/remote-support/v2`: GET `/capabilities`, GET `/inventory`, POST `/inventory/refresh`, POST `/prepare`, POST `/lifecycle/sessions` | Retire V2 entry points with an explicit unavailable/upgrade response. |
| Same V2 group, `/lifecycle/sessions/{sessionId}`: GET snapshot, `/ice-configuration`, `/transition-target`, `/events`, `/negotiation`; POST `/close`, `/resume`, `/sas`, `/repair`, `/transition-target`, `/prepare`, `/negotiation` | V3 REST/SSE provide lifecycle equivalents where applicable. No ICE, negotiation, SAS or helper-repair ability in V3. |
| `/api/v2/mcp/operator/agents/{tenantId}/{agentId}/remote-support`: GET `/presence`, `/capabilities`, `/inventory`; POST `/refresh-inventory/preview`, `/refresh-inventory/confirm` | Keep metadata-only and signed admission. Do not add a machine-client viewing or input grant. |
| `/api/v2/agents/{tenantId}/{agentId}/computer-use`: GET `/session`; POST `/session/{sessionId}/pause`, `/session/{sessionId}/terminate`. MCP sibling `/computer-use`: POST `/capabilities`, `/windows`, `/sessions/preview`, `/sessions/confirm`, `/sessions/view`, and session `/observe`, `/actions/preview`, `/actions/confirm`, `/pause`, `/resume`, `/close`, `/close-view`; GET session. | Keep separate authorization and structured unsupported outcomes where applicable. |

The Web adapter still contains calls to removed unversioned support routes. Do not revive them during migration. Apply new database fields before new servers, keep old V2 rows and audits readable, deploy all eligible API replicas before opt-in, and require explicit V3 capability at both ends. Drain and disable V3 before rollback. Leave additive schema in place and V2 off. Retire only confirmed owned legacy resources and preserve the previously distributed artifacts.

## Package decision and observations

The server and Windows capture client share the exact Akka.NET version in `Directory.Build.props`. The server uses Akka.Hosting, Cluster.Hosting and Streams. Only Windows ships the local capture graph and its Akka, Akka.Streams and Akka.Serialization.V2 runtimes. The other client distributions exclude Akka. Keep the existing gRPC and Protobuf contracts and the self-contained untrimmed client.

The Remote Support session region uses DData for shard coordination with remembered entities off. PostgreSQL retains session state, route epochs and audit history. The API binds the generated MessagePack serializer to a closed set of internal request and reply records. Classic TCP and the built-in serializer settings stay independent of this application protocol. Media, input payloads and voice audio stay outside of the shard messages. See the [coordinated upgrade procedure](../operations/cluster.md#upgrading-an-akka-cluster).

Review field numbers, manifests and enum values as part of every protocol change. Run these commands in a terminal at the repository root with the .NET SDK pinned by `global.json`. The local tool manifest supplies the matching `akka-wire` version.

```sh
dotnet tool restore
dotnet build src/NetRatel/NetRatel.Akka --configuration Debug
dotnet akka-wire check src/NetRatel/NetRatel.Akka/NetRatel.Akka.csproj --configuration Debug --all
```

Use `update --dry-run` to inspect new entries, then `update` to record reviewed additions in Unshipped. Before a release use `promote` and commit both baseline files. Preserve previously shipped contracts. Roll out readers before emitting new messages. See the [upstream wire format guide](https://github.com/akkadotnet/akka.net/blob/1.6.0-rc.2/docs/articles/serialization/source-generated-serialization.md#opt-in-to-wire-baselines).

### Historical distribution measurements

Published `0.1.7-beta.12` baseline from `35bf7eb2a492087db8782cc164c47891605f2756`. Archive and SPDX file hashes were compared with the release's `SHA256SUMS`. Expanded bytes count file content in the original archive. They do not include single-file extraction at runtime. [Release](https://github.com/BostonTechnologies/netratel/releases/tag/v0.1.7-beta.12)

| RID | Archive bytes | Expanded bytes | Files | SPDX packages |
| --- | ---: | ---: | ---: | ---: |
| win-x64 | 43,673,187 | 51,493,500 | 11 | 62 |
| linux-x64 | 43,357,942 | 53,017,439 | 12 | 63 |
| linux-musl-x64 | 43,363,506 | 53,037,977 | 12 | 63 |
| osx-arm64 | 41,346,182 | 50,212,897 | 11 | 62 |

All four SPDX inventories contain SIPSorcery, SIPSorceryMedia.Abstractions, SIPSorceryMedia.FFmpeg (LGPL-2.1-only in the published SPDX), FFmpeg.AutoGen and System.Drawing.Common. The exact V3 archive, package graph, startup, installed/extracted bytes and idle CPU/RSS comparison are **NOT RUN**. [#442](https://github.com/BostonTechnologies/netratel/issues/442) recorded 80–100% host CPU with duplicate V2 same-session helpers. Reproduce that operational case with a packaged V3 candidate and verify single ownership, teardown and bounded retries. [#493](https://github.com/BostonTechnologies/netratel/issues/493) and [#486](https://github.com/BostonTechnologies/netratel/issues/486) retain the untrimmed client while native and AOT behavior remain separately gated.

## Remote access modes

| Mode | Target and admission | Local authority |
| --- | --- | --- |
| Attended support | Select an eligible existing Windows logon. Effective attended view and control permissions and policy apply. | The selected user approves viewing and separately approves control. The local indicator can stop either. |
| Managed desktop access | Customer-approved enrollment binds one device and an approved dedicated account to its existing interactive desktop. A human operator requests a time-bound grant using a distinct permission, step-up authentication and a reason. | Bind capture and input to the exact current WTS logon and service-instance fence after validating the accountable enrollment. Show a persistent sharing and control indicator before capture. The local user can stop sharing. |
| Managed Windows sign-in | A device selected by the tenant Windows policy has a supported Windows session provider and explicit permission for a human operator. The operator steps up and requests a short-lived, target-bound grant. Windows authenticates the account through the provider, including when there are no interactive sessions. | Windows controls sign-in, secure desktop and privilege elevation. The provider disconnects the authorized session on expiry or revoke. Signing out requires separate permission and explicit confirmation for the bound Windows session. |

Managed enrollments start disabled. Record tenant, immutable enrolled agent ID,
allowed mode, Windows account or provider target identity, approved operations,
customer approval, approver, expiry and policy revision. Keep attended tenant
settings and managed enrollment authority independent. Human effective access
and device enrollment must both authorize the action. Integration credentials,
service identities and MCP access are outside both managed modes. Record mode,
grant, authorization outcome and termination in the durable audit with bounded
retention.

For managed desktop access, persist the customer approval against the tenant,
enrolled Client ID and a fingerprint of the designated Windows account SID.
The Client compares the SID against the active WTS logon token and provides a
second, service-instance-specific logon fingerprint. The administrator approves
the observed logon and the account in the same enrollment revision. Resolve a
single matching active logon before each new grant. A fresh grant can use the
same enrollment after a reboot and normal sign-in by that account. Older
logon-bound enrollments need a new approval to become account-bound.

Bind each grant to the current Client connection, logon and approved display
scope. Recheck the exact logon and current policy on attach and renewal. Authorize capture
through a managed policy transition in the V3 authority. A changed or
unexpected logon, locked desktop, lost indicator, target drift or authority
loss ends admission. Preserve the existing protected package, local IPC,
foreground input and held-input cleanup requirements. Mark both managed modes
unavailable until the controller failure cases under [#961](https://github.com/BostonTechnologies/netratel/issues/961)
and [#1021](https://github.com/BostonTechnologies/netratel/issues/1021) pass on an
installed Windows Client.

### Windows sign-in provider

Fleet uses Apache Guacamole and FreeRDP on the owning API replica. The native
RDPGW adapter remains a laboratory transport and needs an external client.
The browser path uses the same authenticated Client connection and single-use
attachment proof. It requires no network route from the API to Windows.
The API consumes the browser reservation under a database row lock, checking
the originating operator login, exact tenant and device, current Client
connection epoch, and expiration. It renews only while the login, policy,
profile mapping and role grants remain valid. It never maps an unverified
Windows logon ID to a process or a sign-out command.

The API container is a trusted authentication endpoint. Restrict container
and host access. The browser sends manual credentials over the authenticated
same-origin WebSocket. Saved credentials are resolved through the execution
secret service. Neither mode passes passwords through URLs, audit metadata
or command lines. The API selects the loopback endpoint, certificate pin
and NLA settings. Clients can send keyboard, mouse and display acknowledgments
only. Windows enforces account rights and owns the session after disconnect.
No Windows security settings change on connection. Console sharing, SAS
simulation, forced OS logoff and unattended takeover of an existing session
are outside this mode.

[Provider and lab configuration](../deployment/managed-windows-sign-in.md)

Test Windows Server Desktop Experience and each proposed Windows workstation
edition with its intended RDS roles, Remote Desktop host support and licensing.
An RDP session can affect the physical console on desktop Windows. A device
whose CCTV output must remain on its physical console needs a separately
verified provider and session behavior before enabling remote sign-in. Access
to an already signed-in dedicated console uses managed desktop access.

### Managed pilot acceptance

- Test one enrolled dedicated desktop with a known display account, no local
  approver, a visible indicator, actual keyboard and mouse, local Stop,
  reattachment, expiry and emergency revoke.
- Test an enrolled Windows Server host and an enrolled workstation after a
  reboot with no user signed in. Verify step-up, Windows account sign-in,
  administration, disconnect, explicit sign-out and expiry. Verify the effect
  on the physical output before enrolling a CCTV workstation.
- Reject a wrong tenant, device, account, logon or operator, stale grants,
  missing or revoked permissions, enrollment changes and provider outage.
  Verify that attended view and separate control consent remain required on
  employee systems.
- Treat provider-side grant enforcement, session binding, audit, and native
  Windows acceptance as activation gates. The Fleet launcher can report
  managed readiness independently of whether a user is signed in.

[Managed desktop](https://github.com/BostonTechnologies/netratel/issues/1022) ·
[Managed Windows sign-in](https://github.com/BostonTechnologies/netratel/issues/969)

## Capability and evidence gates

| Candidate scope | Acceptance status at ADR |
| --- | --- |
| Attended desktop view in an explicitly selected active logon on Windows 11, supported Windows 10 editions and Windows Server GUI, console or RDP | **NOT RUN** — certify individual editions, versions and desktop paths only after native testing. |
| Chrome, Edge and Firefox, plus responsive mobile view-only, multi-monitor selection and full-screen | **NOT RUN** — verify render ACK, resize, backgrounding and stale-frame behavior against real ingress. |
| Attended keyboard and mouse within the selected standard interactive desktop | **NOT RUN** — implementation follows native view-only acceptance. |
| Tenant and agent isolation, wrong logon, tampered IPC, stale or duplicated attach, budget abuse and local revocation | **NOT RUN** — hard acceptance gates. |
| WAN with controlled delay/loss/stalls, cross-replica ownership and failover, installed upgrade and rollback | **NOT RUN** — require exact commit/build, hardware, versions, profile and measured results. |
| Secure desktop, console login, lock screen, UAC, SAS, unattended, native macOS/Linux targets, recording, collaboration, bidirectional clipboard sync, system audio capture, RatelDesk context and automated desktop control | Outside the attended core. [#914](https://github.com/BostonTechnologies/netratel/issues/914), [#915](https://github.com/BostonTechnologies/netratel/issues/915), [#916](https://github.com/BostonTechnologies/netratel/issues/916) |

Run fast focused state, authorization, PostgreSQL fencing and stream budget regressions in the existing CI. Keep real ingress, Windows, browser, WAN, fault injection and soak configurable and opt-in under [#913](https://github.com/BostonTechnologies/netratel/issues/913). Record PASS, FAIL and NOT RUN by test and retain the source and artifact identity. Review and accept the real Windows view-only slice before implementing input. Keep V3 disabled by default through acceptance and owner testing. The hosted beta pipeline requires explicit version allocation and preserves independent build integrity and live acceptance status.
