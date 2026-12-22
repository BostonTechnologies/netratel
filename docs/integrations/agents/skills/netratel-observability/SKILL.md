---
name: netratel-observability
description: "Investigate NetRatel live telemetry, retained metrics, watched services, logs and notifications."
metadata:
  version: "1.1.0"
  subagent: netratel-diagnostics-analyst
---

Use the selected NetRatel connection and the user-authorized tenant or target. Check the live tool catalog and operation schema. Start with read-only evidence, and follow a separately approved change workflow when the user expressly requests a mutation.

- Use `netratel_client_telemetry/snapshot` or `stream_window` for one Client's recent data. Inspect observation timestamps and availability. The window accepts up to 15 seconds and 20 samples. Estate `netratel_telemetry/overview` requires separate admission and can truncate.
- For history use `netratel_monitoring/metrics_catalog` with the exact tenant and Client. Keep cursors, filters and identifiers bound to that request. Query selected series using `metrics_query` with UTC inclusive start/exclusive end, at most 12 series and a bounded point budget.
- Report historical CPU, memory, disk, per-interface RX/TX and watched services with their coverage and quality. Keep bytes/s separate from transferred byte totals. Preserve exact decimal IDs and totals, and use `metrics_status` to investigate collection or persistence gaps.
- Choose a source in `netratel_client_logs/sources` before requesting bounded client log history or search. API logs use `netratel_logs/search` with its own admission. Correlate narrow time and error windows and omit unrelated log content.

Report target, source, UTC interval, freshness and availability. Use historical coverage when comparing metrics. Keep direct observations, gaps and inferred causes clear.
