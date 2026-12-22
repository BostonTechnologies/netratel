---
title: Live client telemetry
description: Check what a connected computer is reporting now and identify stale or unavailable readings.
---

From **Fleet → Clients**, open the telemetry dashboard for an authorized Client and choose **Live**. Use it to inspect the latest CPU, memory, disk, per-interface network RX and TX, and reported service information. The installed Client, operating system and enabled collectors determine which readings arrive. Check the observation time and availability before drawing a conclusion. After returning from **History**, cached readings show **Last received** until the next observation arrives.

## Read one computer through MCP

Choose the tenant and persisted Client UUID through the approved discovery path. Call `netratel_client_telemetry` with `snapshot` and a request containing `tenantId` and `agentId`. For a brief observation, use `stream_window` with the same IDs plus optional `windowSeconds` (1–15) and `maxSamples` (1–20). Check `netratel_capabilities/schema` on your connected server for the exact operation.

Client telemetry calls require target-scoped `telemetry.read` and the corresponding operator policy. `netratel_telemetry/overview` has separate control-plane admission and can return a truncated estate snapshot. A stale value describes the last observation. An unavailable reading leaves the current value unknown.

For a time range, open [Historical metrics](https://netratel.bostec.co.za/docs/guides/historical-metrics/). For endpoint reachability or latency, use [Synthetic sensors](https://netratel.bostec.co.za/docs/guides/sensors/).
