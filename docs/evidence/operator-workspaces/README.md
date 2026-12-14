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

## Jobs and Script Library scopes

The Chromium fixture used synthetic tenants, jobs, and scripts on both builds. The Jobs captures show the definition list before and the tenant and folder tree after. The Script Library captures show the same workspace with the new scope selector.

| Workspace | Viewport | Before | After |
| --- | --- | --- | --- |
| Jobs | Desktop, 1366 × 768 | [Before](orchestration/before/jobs-definitions-1366x768-dark-dpr1.png) | [After](orchestration/after/jobs-definitions-1366x768-dark-dpr1.png) |
| Jobs | Mobile, 390 × 844 | [Before](orchestration/before/jobs-definitions-390x844-dark-dpr1.png) | [After](orchestration/after/jobs-definitions-390x844-dark-dpr1.png) |
| Script Library | Desktop, 1366 × 768 | [Before](orchestration/before/scripts-short-tree-1366x768-dark-dpr1.png) | [After](orchestration/after/scripts-short-tree-1366x768-dark-dpr1.png) |
| Script Library | Mobile, 390 × 844 | [Before](orchestration/before/scripts-short-tree-390x844-dark-dpr1.png) | [After](orchestration/after/scripts-short-tree-390x844-dark-dpr1.png) |

[Chromium fixtures](../../../src/NetRatel/NetRatel.Web.PlaywrightTests/OperatorWorkspacesResponsiveTests.cs) · [Jobs tree acceptance](https://github.com/BostonTechnologies/netratel/issues/1050) · [Script Library acceptance](https://github.com/BostonTechnologies/netratel/issues/1051)

## Fleet managed access

These dialog crops use the routed Chromium [Fleet fixture](../../../src/NetRatel/NetRatel.Web.PlaywrightTests/FleetDesktopTests.cs).
The computer label, Client version and long credential label are synthetic.
The viewer uses a simulated display stream. The form and modal captures
contain no input secrets or desktop content.

| View | Before | After |
| --- | --- | --- |
| KeyStore, dark, 1366 × 768 | [Inline list](fleet/launcher-before.png) | [Compact picker](fleet/launcher-1366.png) |
| Manual Windows sign-in, light, 1366 × 768 | [Stretched controls](fleet/login-before.png) | [Sign-in card](fleet/login.png) |

Also see the [1912 × 914 launcher](fleet/launcher-1912.png), [390 × 844 launcher](fleet/launcher-390.png),
[local verification](fleet/verification.png) and [quality focus](fleet/toolbar.png).
At both desktop sizes the reason and Connect are visible without scrolling.
The fixture exercises cancellation, a rejected attempt and success using
stubbed identity responses. Test installed authentication and RDP separately
using the [deployment procedure](../../deployment/managed-windows-sign-in.md).
