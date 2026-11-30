# Operator workspace browser evidence

## System connections

The Chromium fixture used five synthetic connections. The captures include
a successful test, an untested mapping, a failed test, incomplete setup,
and a stale test. The fixture also verified search, filtered-empty state,
and keyboard activation of Test connection. The 200% run used a half-width
CSS viewport and doubled device scale to check reflow.

| View | Before | After |
| --- | --- | --- |
| Desktop light | [1366 × 920](system-connections/before/system-connections-1366x920-light-zoom100.png) | [1366 × 920](system-connections/after/system-connections-1366x920-light-zoom100.png) |
| Desktop dark | [1366 × 920](system-connections/before/system-connections-1366x920-dark-zoom100.png) | [1366 × 920](system-connections/after/system-connections-1366x920-dark-zoom100.png) |
| Narrow light | [390 × 844](system-connections/before/system-connections-390x844-light-zoom100.png) | [390 × 844](system-connections/after/system-connections-390x844-light-zoom100.png) |
| Narrow dark | [390 × 844](system-connections/before/system-connections-390x844-dark-zoom100.png) | [390 × 844](system-connections/after/system-connections-390x844-dark-zoom100.png) |
| Desktop at 200% | [Light](system-connections/before/system-connections-1366x920-light-zoom200.png) | [Light](system-connections/after/system-connections-1366x920-light-zoom200.png) |

[Chromium fixture](../../../src/NetRatel/NetRatel.Web.PlaywrightTests/SystemConnectionCardsTests.cs) · [System connection acceptance criteria](https://github.com/BostonTechnologies/netratel/issues/887)

## Job run details

Each capture shows five synthetic nodes, with two steps expanded under the
first two nodes. Long input values wrap inside the bounded table. The fixture
opens the disclosure with the keyboard and checks the panel order at each width.

| Invocation | Inputs | View |
| --- | ---: | --- |
| Manual | 0 | [Desktop](job-runs/run-inputs-0-1366-zoom100.png) |
| Scheduled | 1 | [Narrow](job-runs/run-inputs-1-390-zoom100.png) |
| Manual | 5 | [Desktop at 200%](job-runs/run-inputs-5-1366-zoom200.png) |
| Scheduled | 10 | [Desktop](job-runs/run-inputs-10-1366-zoom100.png) |

[Chromium fixture](../../../src/NetRatel/NetRatel.Web.PlaywrightTests/MultiNodeWorkspacesAcceptanceTests.cs) · [Scheduled job acceptance criteria](https://github.com/BostonTechnologies/netratel/issues/888)
