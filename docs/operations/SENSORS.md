# Synthetic monitoring sensors

Open **Monitoring → Sensors** and select a tenant. Each sensor keeps its own definition revision, execution location, poll history, and alert conditions. Scheduled polls run in the API's bounded worker or on the exact Client selected in the definition.

## Create a sensor

1. Open **New sensor**, select HTTP / HTTPS, TCP, DNS, ICMP, or TLS, and enter a name. Enter the URL, query hostname, or destination. TCP and TLS need a port. ICMP sends one echo request to the destination host.
2. Select **Server** or search for a **Client** by name or hostname. Client results show the probe types it supports.
3. Leave **Alerts** empty to collect history without raising alerts. Edit the sensor later to add a condition and choose a published Flow.
4. On **Review**, confirm the exact destination and location. With an existing approval, choose **Test now** and **Save sensor**. An operator with **Approve sensor targets** can choose **Approve and test** or **Approve and save** on first use. Testing also requires **Run sensors**. Hover over an action icon for its label. Review itself performs no network probe or policy write.

### Choose a DNS resolver

**Review** shows the **Query hostname** and **DNS resolver** separately. When the exact query and execution location already have an eligible approval, a blank resolver field reuses that approval. On first use, an operator with **Approve sensor targets** can choose Cloudflare (`1.1.1.1`), Google (`8.8.8.8`), or Quad9 (`9.9.9.9`) from **Public DNS resolver**. Selection checks approval. **Approve and test** or **Approve and save** explicitly approves that query and resolver for the selected execution location.

Public resolvers receive the query hostname. For internal or Active Directory names, enter the reachable numeric IPv4 or IPv6 address in **DNS resolver IP**. For a private address, enter the smallest approved CIDR under **Private resolver network scope**. Use **Check approval again** after changing either field. The same protections apply to Docker's loopback resolver, metadata addresses, and deployment-protected addresses.

The deployment can omit the public catalogue by setting `NETRATEL_SENSOR_PUBLIC_DNS_RESOLVERS=false` in the bundled or source Compose environment, or `Sensors:EnablePublicDnsResolverPresets=false` in API configuration. Presets are also hidden for private scopes, reserved local suffixes, and suffixes configured in `Sensors:PrivateDnsSuffixes`. Configure split-horizon zones as suffixes without a leading dot, for example `Sensors__PrivateDnsSuffixes__0=corp.example.net` in the API container's environment. `Sensors:ProtectedNetworks` and `Sensors:ProtectedHosts` can block individual resolver IPs. Existing eligible approvals and custom resolver entry remain available.

## Approve destinations

Grant **Read sensors**, **Manage sensors**, and **Run sensors** separately. Give **Approve sensor targets** to the operators who own outbound network access. Refer to [scoped RBAC](rbac.md) for role assignments. Sensor alert acknowledgement and clearing also require the corresponding existing Monitoring permissions.

Approve one tenant, execution location, protocol, canonical hostname, and port where applicable. A Client approval names the registered Client UUID. For a private destination other than a DNS resolver, open **Private network scope** in **Execution** and give the smallest approved CIDRs that cover the destination addresses. Explicitly protected hosts and addresses, loopback, link-local, and metadata stay blocked. Add management aliases and address ranges with `Sensors:ProtectedHosts` and `Sensors:ProtectedNetworks`, including any addresses reachable directly.

Use the REST policy endpoints or `netratel sensors save-target-policy` for custom headers, authentication, repeat-safe POST, and other advanced HTTP policies. Review a `SensorSettings` body at `POST /api/v2/tenants/{tenantId}/sensors/target-approval`. Repeat the optional `privateNetworks` query parameter to propose private CIDRs. A response includes an existing approval, a proposed approval, or a block reason. A DNS review can also return `dnsResolverOptions`. To select one, submit its address as the DNS target's `resolver` in another review. To accept a proposal, use `PUT /api/v2/tenants/{tenantId}/sensors/target-policies/{policyId}`. Use a new UUID and revision zero for initial approval. For an update, use the returned `policyToUpdate` ID and revision.

```json
{
  "expectedRevision": 0,
  "approval": {
    "source": { "kind": 2, "agentId": "bc26dd0a-aeee-4c6c-8139-771b800e0672" },
    "protocol": 1,
    "host": "health.example.test",
    "port": 8080,
    "privateNetworks": ["10.20.8.0/24"]
  }
}
```

