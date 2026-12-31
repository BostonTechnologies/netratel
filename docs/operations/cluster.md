# Cluster operations

Open **Settings → Cluster** or use **Cluster** in the mobile overflow menu.
Only an interactive instance administrator can open this read-only view. The
API checks that account again before sending each live frame. Tenant permissions,
integration credentials and MCP service identities do not grant access.

## Reading the workspace

- **API readiness** counts fresh, ready API processes. In clustered mode a
  process must also be a reachable Up member. Compare reporting and desired
  counts. A ready API can still depend on a single database or gateway.
- Select or focus a replica to inspect its runtime and private relay. The
  inspection follows that logical replica across changes of process. A change of
  incarnation is recorded in the event list. An older member can appear in the
  Akka view without reporting runtime data.
- Choose a metric and a 15-minute, one-hour or one-day range. Hover, tap or
  focus the legend and use the arrow keys. Escape clears the cursor. Lines stop
  at missing observations. For large deployments the chart includes the
  selected replica and up to seven peers.
- Pause closes the subscription. Refresh while paused reads one snapshot.
  Resume resynchronizes with the serving API. Hiding the tab suspends streaming. Returning to a live tab requests fresh history. Check the UTC timestamps after
  a disconnect. An observation older than 30 seconds is stale.
- Read running jobs, flows, support edges and queue counts once per database.
  Local execution and gateway lease counts describe the selected process.
  During failover a socket and a durable ownership record can differ. Inventory
  counters for retries, rejections and database errors restart with the process.

## Where the numbers come from

