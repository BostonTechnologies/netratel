---
title: Synthetic sensors
description: Monitor HTTP, TCP, DNS, ICMP and TLS from the server or an eligible Client.
---

Open **Monitoring → Sensors**, select a tenant and choose **New sensor**. Sensors run a bounded probe on the server or one eligible Client. Choose the execution location that can reach the approved destination. Use a Client that advertises support for the chosen sensor type. This requires a build with Sensors, the included database migrations, and a compatible Client for Client-side execution.

| Type | What it measures |
| --- | --- |
| HTTP/HTTPS | HTTP status, optional response assertion, and timing. Start with GET or HEAD. Repeat-safe POST and authentication require matching approval. |
| TCP | Whether a TCP connection opens and how long it takes. |
| DNS | A, AAAA, CNAME, MX or TXT answers, optionally matched against an expected answer. |
| ICMP | One supported echo probe and its round-trip time. |
| TLS | Trusted handshake and hostname validation, plus certificate expiry when available. |

## Set up an HTTP health check

1. Enter an HTTP or HTTPS URL and start with **GET**, expected status **200–299** and no assertion or authentication. Use an absolute path without query, fragment or embedded credentials.
2. Choose **Server** or select an exact **Client**. Use an approved destination. A privileged operator can approve an eligible public GET or HEAD destination during review. Private destinations require explicit matching network approval. Keep credentials in the tenant keystore.
3. Under **Review**, use **Test now** to see a redacted sample. Save the sensor. The default interval is 60 seconds and the default timeout is 10 seconds.
4. Once scheduled polls have populated History, add an availability condition and select a published Flow if you need an incident. An added condition defaults to three consecutive known failures for raise and two known successes for recovery.

**Run now** records an audited poll and can affect an alert. **Test now** shows a preview. Unknown polls and missed slots reduce coverage, and Unknown interrupts a failure or recovery streak. Sensor alert recovery resolves the NetRatel alert. Handle any associated RatelDesk ticket in RatelDesk.

## Investigate history

Choose a preset or a **Custom range** in UTC. Click an availability block or duration bar to filter **Poll diagnostics** to its interval. Click **Latest**, **p50**, **p95** or **Samples** for the metric definition and measured window. The duration chart uses p95 total probe duration. Availability uses known scheduled polls and coverage uses eligible scheduled slots. A time range with no known scheduled result has unavailable availability. History queries and default raw retention are limited to 30 days.

## Use CLI or MCP

Use `netratel_sensors` operations `list`, `get`, `summary`, `history`, `availability` and `alerts` subject to `sensor.read`, the Observe scope and your tenant policy. Here is a request that lists matching sensors.

```json
{"operation":"list","request":{"tenantId":7,"data":{"search":"health","pageSize":20}}}
```

Replace the tenant ID with an authorized tenant. For a history query, include the sensor UUID and `data.fromUtc` and `data.toExclusiveUtc`. Follow the result's continuation within the same window. The CLI equivalent begins with `netratel sensors list --tenant-id 7 --body '{"pageSize":20}'`.

Management, test/run and destination policy changes have separate permissions and confirmation requirements. Inspect the exact schema and current revision before preparing an authorized change. See the [sensor configuration and migration guide](https://github.com/BostonTechnologies/netratel/blob/main/docs/operations/SENSORS.md).