Allow authentication only on HTTPS and bind the keystore reference and authentication kind to an exact path. The configuring identity also needs **Use secrets** when creating or running the definition. Approve an exact path for repeat-safe POST and confirm that repeating the request is safe. The [sensor execution authority decision](../adr/0007-sensor-execution-authority.md) records the egress and transport boundaries.

### Monitor the instance's public hostname

To verify the instance's DNS record, enter the configured public hostname as the query name and approve a resolver from the selected location. The DNS probe sends the query to that resolver on UDP 53.

An instance administrator can approve a **Server** public instance check for ICMP echo to the exact site hostname, or TCP / TLS to the configured public Web listener port. Review identifies this approval when the target matches the site's configuration. TCP and TLS exclude listeners also configured as API or gateway origins. Public instance checks require public addresses, and ordinary HTTP sensors remain subject to the protected-host rules.

## Configure and interpret probes

| Type | Configuration | Measurements |
| --- | --- | --- |
| HTTP and HTTPS | GET, HEAD, approved repeat-safe POST, status range, bounded text or JSON scalar assertion, optional scoped authentication | Status, time to complete headers, total time, bytes read and truncation |
| TCP | Host and port | Connection latency, total time |
| DNS | Query name, numeric resolver, A, AAAA, CNAME, MX or TXT, optional expected answer | Answer count, query time |
| ICMP | Host | One echo round trip when supported |
| TLS | Host and port, system trust and hostname verification | Handshake result, connect latency, certificate expiry and days remaining when supplied |

HTTP URLs support an absolute path and no query, fragment, or embedded credentials. The probe reads up to 16 KiB to measure or assert on a response. Additional headers and payloads must contain fixture or application data that can be retained in the definition. Put credential material in the keystore. A successful HEAD response has no response body. Timing channels are omitted when they cannot be measured.

Leave the DNS expectation blank to check for the record type. Enter a dotted IPv4 address for **A**, an IPv6 address for **AAAA**, a hostname for **CNAME** or **MX**, or exact text for **TXT**. A single dot matches a null MX record. A new or edited DNS definition records its resolver. When you replace the approved resolver, re-review any definitions pinned to the old resolver before they can run on the replacement. A missing answer or NXDOMAIN, a timeout, and a denied egress policy have separate results.

