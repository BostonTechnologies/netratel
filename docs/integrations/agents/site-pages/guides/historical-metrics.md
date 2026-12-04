---
title: Historical client metrics
description: Query retained CPU, memory, disk, network and watched-service history with coverage and collection health.
---

Open **Monitoring → Metrics** and choose one computer. The default range is the last 24 hours. You can also open a Client's telemetry dashboard and select **History**, or open metrics around an occurrence from the alert's **Client tools** menu.

Historical metrics are available in builds that include the metrics workspace and database migrations. Eligible Clients collect CPU, memory, disk capacity, RX/TX by interface and watched services in the background. The displayed time zone controls chart labels. API and tool queries use UTC with an inclusive start and an exclusive end.

| Default age | Retained resolution |
| --- | --- |
| 14 days | One-minute numeric buckets and detailed watched-service checkpoints |
| 90 days | Five-minute summaries |
| 365 days | Hourly summaries |

Open **Tenants → Edit Tenant → Metrics** to change collection, retention or exact Client/service watches. Enter an audit reason and use **Save metrics settings**. Disabling collection preserves access to data still within retention. Expired samples and offline gaps cannot be recovered by increasing retention.

## Read metrics with MCP

Use `netratel_monitoring` with a policy that admits the tenant and Client and grants `monitoring.read`.

1. Call `metrics_catalog` with `tenantId` and `agentId`. Advance through any `nextCursor` with the same request context.
2. Call `metrics_query` for those IDs. Pass exact `seriesIds` from the catalog, `fromUtc` and `toExclusiveUtc` under `request.data`. Start with a short range and a small `maximumPointsPerSeries`. Queries accept up to 12 series and the response size limit still applies.
3. If the range has no data, inspect collection with `metrics_status`. Distinguish retention, ingestion lag, an offline Client, missing samples and denied access.

```json
{
  "operation": "metrics_query",
  "request": {
    "tenantId": 7,
    "agentId": "11111111-1111-4111-8111-111111111111",
    "data": {
      "seriesIds": ["41", "42"],
      "fromUtc": "2026-11-18T09:00:00Z",
      "toExclusiveUtc": "2026-11-18T10:00:00Z",
      "maximumPointsPerSeries": 120
    }
  }
}
```

Replace all example IDs and timestamps with values from your authorized environment. Use the same operation names in HTTP or stdio MCP. In the CLI, use `netratel monitoring metrics-catalog`, `metrics-query` and `metrics-status`.

Read RX and TX as bytes per second. Use the range summary for exact byte totals, which can arrive as decimal strings. Use coverage and quality to qualify comparisons. A gap or an unavailable value leaves an unknown interval. Watched-service history differentiates measured running, stopped, other known and unknown time.
