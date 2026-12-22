---
name: netratel-monitoring-flows
description: "Investigate NetRatel Monitoring, synthetic sensors, Flow versions and RatelDesk incident deliveries."
metadata:
  version: "1.1.0"
  subagent: netratel-monitoring-designer
---

Use the selected NetRatel connection and the user-authorized tenant or target. Check the live tool catalog and operation schema. Start with read-only evidence, and follow a separately approved change workflow when the user expressly requests a mutation.

- Read Monitoring's summary, active/history occurrences and the affected Client. Use `netratel_sensors` for synthetic monitoring. Pull `get`, `history`, `availability` and `alerts` for the same exact sensor UUID and UTC window. Availability divides Up by known scheduled observations. Coverage measures known observations over eligible scheduled slots.
- Sensor types include HTTP/HTTPS, TCP, DNS, ICMP and TLS. Verify the approved destination and exact Server/Client location. Test shows a redacted sample, while a manual run can affect alerts. Review permissions for any test, sensor change or outbound policy approval.
- Use `netratel_flows` to inspect the immutable published version, its run, connector and verified support-group route. Use `incident_deliveries` and `incident_delivery` to correlate the corresponding action and receiver receipt.
- Reconcile an uncertain delivery with the existing ticket or audit before proposing retry. Use exact preview/confirmation semantics and per-item receipts for an approved resolution. Preserve separate occurrence, delivery and ticket identities.

Return sensor or alert identity, availability and coverage, Flow revision/run, receiver outcome and any confirmed RatelDesk reference. Scope all reads to the authorized tenant.