Windows Clients use the Windows ICMP API. On Linux, the standard Compose API service grants IPv4 and IPv6 datagram ping sockets to its non-root app group (GID 1654). If Server reports a permission problem, verify the group and sysctl inside the running API container. Follow the [Compose upgrade steps](../deployment/SELF_HOSTING.md#server-icmp-on-existing-compose-deployments) for older or managed definitions. Permission denial and an unsupported executor are reported separately from a timed-out or unreachable destination.

The default interval is 60 seconds and timeout is 10 seconds. The product floor is 15 seconds and an installation can raise it with `Sensors:MinimumIntervalSeconds`. An added Availability condition defaults to three consecutive known failures to raise and two consecutive known successes to recover. Gaps, unsupported execution, policy denials, and offline Clients show **Unknown** and reset a streak. An ICMP failure describes echo reachability. Use an application-level sensor to monitor service health.

**Test now** returns a redacted preview. **Run now** requests an audited manual poll and can affect the alert lifecycle. The scheduler coalesces requests while a poll is active and preserves the scheduled cadence. Pause stops scheduling and suspends active occurrences. Clone makes a paused copy with credential and flow bindings omitted. Delete retires the definition and fences late results while preserving alert history.

From **Alert conditions**, select **View sensor alerts** to open Monitoring in the selected tenant. Use **History** to find recovered occurrences. Each active occurrence can link to its NetRatel alert and Flow run. Operators with Monitoring and Flows read access also see the confirmed RatelDesk tracking number or incident link when available. Recovery resolves the NetRatel occurrence. The RatelDesk incident remains open until handled there. See [Flows](FLOWS.md) and [RatelDesk pairing](../integrations/rateldesk-pairing.md).

## Client versions and private probes

The first Client with sensor gateway protocol v1 was 0.1.7-beta.13. Install the current Client with its matching API for the latest gateway recovery and policy fixes. A version number alone cannot confirm availability. Select the intended tenant, check the last heartbeat in Fleet, then check the advertised probe types in **Sensors**. A Client without the sensor handshake keeps its existing telemetry and Jobs. Its presence alone cannot accept a probe.

| Executor | HTTP, HTTPS, TCP, DNS and TLS | ICMP |
| --- | --- | --- |
| Windows x64 Client | Supported | Windows ICMP API |
| Linux x64 Client, including musl | Supported | Requires usable ping sockets for the monitored address family |
| macOS arm64 Client | Supported | Unavailable |
| Server in the standard Linux bundle | Supported | Check the API container ping group as described above |

The Server chooses each due slot. The Client requests work over its authenticated gateway connection and runs one typed lease at a time. The maximum offer is 64 KiB and the Client caps outbound messages at 4 KiB. A result must match the tenant, Client, connection epoch, poll, definition revision and unexpired lease. A reconnect establishes a new connection. There is no offline result replay or automatic Server fallback.

For a private TCP example, use a disposable listener at `10.23.4.8:8091` on a network reachable only by a test Client. Substitute your fixture address and select that Client. Approve just `10.23.4.8/32` and port `8091`, use a 60-second interval and 10-second timeout, and leave conditions empty. Verify a scheduled **Up** result and connect latency in history. Stop the test Client for a full poll and timeout. Check **Unknown**, the unavailable executor reason and the retained last known result. Restart it and check for a new scheduled poll ID on the same definition. To move the sensor to Server, select a Server-reachable fixture and review a separate approval. Confirm the new revision and location in history.

## Unattended execution and repair

The editor is recorded in the audit log. An edit or resume keeps the saved execution account, integration credential and MCP binding. The API checks the editor and preflights the actual saved account before accepting an enabled definition. A different account or OAuth client must rebind before changing the executor or outbound request. A Flow-only change or an authority repair leaves an open occurrence on its original published version and delivery key. The next occurrence uses the reviewed version. Pause, removal or a change to the evaluated probe or condition can close the old occurrence.

Configure a durable account with current tenant grants. Delegated schedules require **Manage sensors** and **Run sensors** at every poll. HTTP authentication also needs **Use secrets**. Selecting a Flow requires **Read flows** and **Execute flows**, and the Flow owner must still be able to execute the selected published version and connector. Use **Approve sensor targets** only for the separate approval step. Saving settings, testing and transferring ownership do not grant network access.

| Path | Authority checked during scheduled execution |
| --- | --- |
| Web or REST account | Current account and tenant permissions |
| REST integration credential | Current API-purpose credential, owner, lifetime and grants |
| API-backed MCP including stdio | Current account or API credential and the reviewed tenant MCP policy |
| HTTP MCP integration credential | Current HTTP MCP credential, exact resource, owner, lifetime, grants and reviewed tenant MCP policy |
| OIDC MCP | Current issuer and subject mapping, directory entitlement, tenant permissions and reviewed MCP policy |

The host operating system does not confer rights. Use the deployment's supported credential type for each transport. An HTTP MCP credential cannot act as an API credential. An enrolled Client also needs the selected probe capability and the exact tenant and executor approval. The API evaluates current policy and account grants for both Server and Client work. A successful test establishes reachability at that instant. Only completed **Scheduled** rows verify unattended execution.

### OIDC directory entitlement

For unattended OIDC MCP work, publish the authoritative identity source's current entitlement into the API's reloadable `Sensors:OidcEntitlements` configuration on **every replica**. This is an operator-managed input. The API does not query a provider directory itself. Keep the projection outside the sensor request and restrict write access to the identity administrator. A service integration credential with its own reviewed grants is an option where no authoritative directory feed is available.

Use exactly one entry per tenant, issuer, subject, client, authorized party, MCP resource, instance and service principal. Match claims and case exactly. Omit an absent optional `ClientId` or `AuthorizedParty`. For API-backed MCP use resource `netratel-api` and service principal `netratel-direct-account`. Supply only verified permitted groups, roles and canonical scopes. Assign current tenant permissions in NetRatel independently. Browser administrator claims cannot substitute for those assignments. This example shows the configuration shape with illustrative timestamps.

```json
{
  "Sensors": {
    "OidcEntitlements": [
      {
        "TenantId": 17,
        "Issuer": "https://identity.example.test",
        "Subject": "synthetic-operator",
        "ClientId": "monitoring-client",
        "AuthorizedParty": "monitoring-client",
        "Resource": "https://mcp.example.test/mcp",
        "Instance": "prod",
        "ServicePrincipal": "monitoring-gateway",
        "Groups": ["monitoring-operators"],
        "Roles": ["Operator"],
        "Scopes": ["netratel.mcp.write"],
        "IssuedAtUtc": "2026-01-01T12:00:00Z",
        "ExpiresAtUtc": "2026-01-01T12:15:00Z"
      }
    ]
  }
}
```

Replace the projection atomically on membership or scope changes. Remove revoked entries immediately and refresh live grants before expiry. The maximum lifetime is one hour. Choose a shorter lifetime matching the directory's revocation window. A newer signed ingress observation can further restrict a grant until a newer directory refresh arrives. The API keeps those observations for at most one hour from issuance to prevent an expired session from restoring a withdrawn permission. Expiry of a browser token alone does not end a directory grant. A transient test always requires its own live authority. Missing, duplicate, future, expired or stale evidence blocks execution. Directory delay can delay revocation until the next refresh or expiry. For urgent revocation, remove the tenant permission or revoke the selected MCP policy immediately. A successful interactive login alone cannot provision a schedule.

### Inspect and repair

1. Review the exact tenant, sensor, executor, destination, credential reference, alert conditions and current revision using `netratel_sensors/get`. Check the separate approval with `review_target`.
2. Call `netratel_sensors/execution_authority` with `tenantId` and `sensorId`. This requires manage and read access. The REST equivalent is `GET /api/v2/tenants/{tenantId}/sensors/{sensorId}/execution-authority`. Check `ready`, `reason`, `currentAccount`, `credentialBound`, `delegated` and `separateFlowOwner`. Inspection performs no probe and reveals no saved identity, directory facts or credential values.
3. Restore legitimate missing permissions or approval first. A later revision of the same MCP policy can continue authorizing the same operation. Replacement policy IDs need a fresh review. If the wrong account was saved, sign in as the intended least-privileged owner with tenant read, manage and run access. Preview `rebind_authority` with the exact tenant, sensor and `data.expectedRevision`. After approval repeat with `confirm: true`. The REST equivalent is `POST /api/v2/tenants/{tenantId}/sensors/{sensorId}/execution-authority/rebind` with body `{"expectedRevision":4}`. The caller cannot supply another principal.
4. Leave `transferFlowAuthority` false to preserve the linked Flow owner. Set it true only after reviewing the intended Flow owner and connector permissions. The audit entry records `sensor.rebind` or `sensor.rebind_with_flow`. A stale revision requires a fresh inspection. The existing ID, retained evidence and approvals survive repair. A paused sensor stays paused. An MCP clone needs its own reviewed rebind before enabling.
5. If needed, resume with the new revision and verify three scheduled results in history after disconnecting. Inspect the result code and 24-hour coverage. A manual poll cannot clear a blocked schedule warning. A policy failure means monitoring is blocked and leaves the application outcome **Unknown**.

| Diagnostic | Check |
| --- | --- |
| `sensor_oauth_authority_unavailable`, `sensor_delegated_identity_unavailable` | Current directory grant and issuer-to-account mapping |
| `sensor_delegated_schedule_policy_required`, `sensor_delegated_schedule_policy_changed` | Environment, original operation, current group, scope, policy and revocation |
| `sensor_delegated_credential_unavailable` | Credential purpose, approved resource, owner, rotation, expiry or revocation |
| `sensor_tenant_permission_required`, `sensor_execution_secret_permission_required` | Current tenant grants on caller, execution account and credential |
| `sensor_probe_change_requires_rebind` | Reviewed ownership before redirecting a probe |
| `sensor_flow_authority_unavailable` | Published version, enabled Flow, execution account and connector grants |
| `sensor_target_policy_required`, `sensor_destination_prohibited` | Exact approval and address protections |
| `sensor_client_capability_required`, `sensor_client_unavailable` | Active enrollment and advertised capability for this tenant |

### Upgrade from earlier builds

Back up the database and coordinate the API worker upgrade across replicas. Apply `AddSensorFlowAuthority` through the normal migration path. Its nullable Flow owner fields initially inherit the existing owner. No account is promoted or rewritten automatically. Check previously edited sensors individually, especially those with scheduled **Unknown** rows despite a valid target approval. Earlier records with no saved MCP binding cannot retroactively identify the original OAuth client. Use explicit review and rebind where that delegation is required. Avoid mixed worker versions during transfer. Before rolling back, reconcile independent Flow owners or restore a consistent pre-upgrade backup. Older workers use one account for both operations.

## History and retention

Choose **1h**, **24h**, **7d**, **30d**, or **Custom range** in the sensor details. The displayed dates and times use UTC. A custom date-only range includes the entire final date. When times are supplied, the start is inclusive and the end is exclusive. **Apply** updates the charts and diagnostics together. **Cancel** discards the draft, and **Reset** restores the 24-hour preset. Refresh reanchors presets to the current time and keeps custom dates fixed.

Select an availability block or a duration bar to inspect its exact interval, coverage, poll outcomes, and duration statistics. Poll diagnostics loads the retained rows for that bucket, and **Older samples** pages inside it. Close the summary to continue using the filter. **Clear selection** restores diagnostics for the full history range.

Availability is the fraction of known scheduled results that are Up. Coverage is the fraction of eligible scheduled slots with a known result. Compressed schedule gaps contribute Unknown slots and have no corresponding diagnostic rows. Persisted Unknown polls and manual polls can appear in diagnostics. Paused periods have no eligible slots. Availability is unavailable when there are no known scheduled results.

The duration chart plots p95 total probe duration in milliseconds per bucket. **Latest**, **p50**, **p95**, and **Samples** use all completed successful scheduled polls with a valid total duration in the selected history range. Select a metric to see its definition and measurement window. TCP connect time, ICMP round-trip time, and certificate days remaining are separate readings in Poll diagnostics.

The PostgreSQL schema separates definitions, current results, immutable admitted poll identities, compressed missed slots, approvals, and audit entries. It indexes tenant and sensor history and limits the eligible range to 30 days. Raw rows default to 30 days and an operator can lower a tenant's retention through `Sensors:TenantRetentionDays`. Sensor audit retention is 90 days. Monitoring alert, flow, and incident evidence follow their existing retention rules.

## Size the polling budget

Use the optional `SensorStorePostgresTests.Bounded_scheduler_drains_a_synchronized_burst_and_fences_reassigned_work` test to measure PostgreSQL admission and completion on a disposable database. It aligns 64 initial slots across two tenants and eight synthetic targets, uses competing schedulers and feeds them simulated TCP results. The test reports elapsed time, throughput, test-process CPU time and peak working set. PostgreSQL resource use and actual network latency need separate measurements.

A starting point for a small two-replica trial is `Sensors:GlobalParallelism=8`, `Sensors:TenantParallelism=4`, `Sensors:TargetParallelism=2` and `Sensors:ServerParallelism=4` per replica. These are trial settings. Product defaults remain 32, 4, 2 and 8 respectively. Size against measured probe duration, the busiest tenant and the most frequently targeted endpoint. Sixty-four evenly staggered checks at 60-second intervals require about 1.07 completions per second. If every poll spends ten seconds waiting for its endpoint, eight slots can complete at most 0.8 per second. Lengthen the interval or reduce the workload before increasing concurrency. Check database headroom, missed slots and coverage after each change.

## Migrate scheduled HTTP GET jobs

1. Read the job's target, approved credentials, schedule, and incident routing. Decide which location actually needs to reach the endpoint.
2. Approve the matching target and create a paused HTTP sensor. Select its published flow and verify the support group approval in RatelDesk.
3. Run a test and check the redacted result. Enable the sensor and observe a known successful poll and bounded history.
4. Use a synthetic fixture to verify one incident after the breach threshold, no extra incident during continued failure, and separate occurrence identity after a recovery and second outage.
5. Manually disable the old schedule when the sensor is verified. Keep the job definition and history until you have completed owner acceptance.

## Upgrade and rollback

Back up PostgreSQL and keep the last verified distribution bundle. Apply the included migrations through the deployment's migration service before running API replicas with Sensors. Upgrade Clients independently and select only those that advertise the sensor protocol. Older Clients keep their current telemetry and job paths.

For rollback, pause active sensors and account for outstanding incident deliveries. Restore the verified API, Web, and tooling bundle and confirm the prior version against a backup in a disposable environment. Keep the sensor tables and their evidence intact unless restoring PostgreSQL from the pre-upgrade backup. Resume the old schedule manually only after checking the active incident and delivery state.

## Verify scheduled MCP authority in a disposable tenant

Run the native protocol regression from the repository root with a disposable Docker daemon and the pinned .NET SDK.

```sh
dotnet test --project src/NetRatel/NetRatel.Tests --filter-method NetRatel.Tests.Mcp.ReviewedMcpAccessProtocolTests.Native_sensors_keep_polling_after_disconnect_and_expose_revocation
```

The three cases exercise HTTP MCP with a signed OIDC group grant, HTTP MCP with an HTTP MCP credential, and a stdio subprocess with an API credential. They use isolated PostgreSQL databases and an HTTP fixture on a private interface. The HTTP transport uses an in-process test server. The stdio host calls a loopback development API. They replace the scheduler worker, keep the API process and database running, and check scheduled results independently of the MCP session. The synthetic connector verifies publication and authority only. Confirm actual delivery separately using the steps below.

For installed acceptance, record the MCP host OS and version, transport, credential type, executor OS and version, probe, target policy revision and Flow pin separately. Repeat on supported Windows, macOS and Linux hosts. Use a controlled HTTPS endpoint with a trusted certificate and repeat for Server and each supported enrolled Client. Record unsupported capabilities explicitly.

1. Obtain the operations and available executors through MCP. Review the exact target, then separately approve it with an authorized account. Test once and confirm no retained sample. Create the enabled sensor with the intended published Flow and thresholds.
2. Disconnect MCP. Collect at least three **Scheduled** successes from history. Renew the login, change only the linked Flow version and verify that the saved execution authority still passes inspection.
3. Disconnect again, restart the API and make a reviewed administrative change to the same policy that keeps its rights intact. Verify three more scheduled successes on the new revision. Keep poll IDs and UTC times for both revisions.
4. Withdraw one permission, group or credential on this disposable account. Check that a scheduled poll reports the corresponding **Unknown** reason, coverage falls and no application outage is inferred. Verify the repair audit and a new successful scheduled poll after restoring reviewed authority.

## Owner acceptance in a disposable tenant

For a first-use retest, start with zero matching target policies. Create one sensor each for HTTP, HTTPS, TCP, DNS, ICMP, and TLS using controlled fixtures. Repeat for **Server** and one enrolled **Client** that supports these probes. Use a 60-second interval and leave **Alerts** empty. For a public DNS fixture, begin with a blank resolver and select an eligible preset on **Review**. For an internal fixture, enter the custom resolver and its scope. Confirm the exact destination before using **Approve and test**. Look for HTTP status, TCP connect time, DNS answer count, ICMP round-trip time, and TLS certificate days remaining. Save and wait for scheduled DNS and ICMP samples in **Poll diagnostics**. Reopen the sensors and save a name change. Repeat the DNS check for the configured public site through the approved resolver.

1. Create a synthetic HTTP endpoint sensor for **Server** execution and a second private fixture sensor for one enrolled **Client**. For an isolation check, use a fixture the Server cannot reach.
2. Create the two sensors. On each, use **Test now** and confirm the result appears in the wizard. Check that history and Active alerts are empty. Enable both and check that ordinary polls fill history, availability, and latency under their selected locations.
3. Bind the server sensor's availability condition to a published alert flow with an approved RatelDesk support group. Switch the fixture to HTTP 503. After three known failures, record the occurrence, flow run, accepted incident, and assigned group. Keep the fixture failing and check that the IDs stay the same.
4. Restore HTTP 200. Confirm recovery after two known successes and verify that the existing RatelDesk ticket stays open. Switch back to HTTP 503 and verify a new occurrence and accepted incident.
5. Disconnect the selected Client. Confirm that freshness expires or the next poll records an unavailable executor. Check that current state is **Unknown** and that the last known result is still visible. Reconnect the Client and verify that fresh polls use its new session.
6. Check that a scoped operator in a second tenant cannot read or run either sensor. Keep the fixture configuration, poll IDs, timestamps, occurrence IDs, and confirmed incident receipts with the acceptance record.
