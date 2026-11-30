# System connection card browser evidence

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
