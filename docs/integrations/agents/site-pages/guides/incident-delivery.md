---
title: RatelDesk incident delivery
description: Route NetRatel occurrences to verified support groups and reconcile failed deliveries.
---

Pair the tenant's connector and review a Flow action's **Create RatelDesk incident** destination. Choose a verified RatelDesk support group or **Main Queue**. Validate and preview the draft with a synthetic monitoring alert or execution event, then publish the reviewed revision. Record the published version so you can trace the routes an execution will use.

## Investigate an outstanding delivery

Open the tenant's incident deliveries and inspect the Flow, run, action, connector revision, destination, attempts and reason. Compare the delivery receipt with the RatelDesk ticket before deciding whether a retry is appropriate. After a timeout or uncertain delivery, use the existing correlation evidence to identify an already accepted ticket.

Use CLI `netratel flows incident-deliveries` or MCP `netratel_flows/incident_deliveries` for a bounded list. Use `incident_delivery` for the exact run/action and audit. An authorized operator can preview `incident_deliveries_resolve` for eligible items, review every outcome and retain the operation ID and preview token for confirmation. Retry, Discard and DiscardAndClear have different effects. Discover the exact contract and eligibility on your deployment. Some failures require repairing the connector or reviewing the receiver before another delivery is possible.

See [RatelDesk integration](https://netratel.bostec.co.za/docs/integrations/rateldesk/) and [Alert flows](https://netratel.bostec.co.za/docs/guides/flows/).
