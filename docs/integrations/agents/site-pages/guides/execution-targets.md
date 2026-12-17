---
title: Job execution targets and request history
description: Preview exact execution targets, verify node results and find scoped request history.
---

Review a job's target plan before activation or execution. An execution group resolves a tenant-scoped set of Clients using its configured selectors. Verify membership and the resolved node count before approving a run. Multi-node runs retain a separate outcome and output for each node.

| Task | MCP surface to inspect |
| --- | --- |
| Find execution groups | `netratel_execution_groups` |
| Inspect or preview target plans | `netratel_job_targets` |
| Review recurring schedules | `netratel_jobs/schedule_get`, `schedule_preview` and `schedule_occurrences` |
| Reconcile an execution | `netratel_job_runs/get`, `nodes`, `node_steps` and `node_logs` |
| Inspect request history | `netratel_requests/list` and `get` |

The **Requests** workspace pages authorized history. Apply search and status filters in the workspace before navigating pages. An automation request and its downstream run have separate outcomes. Preserve the request and run IDs if a result is pending. Check returned status before proposing a retry.

Use [Jobs and schedules](https://netratel.bostec.co.za/docs/guides/jobs/) for job setup and [Tenant secrets and credentials](https://netratel.bostec.co.za/docs/guides/secrets-and-credentials/) for deployment-specific credential support.
