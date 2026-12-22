---
name: netratel-automation-delivery
description: "Inspect NetRatel jobs, schedules, execution targets, node outcomes and associated request history."
metadata:
  version: "1.1.0"
  subagent: netratel-automation-operator
---

Use the selected NetRatel connection and the user-authorized tenant or target. Check the live tool catalog and operation schema. Start with read-only evidence, and follow a separately approved change workflow when the user expressly requests a mutation.

- Use `netratel_jobs`, `netratel_scripts` and `netratel_requests` for exact tenant-owned records. Discover parameter contracts and current revisions. Keep scoped request pages bounded.
- Inspect execution groups in `netratel_execution_groups` and use the applicable `netratel_job_targets` preview to verify the resolved Clients. Use schedule read/preview operations to check future occurrences and effective inputs.
- Follow `netratel_job_runs` to steps and per-node logs. A request acceptance, logical run and its node results are separate observations. Keep IDs, UTC timestamps and safe correlation references.
- Saved execution identities require a permitted credential profile and compatible Client. Use profile metadata and authorization only; avoid returning secret contents. Do not submit a remediation command as a troubleshooting read.
- Before any explicitly requested job or schedule change, review target and inputs, preserve the revision and public mutation contract, and verify the accepted result. Reconcile uncertain delivery before retrying.

Summarize the exact target plan, request and run IDs, per-node evidence, failures and any separately approved action. Use job-owned results to distinguish acceptance from completion.
