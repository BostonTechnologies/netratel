# NetRatel agent capability map

The release source and selected deployment determine which operations the harness can use. Inspect `netratel_capabilities/schema` on the connected host before constructing a request. Tenant authorization, caller permissions, matching operator policy and current runtime support remain independent checks.

| Operator workflow | Product surface | Agent workflow |
| --- | --- | --- |
| Recent client evidence | Client telemetry **Live** dashboard | HTTP MCP `netratel_client_telemetry/snapshot` and `stream_window`; estate `netratel_telemetry/overview` has separate admission |
| Retained metrics and watched services | **Monitoring → Metrics**, telemetry **History**, tenant **Metrics** settings | CLI `monitoring metrics-*`; HTTP/stdio MCP `netratel_monitoring/metrics_catalog`, `metrics_query` and `metrics_status`. Configuration inspection and writes require additional authority |
| Synthetic checks | **Monitoring → Sensors** with Server or compatible Client execution | CLI `sensors`; HTTP/stdio MCP `netratel_sensors`. Separate read, run, manage and destination-policy permissions |
| Alert and delivery evidence | Monitoring occurrences, immutable Flow versions and RatelDesk delivery history | `netratel_monitoring`, `netratel_flows/versions`, `run`, `incident_deliveries` and `incident_delivery`. Reconcile receipt before an eligible, reviewed resolution |
| Execution targets and schedules | Job execution groups, exact nodes, recurrence and Requests history | `netratel_execution_groups`, `netratel_job_targets`, `netratel_jobs/schedule_*`, `netratel_job_runs` and `netratel_requests`. Review the node and aggregate states |
| Fleet and services | Native Client data, Installed Software and Services | `netratel_clients`, `netratel_software`, `netratel_services`, `netratel_onboarding`. Read inventory before any approved refresh or lifecycle action |
| Vault and execution accounts | Tenant secrets, provider metadata, saved profiles and protected inputs | `netratel_secrets` metadata reads; operation-specific profile and secret-use admission applies when executing. Preview account switching requires compatible Clients |
| Third-party access | Integration Credentials and MCP Policies | HTTP MCP discovery and `netratel_access` scoped receipt reads. Credential creation and policy edits use the supported reviewed workflow. Native stdio and CLI use separate API-purpose access |
| Desktop readiness | Fleet, V2 readiness, computer use and attended V3 preview | V2 and computer-use use separate catalog tools. V3 view and optional control use the supported attended browser canary |
| API discovery | Grouped Scalar reference at `/api/docs/` | Use the API version on that installation. Compare current MCP schema and client discovery after reconnect |

The deployed HTTP host checked for this work was `0.1.7-beta.24` (`e3fd75ccc0280f0e5b23c1a21559acfab6ae5df9`). The public `0.1.7-beta.26` tag (`123f9d223140b6c9b0f3b52d33068b07414da779`) was reviewed for newer agent-access UX and the attended control canary. The subsequently merged incident recovery fix is tracked in [#988](https://github.com/BostonTechnologies/netratel/pull/988). Reverify inclusion in a published build before updating versionless guidance.

Sources: [Monitoring](../../operations/MONITORING.md), [Sensors](../../operations/SENSORS.md), [CLI and MCP](../CLI_AND_MCP.md), [HTTP MCP setup](../../mcp-http/setup.md), [Flows](../../operations/FLOWS.md) and [Secrets](../../operations/SECRETS.md).