| Measurement | Source and limits |
| --- | --- |
| Members, leader, roles, seen-by and reachability | The serving Akka.NET member's current state. Seen-by is a convergence observation. Local mode has no distributed membership. The shard count covers the first available local region that responds. |
| Readiness and version | Registered service health checks, database round trip, assembly version and build metadata. CPU is process time divided by elapsed time and visible logical processors. The aggregate weights by processors. |
| Memory and network | Process working set and managed heap. Linux cgroup v2 memory ceiling when readable. Interface totals cover the visible network namespace. The platform does not assume access to host storage or host counters. |
| API latency | p95 of up to 2,048 recent completed requests in the sampling period. Missing samples stay unavailable. |
| Gateway, jobs and remote support | Local authentication leases, execution registry and relay counters. Recent forwarding is evidence of traffic in the last minute. An idle configured route gives no connectivity guarantee. |
| Ingress, Web and MCP | Current Web gateway configuration. External availability, Web replica count and upstream load-balancer health require separate observation. |
| Database | A pooled round trip per API. Npgsql metrics aggregate process pools. Server-wide client sessions and reserved slots come from PostgreSQL. Lock waits and active queries over 30 seconds are limited to this database and the statistics visible to the application role. |
| Recovery and redundancy | PostgreSQL recovery mode, WAL level, visible replication connections and reported replay lag. A replication connection alone does not establish synchronous durability or automatic failover. Independently verify backups. |
| Inventory | Shared staging and pending work, plus rates and limits for the selected replica. See [inventory capacity](../client/software-inventory.md#capacity-and-recovery). |

The API samples once per process about every eight seconds. Database diagnostics
run about every 40 seconds. The unlogged pulse table contains only the latest
sample per replica in the database and expires rows after ten minutes. A
database restart can clear it. No tenant names, package contents, SQL texts,
private peer addresses or credentials are sent. Database diagnostics can be
unavailable even when the local process is reporting.

History stays in each observer's memory. The buffers retain up to 16,000 recent
points, 100,000 minute points and 100 transitions. The latest 32 transitions
are sent. A snapshot covers up to 128 replicas and 12,000 chart points, so the
visible horizon shortens for large clusters. A new observer starts with empty
history. A reconnect can switch observers. Transitions shorter than a sample
period can be missed.

The Web server consumes authenticated `GET /api/v1/cluster/stream` events and
`GET /api/v1/cluster/snapshot` through its normal API client. Both accept
`minutes=15`, `60` or `1440`. The first frame and frames after sequence gaps
include history. At most 64 subscribers per observer receive the latest frame
with no unbounded per-user backlog. Web clients use the existing interactive
Blazor circuit. Follow the [Web gateway guide](../deployment/web-gateway.md)
for WebSocket upgrades and SSE timeouts. Keep Akka and private relay ports
internal. No management or fault-injection controls are exposed.

## Deployment inputs

Apply the one-shot migration first. The dashboard discovers topology from
the running application. To supply information the observer cannot discover,
set these optional API environment variables and restart the replica.

| Variable | Meaning |
| --- | --- |
| `ClusterOperations__ExpectedReplicas` | Positive desired API count |
| `ClusterOperations__DesiredVersion` | Desired application version for comparison |
| `ClusterOperations__ImageDigest` | Actual sha256 digest injected for this replica |
| `ClusterOperations__ReplicaId` | Stable, unique local-mode identity when the default is unsuitable |

Use the same actor system name and deployment mode within a cluster. The
logical ID is hashed. Changing the advertised Akka address changes this ID.
An explicitly supplied version or digest is deployment metadata. Independently
verify the deployed image against the published digest before upgrade.

## Read from an agent

Use **Server-level access** to grant `mcp.cluster.read` to an instance role
and explicitly to the account's integration credential. Approve an **Observability**
policy for the required operations on **Server / instance**. HTTP MCP requires
`netratel.mcp.observe` and Operator, or its mapped equivalent. Use the normal
[HTTP MCP setup](../mcp-http/setup.md) or [CLI and stdio setup](../integrations/README.md).
Tenant grants, restricted resource assignments and discovery alone cannot
authorize these reads. Existing catalog synchronization does not add this
permission. No credential gains interactive dashboard, execution or desktop access.

See the [exact discovery schema](../evidence/cluster/netratel_cluster.json) captured from a fresh STDIO session.
Call `netratel_cluster` with `operation` and a closed `request` object. Use
`{}` for overview. All other requests wrap the fields below in `data`.
For example, call `{"operation":"nodes","request":{"data":{"limit":4}}}`.
The direct API adapter is `POST /api/v2/mcp/operator/application/netratel_cluster/{operation}`
with body `{"request":{...}}`. The CLI equivalent is `netratel cluster nodes --body '{"limit":4}'`.
Use hyphens in CLI subcommands. Obtain the exact JSON Schema from
`netratel_capabilities/schema` with tool and operation after reconnecting.

| Operation | Request fields and result |
| --- | --- |
| `overview` | No fields. Desired, observed, fresh, healthy, unreachable, version drift and database availability |
| `nodes` | Page of process, version, readiness and network samples |
| `node` | Required `nodeId` from nodes. One full replica observation |
| `akka` | Page of members, reachability, roles, leadership and available local region counts |
| `database` | Page of process pools plus one shared database observation. Check standby and replication separately from failover |
| `workloads` | Page of local jobs, leases, relay and support counters plus shared running jobs, flows and live edges |
| `inventory` | Page of workers, throughput, retries and capacity plus shared queue age, depth and bytes |
| `events` | Page of newest transitions. Optional `attention`, `fromUtc` inclusive and `toExclusiveUtc` exclusive |
| `metrics_query` | Page of sample means per node. Required `fromUtc`, `toExclusiveUtc` (up to 24 hours) and `metrics` (distinct subset of cpu, memory, latency, databaseMs, agents, databaseBytes, networkRx). Optional `bucketSeconds` 1–86400, default 1 |
| `stream_window` | Required `observer`, `incarnation` and `afterSequence` from the last response. Optional `seconds` 1–10, default 10. Waits for at most one update, returns a summary, and rechecks access before delivery |

Page operations accept optional `nodeId`, `skip` (0–12000) and `limit`
(1–8, default 8). Follow `nextSkip` with fixed filters. Each call reads
the latest dashboard observation. Check observer, incarnation and sequence
across pages. Restart the range on observer change or `resync`. A timed-out
unchanged window has `changed: false`. Cancel the call to release a subscriber.
Missing buckets indicate gaps. Null means unavailable. Metrics use the same
observer-local 15, 60 or 1440 minute history as the chart, chosen by start
time. Review the oldest retained time and source limits before comparing.
Never sum database bytes or shared counts across replicas.

## Upgrading an Akka cluster

The first upgrade from Akka.NET 1.5 to 1.6 changes the Remote Support session wire format. Schedule downtime for the API pool. A rolling upgrade that mixes these two API generations in one cluster is unsupported. Local mode needs only the normal single-instance restart. Existing Clients use the same gateway protocol.

1. Record the running image digests, actor system name, seed addresses and roles. Obtain the new and prior verified bundles using [release installation](../../release/INSTALL.md). Check the supported database rollback path and take a consistent backup of PostgreSQL, configuration and keys.
2. Stop new admissions, drain jobs and end Remote Support sessions. Remove the API nodes from ingress and stop every old API. Keep remoting on the private network with the existing `akka.tcp` seed addresses.
3. Follow the [self-hosted upgrade steps](../deployment/SELF_HOSTING.md#6-restart-upgrade-and-troubleshoot). Start the new seed nodes and remaining APIs on the same version. The Akka change itself requires no database migration or durable DData store conversion in the supplied topology.
4. Before restoring traffic, verify a single leader, all expected members reachable and Up, fresh ready API reports, and database connectivity. Check logs for serializer, shard and join failures. Verify a test Client heartbeat and telemetry, then open and close a synthetic Remote Support session through separate replicas. A normal leave exits with code 0, a downed member with 3 and a failed cluster join with 4. Check supervisor restart policies accordingly.
5. If membership fails to converge, remote asks fail, or ownership is inconsistent, keep ingress drained. Stop every new API, restore the prior matched bundle and configuration, and restore the consistent database backup if schema compatibility requires it. Reconcile any writes since the backup before admitting traffic. Repeat the same checks on the restored pool.

## Two-node gateway acceptance for the next beta

Run this exercise in a disposable two-API cluster with a shared PostgreSQL
database. Use a private test ingress and synthetic tenants A and B. Keep a
separate administration path to restore connectivity. Never inject faults
into a production instance. Start with the [gateway deployment checks](../client/GATEWAY_CONNECTIVITY_HARDENING.md)
and the [Client retry contract](../client/CLIENT_OUTAGE_RESILIENCE.md#retry-contract).

Record the candidate commit, image digests, Client versions, platform, UTC
timestamps and restart counts. Use Windows x64, glibc Linux x64 and Alpine
musl x64 with the [supported prerequisites](../deployment/SUPPORTED_PLATFORMS.md).
Keep one previous-beta Client during the coordinated upgrade. Exercise rolling restarts only within the same API generation. Repeat the healthy
case with an upgraded Client on the previous API in a separate fixture.
Keep TLS, token validation, enrollment and tenant permissions enabled.

1. **Establish a baseline.** Wait for two reachable Up members and two ready
   APIs. On each Client, observe an acknowledged heartbeat and at least two
   new telemetry samples. Start a CPU rule for a test device. Record its
   evidence stream, connection epoch and cursor before and after each step.
   Confirm tenant B cannot read A's logs, evidence or devices. Use a benign
   test task with a known terminal result for reconciliation.
2. **Exercise the database dependency.** Use the lab database proxy to
   delay only API A's connections beyond the three-second heartbeat budget,
   then interrupt A's database path across two reconciliation cycles. Leave
   B and the database running. Separate connection waits from server lock
   waits using pool metrics, database activity and the Cluster view. Look
   for a bounded unavailable response and a deferred reconciliation signal.
   Readiness may drop. The process must survive without overlapping retries.
   Restore the path. Check recovery and a single terminal projection of the
   pending result. A cycle has a 20-second deadline and waits 30, 60, then
   120 seconds plus 0–10 seconds of jitter after successive failures.
3. **Lose a replica.** With a Client connected to A, stop A without draining
   it. Keep B, ingress and PostgreSQL available. Measure from the last ACK
   through detection, backoff and first acknowledged heartbeat on B. Verify
   exactly one effective owner with a higher epoch. Bring A back and release
   any delayed old traffic. The prior heartbeat or close must neither revive
   the old owner nor clear the new one. Repeat with the nodes reversed and
   then with an orderly rolling restart. Record membership convergence and
   any time neither node can serve the request.
4. **Interrupt only Telemetry V2.** In the test proxy, isolate the telemetry
   RPC from presence. Delay a registration response for six seconds, then
   drop a snapshot response after the server commits. Restore traffic and
   allow the Client to reconnect automatically. Verify presence heartbeats
   continue under the same owner, the replacement registration can advance
   the durable cursor and a late close cannot retire it. Check a valid sample
   after losing the serving replica as well. If the proxy cannot target a
   single response, mark that case unverified.
5. **Check diagnostics.** In Fleet live logs and history, filter Gateway
   and SoftwareInventory by Error. A standalone capability interruption must
   remain visible with its correlation, epoch, last heartbeat ACK age and
   retry state. Repeat the interruption within 30 seconds and inspect the
   suppressed count. A planned stop must not produce one error per child.
   Check that a successful heartbeat reports presence recovery and each
   affected capability reports recovery only after its own admission or
   receipt. Check two normal renewals. Record unexpected cancellations
   separately. Never retain raw headers, tokens, passwords or payloads.

### Reading the results

Compare the `akka_presence_stage_duration` histogram in milliseconds for
region lookup failures, route duration, queue age and persistence completion.
These timings overlap. They cannot be added to obtain end-to-end latency.
Correlate gateway failure logs with membership counts and database pressure.
A connection timeout alone cannot identify pool exhaustion or SQLSTATE 53300.

Use a sequenced synthetic sample source or a test recorder on the two ends.
For each epoch report sent, confirmed, persisted, missing, duplicate and
replayed sequences, including the final in-flight sample. Compare the
committed cursor and state revision before attributing loss. A missing ACK
can mean the write committed. Telemetry uses one outstanding frame shared
with service inventory. It consumes a sequence before sending, never replays
a frame after an ambiguous failure and can leave gaps. A fresh presence
epoch starts a new sequence. Report unavailable evidence as unknown.
The separate software inventory outbox retains its existing acknowledgement
and replay rules.

Telemetry waits up to 30 seconds for a response, then retries independently
with 20 percent jitter on exponential delays starting at one second and
capped at 30 seconds. A normal first presence retry waits one to two seconds
after failure, with up to 30 seconds for each authentication and admission
attempt by default. Include the negotiated heartbeat watchdog, cleanup and
any longer outage or Retry-After window when evaluating elapsed time.
A database outage, missing quorum, unavailable identity provider or broken
ingress can prevent recovery. Restore each fault before the next step.
Record pass, fail or unverified per platform and step. Stop on any isolation
failure, conflicting ownership, repeated side effect or unexpected restart.
