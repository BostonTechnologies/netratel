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
