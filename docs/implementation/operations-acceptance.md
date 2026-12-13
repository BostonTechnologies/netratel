# Cluster, inventory and workspace acceptance

[Implementation PR](https://github.com/BostonTechnologies/netratel/pull/1107) · [Merge](https://github.com/BostonTechnologies/netratel/commit/f6507a091cb6a111f9d6939329c2c597d7cf05f1) · [Cluster operations](../operations/cluster.md) · [Inventory capacity and recovery](../client/software-inventory.md#capacity-and-recovery)

## Rendered workspaces

Chromium used synthetic tenants and job data. The fixture deliberately renders
escaped markup in the job documentation to check that untrusted content stays
inert. The version badge reflects the build before release allocation. The
cluster screenshots use a controlled stream to exercise chart gaps. Separate
integration tests use Akka.NET and PostgreSQL.

| Screen | Earlier build | Updated build |
| --- | --- | --- |
| Job detail | [Stacked sections](assets/operations/job-before.png) | [Desktop](assets/operations/job-1920-light.png) · [Laptop](assets/operations/job-1366-dark.png) · [Phone](assets/operations/job-390-dark.png) |
| Job definitions | [Earlier tree](assets/operations/definitions-before.png) | [Schedule summary and triggers](assets/operations/definitions-after.png) |
| Cluster | New workspace | [Desktop](assets/operations/cluster-1920-light.png) · [Laptop](assets/operations/cluster-1366-dark.png) · [Phone](assets/operations/cluster-390-dark.png) |
| Install & Update | [Earlier catalogue](assets/operations/catalogue-before.png) | [Catalogue](assets/operations/catalogue-after.png) · [Automation](assets/operations/automation.png) |
| Script Library | [Earlier toolbar](assets/operations/library-before.png) | [Toolbar and editor](assets/operations/library-after.png) |

The Job and Cluster checks compare the rendered page width with the available
parent content width within one CSS pixel. They also check for horizontal page
overflow. Both use the normal app shell, including the desktop navigation rail.
The Fleet heading occupied the same rectangle on Clients, Tenants, Install &
Update and Installed Software. At 1440 px the heading began at (276, 72.25).
At 390 px it began at (16, 72.25). The measured height was 27.5 px in both cases.

## Disposable API and database

The standalone API checks restrict snapshots, history and streaming to
interactive instance administrators. The clustered fixture runs separate
API hosts and real actor systems with distinct loopback ports in one process.
It observes two members, joins a third, then checks the original pair after
a graceful leave. This exercises membership and the shared pulse exchange.
The processes share the test runner's CPU and memory. Independent host
utilization, physical network partitions, mixed binary upgrade, persistent
ingress routing and owner deployment acceptance require separate checks.

The Web gateway also forwarded a controlled event stream incrementally.
A loopback upstream withheld its second frame until the consumer had read
the first through the running Web/YARP application. Frames arrived at
1.104 s and 2.124 s with the correct event-stream content type and cache
directives. This isolates proxy buffering from the separate authenticated
API test. An owner's external ingress still needs its own acceptance.

## Inventory workload

The test ran on a Linux x64 development host with a four-core cgroup quota,
16 GiB memory limit and 32 GiB workspace disk. The test driver and API shared
a .NET 10 process. PostgreSQL 16 ran in a separate disposable container with
100 connections and three reserved slots. Compiles and other checks shared
the host. Results are observations from a development environment.

Each tier spread simulated agents evenly across ten tenants. Half submitted
Windows registry metadata and half Linux package metadata. Eight concurrent
senders uploaded 110 packages in two chunks, reversing the order for one
quarter of scans and replaying one chunk per agent. The run verified the
installation and change counts after background publication. Connection,
lock and queue peaks were sampled and can miss short spikes.


The first two tiers ran on the development build before adding the pressure
feedback and the manual probe. The largest tier included those changes.
These runs preceded a correction to the rejection path for a wrong-tenant
replay. No run changed the server connection limit. Each is one batch,
followed by repeated idle requests. The clock starts after seeding and
stops after the idle rounds. Scan throughput includes draining the queue
and excludes the idle rounds.

| Agents | Seconds | Idle requests | Scans/s | Peak queued or finalizing | Peak staged MiB | Peak sessions | Peak lock waiters | Retry responses | Process CPU seconds | Peak process MiB |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 | 78.2 | 3,000 | 14.23 | 140 | 3.81 | 20 | 6 | 0 | 111.7 | 548.9 |
| 2,000 | 227.2 | 6,000 | 10.40 | 137 | 3.76 | 24 | 6 | 0 | 218.0 | 567.2 |
| 5,000 | 782.2 | 20,000 | 7.95 | 348 | 9.49 | 25 | 7 | 3 | 580.5 | 611.7 |

### Latency in milliseconds

The claim clock starts with the first authenticated work request. Chunk
times include replays and any server-directed backoff. Completion runs
from the start of uploads until a half-second sampler first observes the
published scan. It includes upload, queueing and reconciliation.

| Agents | Phase | Requests or scans | p50 | p95 | p99 |
| ---: | --- | ---: | ---: | ---: | ---: |
| 1,000 | Claim | 1,000 | 60.71 | 184.17 | 392.04 |
| 1,000 | Chunk | 3,000 | 119.76 | 331.59 | 550.26 |
| 1,000 | Observed completion | 1,000 | 6,947.92 | 15,149.14 | 15,761.06 |
| 1,000 | Idle | 3,000 | 15.46 | 42.17 | 82.97 |
| 2,000 | Claim | 2,000 | 91.99 | 248.76 | 440.36 |
| 2,000 | Chunk | 6,000 | 178.53 | 470.21 | 715.29 |
| 2,000 | Observed completion | 2,000 | 7,067.86 | 15,471.32 | 17,205.60 |
| 2,000 | Idle | 6,000 | 29.94 | 106.02 | 329.82 |
| 5,000 | Claim | 5,000 | 119.96 | 309.92 | 535.37 |
| 5,000 | Chunk | 15,000 | 225.79 | 585.49 | 857.13 |
| 5,000 | Observed completion | 5,000 | 16,854.28 | 48,107.84 | 51,240.06 |
| 5,000 | Idle | 20,000 | 45.52 | 142.19 | 233.70 |
| 5,000 | Manual request to claim | 20 | 14,261.76 | 14,888.96 | 15,104.91 |

### Interpretation

At 5,000 agents PostgreSQL reached 362.4 MiB on disk. The sample left 72
ordinary connection slots free at peak observed use. Process CPU includes
the manual probe and excludes the separate database. At the largest tier
the full test took 16 min 33 s, including fixture creation and cleanup.
All 550,000 installations and 550,000 first-seen changes were counted after
the queue drained. Three requests retried. The long completion tail and
seven simultaneous lock waiters warrant monitoring admission contention,
worker throughput and queue age during a sustained deployment test.

All idle p95s met the proposed 250 ms target. For manual refresh the driver
requested new durable work for 20 agents, read the presence hint on a
15-second cadence and made an authenticated claim. The p95 was under 15 s.
This tests the server hint and claim. Actual gRPC delivery, client scheduling
and WAN latency remain outside this probe. Keep 30 s as a provisional
connected-client target. Offline and fallback-only clients can take longer.

The upgraded idle fallback of 144–180 s implies about 31 requests/s at
5,000 continuously idle clients if uniformly spread, versus about 833/s
at a six-second average. This is a cadence estimate. There was no paired
old-client throughput benchmark. The exercise did not maintain 5,000
concurrent sockets, run native upgrades across platforms, or establish
sustained fleet capacity under competing workloads. Repeat with the owner's
pool budget, realistic package sizes, background workloads and ingress.
A historical SQLSTATE 53300 does not identify a single cause.

## Larger inventories

The corrected branch also ran three batches with larger package lists. All
used ten tenants, eight senders, authenticated requests and the same replay
and reordering pattern. Host contention was lower than during the earlier 5,000-agent
run. Comparing absolute speeds across these batches would mix hardware
contention with the change in workload.

| Agents | Packages per scan | Idle rounds | Scans/s | Peak queue | Peak staging MiB | Sessions | Lock waiters | Retries | CPU seconds | Peak process MiB | Database MiB | Workload seconds |
| ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| 1,000 | 500 | 50 | 12.65 | 26 | 3.51 | 19 | 7 | 0 | 309.3 | 586.0 | 362.7 | 179.5 |
| 200 | 2,000 | 5 | 3.48 | 15 | 8.93 | 18 | 7 | 0 | 97.7 | 569.5 | 294.4 | 59.2 |
| 5,000 | 500 | 20 | 14.68 | 94 | 12.06 | 21 | 7 | 0 | 785.7 | 635.6 | 1624.1 | 497.4 |

| Agents | Packages per scan | Phase | Samples | p50 ms | p95 ms | p99 ms |
| ---: | ---: | --- | ---: | ---: | ---: | ---: |
| 1,000 | 500 | Claim | 1,000 | 31.11 | 64.99 | 111.57 |
| 1,000 | 500 | Chunk | 6,000 | 93.04 | 174.50 | 223.21 |
| 1,000 | 500 | Observed completion | 1,000 | 1,831.36 | 2,630.11 | 2,980.39 |
| 1,000 | 500 | Idle | 50,000 | 12.00 | 33.19 | 57.83 |
| 1,000 | 500 | Manual request to claim | 20 | 15,244.12 | 15,324.96 | 15,342.70 |
| 200 | 2,000 | Claim | 200 | 29.68 | 110.55 | 523.27 |
| 200 | 2,000 | Chunk | 4,200 | 89.85 | 183.35 | 232.18 |
| 200 | 2,000 | Observed completion | 200 | 3,826.24 | 5,673.85 | 6,174.89 |
| 200 | 2,000 | Idle | 1,000 | 9.80 | 19.21 | 23.00 |
| 200 | 2,000 | Manual request to claim | 20 | 14,937.38 | 15,005.35 | 15,037.31 |
| 5,000 | 500 | Claim | 5,000 | 27.34 | 50.14 | 76.53 |
| 5,000 | 500 | Chunk | 30,000 | 85.02 | 138.36 | 181.16 |
| 5,000 | 500 | Observed completion | 5,000 | 4,551.60 | 7,419.00 | 9,218.82 |
| 5,000 | 500 | Idle | 100,000 | 10.32 | 21.61 | 35.66 |
| 5,000 | 500 | Manual request to claim | 20 | 14,905.62 | 14,969.81 | 15,048.09 |

The last run took 9 min 32 s including setup, manual checks and cleanup.
The driver verified 2,500,000 installation and 2,500,000 change records,
followed by 100,000 idle requests across 20 rounds. This is a bounded
endurance exercise at eight concurrent senders. There was no multi-day
soak or 5,000-connection run. See the [operator runbook](../client/software-inventory.md#capacity-and-recovery)
before extrapolating to a deployment.

## Checks and corrections

[PR validation](https://github.com/BostonTechnologies/netratel/actions/runs/49127621719) · [CodeQL](https://github.com/BostonTechnologies/netratel/actions/runs/49127616561) · [Review record](https://github.com/BostonTechnologies/netratel/pull/1107#issuecomment-7674883274)

- The [first validation](https://github.com/BostonTechnologies/netratel/actions/runs/49124046002) caught a tenant replay throwing when the agent lock found no matching row. The corrected upload path rejects that replay, disposes the transaction and preserves the tenant boundary. The 28 focused inventory checks passed, including a separate writer holding the agent lock during idle discovery, admission recovery and exact replay.
- Both that run and the [next validation](https://github.com/BostonTechnologies/netratel/actions/runs/49125903241) also identified nine exact migration-history comparisons missing the new entry. The correction adds the specific migration ID to the expected sequences. Existing ordering, pending, ownership and preservation assertions remain in force. All 15 focused PostgreSQL cases passed after that correction.
- Four API and OpenAPI tests passed, including standalone diagnostics and the three-member lifecycle. Both open streams closed when the administrator's authorization revision changed.
- The focused component selection passed 66 tests. Chromium passed eight Jobs and Cluster workspace checks and 19 Fleet, restricted-access and Script Library tests. The automation checks included unsaved changes, pending and failed saves, cancellation and focus restoration. Opening retention shows a preview action without issuing cleanup.
- An additional browser selection passed 29 of 31 during concurrent workload generation. Two Monitoring checks reached the five-second limit for 100 rendered rows. All ten Monitoring checks passed after isolating the class from load generation, with unchanged timeouts and assertions.
- The observations use synthetic test tenants. No persistent owner environment was changed.
