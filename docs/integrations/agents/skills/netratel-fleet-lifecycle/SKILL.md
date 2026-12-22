---
name: netratel-fleet-lifecycle
description: "Inspect NetRatel Client enrollment, native readiness, software inventory and operating-system services."
metadata:
  version: "1.1.0"
  subagent: netratel-fleet-operator
---

Use the selected NetRatel connection and the user-authorized tenant or target. Check the live tool catalog and operation schema. Start with read-only evidence, and follow a separately approved change workflow when the user expressly requests a mutation.

- Use authorized tenant discovery and `netratel_clients/get`, `presence`, `binding` or `capabilities` to distinguish a registered Client, a recent gateway session and reported support.
- Use `netratel_software` saved inventory, status or changes for installations and collector freshness. Reads do not start scans. Check `netratel_services/inventory` for the exact Client and platform before reporting service state.
- Use `netratel_onboarding` for authorized enrollment records. Do not disclose enrollment tokens or configuration material. Treat a desired version, a reported installed version, and a completed update attempt as distinct evidence.
- Resolve and review the exact Client and operation policy before any approved metadata, software refresh, service or lifecycle change. Verify the resulting state or report the remaining uncertainty.

Return tenant and Client identity, reported capabilities, freshness, update or inventory state, and scope-limited supporting evidence.
