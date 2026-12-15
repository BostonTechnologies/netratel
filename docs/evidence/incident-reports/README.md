# Incident report designer in Chromium

The test opened the Flow editor, selected a native report starter, inserted typed fields with the keyboard and by dragging, reordered and formatted blocks, and changed a condition. It added a bounded history table, checked undo and redo, switched to the HTML editor, and checked live changes. It reopened the draft, published and selected the resulting revision, then opened the library in a separate dark session.

The Blazor components, Monaco editor and renderer ran in Chromium. The browser fixture supplies synthetic responses for persistence and connector requests. These screenshots establish editor behavior. They do not establish API authorization or ticket creation.

| View | What to check |
| --- | --- |
| [Sensor starter](report-sensor.png) | The HTTP 503, expected range and duration data come from a synthetic sensor sample. |
| [Infrastructure starter](report-monitoring.png) | The available fields and measurements change with the source. |
| [HTML editor](report-code.png) | The visual canvas and restricted fragments share the same draft. |
| [Staff preview](report-staff.png) | The staff report can show probe history without adding it to the customer message. |
| [Dark session](report-dark.png) | Reopen a reusable report and drag in a field. |
| [Narrow viewport](report-narrow.png) | Switch between editing and preview on a small screen. |

## Reproduce the browser check

Build the Debug Web app and Playwright tests using the pinned SDK. After installing Chromium, run the following command from the repository root.

```sh
NETRATEL_PLAYWRIGHT_CHROMIUM_PATH=/usr/bin/chromium \
NETRATEL_PLAYWRIGHT_ARTIFACT_ROOT="$PWD/TestResults/designer" \
dotnet test --project src/NetRatel/NetRatel.Web.PlaywrightTests --no-build \
  --filter-class NetRatel.Web.PlaywrightTests.IncidentReportDesignerBrowserTests
```

The [rendered sample collection](rendered-samples.json) contains the subject, customer HTML and generated text, separate staff HTML and text, and diagnostics returned by the shared renderer. All thirteen synthetic samples passed the RatelDesk v4 markup and plain-text checks. The collection covers HTTP, TCP, DNS, ICMP, TLS, latency, missing probe coverage and five infrastructure examples. It contains no real incidents. For a separate delivery check use the [disposable pair](../../../tools/testing/pairing/README.md#authored-disk-incident).

![Sensor starter with live customer message](report-sensor.png)

![HTML editing and live preview](report-code.png)

![Staff preview with bounded history](report-staff.png)
