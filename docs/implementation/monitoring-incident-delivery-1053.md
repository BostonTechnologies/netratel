# Monitoring incident delivery implementation

The investigation used NetRatel beta.34 at `12850ecf`. The implementation started at `d56be17`, which includes the orchestration changes from #1054. The RatelDesk receiver review used `10cff9bc`. The source and test fixtures in this change require no production configuration or data changes. [Tracking issue #1053](https://github.com/BostonTechnologies/netratel/issues/1053) · [Architecture decision](../adr/0010-stable-monitoring-incident-delivery.md)

## Findings and changes

| Area | Evidence and implementation |
| --- | --- |
| Flow lifecycle | The baseline stored a fixed publication ID in every rule. A newer publication left the rule on the old destination. A new follow-active binding resolves the approved version when the occurrence is committed. Unchanged saves and execution-equivalent publications retain their versions. A layout edit can advance the draft revision. |
| Connector lifecycle | A display-name edit previously advanced the connector revision and cleared readiness. Cosmetic writes now retain the approved semantic revision. Paired credential rollover can use an equivalent verified grant, including the receiver instance, source namespace, tenant mapping, issuer and allowed scopes. A different connector requires a reviewed draft change. |
| Receiver readiness | Probing and verification have distinct effects. The reconciler leases due enabled connectors from PostgreSQL and shares its write fence with explicit verification. It persists diagnostics and the last verified observation, and retries temporary failures with bounds and jitter. Runtime admission still checks current authorization. An explicitly disabled connector requires an operator decision. |
| Monitoring authority | A route edit previously attributed execution to the editor. Rule saves now retain the approved principal and credential, revalidate both for a changed route, and audit the editor and before/after authority. Authority transfers require an explicit request. |
| Delivery evidence | The baseline could reject a legitimate queued event after its telemetry stream ended. Authenticated occurrence commits now retain proof tied to their immutable event. Retry still checks current revocation and operator dispositions. Receiver preparation retries are action-scoped. Uncertain sends reconcile on their original key, namespace and fingerprint. |
| Management and health | REST, CLI and MCP expose schema-two draft management, guarded connector changes, dependency impact, readiness, effective binding and delivery health. The failed-delivery page shows historical and current Flow versions and a tenant-authorized route-health summary. |

The reproduced baseline failures included a later publication leaving a normal route on its earlier version, an unchanged save incrementing the draft revision, a cosmetic connector rename invalidating the approved revision, and a telemetry disconnect after Flow handoff preventing an admitted occurrence from creating its incident. The existing read-only receiver test also demonstrates that successful probing alone cannot supply persisted readiness. The three investigated outstanding examples failed upstream of incident creation. The historical worklist cannot establish a delivery failure rate.

## Upgrade, verification and rollback

Apply the standard PostgreSQL migrations to add readiness scheduling and diagnostics. Existing version-only rules keep their effective binding. Read `flow_binding` to discover each exact persisted parent and the candidate active version. Confirm `follow_active` only for reviewed rules and verify their thresholds, evaluation revision and saved authority. A reviewed rule save can restore the previous pin. Pending admitted occurrences, historical records and receiver receipts retain their existing identity. [Monitoring migration](../operations/MONITORING.md#review-an-existing-version-pin)

Use `connector_impact` to inventory affected Flow versions, monitoring rules, sensor conditions, execution triggers, action groups and visible pending or uncertain actions before replacing a connector. Stage selected draft actions with reviewed Flow and connector revisions. Validate the queue and template before publishing. Publishing one Flow atomically advances its active pointer for future occurrences. Coordinate a replacement affecting several Flows by reviewing and publishing each draft before retiring the original connector. Review fixed monitoring pins and sensor conditions individually. Emergency revocation remains immediate. [Flow operations](../operations/FLOWS.md)

Authenticated monitoring handoff uses up to eight claims and a 24-hour age limit. Earlier proof-less handoff keeps its 15-minute age limit. Incident sends use at most five create attempts, bounded by the original acceptance window and a 24-hour sender horizon. Preparation retries have their own bounded run budget and leave the actual create-attempt count intact. An uncertain final attempt can still require read-only receipt reconciliation.

## Verification

- The focused NetRatel run passed 418 backend tests. It included PostgreSQL Flow publication, occurrence admission, connector checks and action delivery, plus MCP schema discovery, schema-two round trips and two-tenant operation authorization. The follow-up PostgreSQL run passed six cases, including a real upgrade from the beta.34 migration head with a saved version pin, execution authority and connector revisions.
- The Blazor run passed 109 Flow and Monitoring component tests, including the historical-version label and read-only connector probe. Both authenticated OpenAPI inventory tests passed.
- The RatelDesk contract and receiver run passed 57 of 58 cases on its first pass. The PostgreSQL multi-process scenario timed out waiting for a third listener. Isolated reruns of the process-restart scenario passed for both PostgreSQL and SQLite. The distinct receiver cases all passed across the runs.
- The targeted .NET build, 264 release-contract tests, product-version and layout checks, changed-file whitespace check, PostgreSQL configuration check, disclosure gate and Gitleaks scan passed. Slopwatch reported zero new findings. The NetRatel API dependency audit found no reported vulnerable packages.

## Acceptance remaining

The owner-lab procedure covers two independent tenants, controlled CPU and disk events, sensor events, equivalent maintenance, receiver response loss, restart and failover, expected authorization denials, and a 48–72-hour soak with receipt reconciliation. Source-level checks and synthetic fixtures cannot establish that the deployed tenant mappings and approved execution identities pass these cases. [Owner-lab acceptance](../operations/monitoring-incident-acceptance.md)

Connector impact review is an explicit operation. Pairing disable and delete endpoints still permit authorized immediate mutation. Replacement coordinates multiple affected Flows through reviewed drafts and individual publications. Historical connector revisions with no trustworthy semantic baseline remain blocked until reviewed. The existing staged path uses a disabled Flow and explicit enablement. [Architecture decision](../adr/0010-stable-monitoring-incident-delivery.md)
