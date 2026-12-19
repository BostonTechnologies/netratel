# Remote Support V3 text, calls and microphone lab

The operator runs a browser on macOS or Windows. All targets are Windows. This lab covers [#902](https://github.com/BostonTechnologies/netratel/issues/902) and [#1153](https://github.com/BostonTechnologies/netratel/issues/1153) through [#1157](https://github.com/BostonTechnologies/netratel/issues/1157). Keep installed acceptance open until a human verifies each applicable row. Use an isolated tenant, disposable profiles and synthetic input. Never retain clipboard data, recordings, credentials, access tokens or packet captures as evidence.

## Before connecting

1. Use matching, approved API, Web and Client builds. Follow [Windows Client setup](../client/CLIENT.md), [attended support and managed desktop setup](../deployment/CONFIGURATION.md#attended-windows-remote-support) and [Windows sign-in prerequisites](../deployment/managed-windows-sign-in.md). Use one HTTPS origin, trusted WSS and synchronized clocks. Check browser support for AudioWorklet and microphone permissions. Keep the Windows helper on the selected interactive desktop.
2. Open **Tenants → Edit Tenant → Remote Support → Text paste and audio**, save only the [needed tenant settings](../deployment/CONFIGURATION.md#optional-text-and-voice-policy) and verify the [explicit tenant grants](rbac.md#optional-remote-support-permissions). Start with neither grant, then enable paste only, microphone only and both for Windows sign-in. Repeat the attended combinations with the call permission. Confirm another tenant, an excluded Client, an administrator without the grant, a revoked role and an old Client cannot use the extension. An older peer should retain its supported screen and control functions.
3. Verify the installed provider with the probe below. Read the Windows policy **Allow audio recording redirection** and effective computer policy with the owner. The Client checks `fDisableAudioCapture` in the policy and listener keys on connection. A missing value leaves the decision to Windows. Reconnect the Client after a lab administrator changes policy independently. The application never changes policy. Keep playback, file transfer, drive mapping and remote clipboard reads off.
4. Open two separate test logons where the Windows edition and licensing permit it. Use a second host as a negative control. Note the Client build, server commit, provider package, OS build, browser version, selected Windows session, authentication type and test case. Record outcomes and timings only. Repeat after moving the browser and Client to different API ingress replicas.

## Inbound plain text

Start a blank, single-tab Notepad process in the selected disposable logon. In a **local operator** text editor create exactly two lines, without a trailing newline. The gap on the first line is a single tab.

~~~text
café	🌐
second line
~~~

1. Obtain control. Attended support requires Windows approval that explicitly includes clipboard replacement. In the managed desktop use the enrolled target. For Windows sign-in test both manual and saved accounts. Put a different synthetic value on the target clipboard using the Windows UI. Never read that clipboard from the operator.
2. Copy the two local lines. Focus the remote caret and press **Cmd+V** on a Mac or **Ctrl+V** on Windows. Verify exactly one copy at the caret. Check a second deliberate paste, a paste between two markers, and a paste with the keyboard shortcut immediately after switching focus. The old clipboard must never appear first. Confirm typing and copy shortcuts still work after key release.
3. Try **Paste text**. Deny clipboard permission, use **Manual paste**, then cancel the manual box. Confirm local search, credential and reason fields only paste locally. Try **Set remote clipboard** with an empty document. It must remain empty until you use the remote editor’s **Edit → Paste**. A browser shortcut requests another local transfer. The operation replaces the Windows clipboard and content may remain in OS history. Never restore or inspect prior contents.
4. Test 65,536 UTF-8 bytes and one byte over. Reject NUL, malformed UTF-8, files and image-only pastes. For rich selections use only a supplied plain-text representation. Exercise busy clipboard, secure desktop, loss of foreground, physical input, held modifiers, rapid repeat, permission removal, lock, logoff, local Stop, interrupted ACK and reconnect. Verify no delayed chord or replay on the next logon. With blocked RDP clipboard policy expect unavailable or uncertain delivery. On an uncertain result inspect the app first. Use its Paste menu only after confirming the content is safe to paste.
5. To check an empty document or exact copies without reading the clipboard, run the following from the checkout root in **Windows PowerShell 5.1 on the target**. Identify the dedicated process by its PID, replace 1234 and repeat with `-Copies 0`, `1` and `2`. A UI Automation mismatch requires local investigation. The probe emits only match status.

~~~powershell
Get-Process -Name Notepad | Select-Object Id,SessionId
.\tools\testing\probe-remote-support-windows.ps1 -NotepadProcessId 1234 -Copies 1
~~~

Native requests carry strict UTF-8 after an ordered 37-byte input header and an eight-byte UTC timestamp. The API accepts four burst requests and refills two per second. Windows retries opening a busy clipboard five times with 20 ms pauses, checks logon, display, desktop, integrity, foreground, local priority and clipboard sequence, and writes CF_UNICODETEXT. It can send one Ctrl+V chord. A successful shortcut still requires checking the app. The API rejects requests older than three seconds or over one second ahead.

The sign-in adapter uses a bounded binary request, a monotonic request number, a minimum 250 ms interval and API-owned streams. The browser receives a typed result after the server accepts the CLIPRDR format list. Only a fresh, still-focused request can commit a chord. Text is available by delayed rendering. Format acceptance alone cannot prove clipboard retrieval or insertion. Display ACKs are tracked independently of clipboard and audio ACKs. No raw instruction upload is available. IDs 1–511 are never recycled within a tunnel. Exhaustion closes that connection safely.

## Attended conversation

Use two people in separate rooms with headsets. Try view-only first. **Request voice call** releases any active remote control before the Windows prompt. Check the technician identity, organization, input and output choices, **Accept** and **Decline** on the target. Do not approve a request you did not expect. Verify that neither endpoint opens its microphone before approval. Repeat decline, no answer for 30 seconds, duplicate invite and a late response. Verify the operator can cancel while the prompt is open.

After acceptance, allow the operator's microphone. Confirm both live indicators and listen for clear speech in both directions. The browser uses its playback activation and requests echo cancellation, noise suppression and gain control. Output selection requires browser support for `AudioContext.setSinkId`. Devices or labels may appear only after permission. Windows opens the chosen WASAPI endpoints in communications mode and requests echo cancellation where available. Use headsets when echo control is unavailable.

Mute each end independently and verify silence at the other end while the reverse direction works. Unplug each chosen device, deny permission and suspend playback. Confirm the call closes without selecting replacement hardware. Try each Hang up button, including during the browser permission prompt. The desktop must remain available. Request control separately, exercise keyboard, pointer and screen motion during speech, then use local Stop. Verify closed device indicators, immediate end of input and no call on reconnect. Repeat under congestion and after grant loss, logon change, desktop switch, helper crash, browser exit, API owner loss and Client reconnection.

### Format, limits and latency

Version 1 is mono signed PCM16LE at 16 kHz. Each 20 ms frame contains 320 samples, mute flag, strictly increasing 64-bit sequence and UTC milliseconds. Muted frames must be zero. Drop frames outside ±250 ms, cap at 65 frames per second and use three-frame drop-oldest queues per direction. The browser schedules approximately 40 ms ahead and drops beyond an 80 ms scheduled lead. Voice read and write deadlines are three seconds and 500 ms. Input and screen have separate capacity. The [authority and encryption boundaries](../adr/0008-attended-remote-support.md#optional-text-and-voice-channels) describe teardown and trusted endpoints.

The measured unit size in synthetic transport is 657 bytes. At 50 frames/s that gives **256 kbit/s** raw PCM, **262.8 kbit/s** per direction with framing, or **525.6 kbit/s** for both directions before WSS, gRPC and TLS overhead. RDP additionally base64-encodes PCM on the private Guacamole hop. Opus at a proposed 24 kbit/s would reduce the raw speech payload by about 91%. The current choice avoids adding a codec, native deployment and codec negotiation to the browser and Windows helper. Revisit Opus with measured WAN loss, CPU, packetization delay and intelligibility. These are rate calculations, not network throughput measurements.

Use a common-clock two-channel timing instrument at the source and destination. Feed isolated synthetic pulses into the selected microphone fixture and detect the remote headset output. Record threshold crossing times only. Measure a direct cable reference, report its offset and the clock uncertainty, and avoid using RTT/2. For each direction and profile collect 100 pulse pairs one second apart, then repeat with scrolling and typing under load. Report missed pulses separately. Check Stop, frame cadence and key response while briefly restricting bandwidth below the sustained rate. Shape the lab network outside the product.

| Profile | Each direction | Source → listener | p50 | p95 | Target |
| --- | --- | --- | --- | --- | --- |
| LAN | 2 ms delay, 0% loss, 100 Mbit/s | operator → Windows and reverse, separate runs | Unmeasured | Unmeasured | p95 <250 ms |
| WAN | 50 ms delay, ±10 ms jitter, 1% random loss, 5 Mbit/s | operator → Windows and reverse, separate runs | Unmeasured | Unmeasured | Report stalls and deviations |

With Python 3 on the lab workstation, make one CSV per direction and profile with header `sent_ms,heard_ms` and numeric timestamp pairs from the common clock. Run from the checkout root. The calculator uses nearest ranks and exits unsuccessfully when the LAN target is missed.

~~~sh
python3 tools/testing/remote-support-voice-latency.py --profile LAN lan-to-windows.csv
python3 tools/testing/remote-support-voice-latency.py --profile WAN wan-to-browser.csv
~~~

## Windows sign-in recording device

On the operator device, choose **Use my microphone** before connecting. The API requests `enable-audio-input` only for that authorized connection. It keeps `disable-audio` and `disable-copy` true. The saved credential is resolved by the API. A manual password goes over the authenticated viewer socket. Neither path gives the browser an RDP endpoint or reusable credential from the server. Changes to redirection require disconnecting and signing in again. A new connection always requires another opt-in. Connecting may lock the physical display.

In the signed-in desktop, open **Settings → System → Sound → Input** and a disposable recording app. Choose the redirected input explicitly. Click **Start microphone** in the operator viewer. An initial redirection request leaves capture off. The selected remote application must open the recording channel. An AUDIN-ready ACK then permits the browser to request access. Check the selected device name and the live level. Mute closes the stream and discards queued samples. Use Start again to obtain a new stream. Stop and Hang up do not sign the user out.

Run the following on each target logon from the checkout root in Windows PowerShell. The first invocation lists active capture endpoints visible to Core Audio and reports the recording policy. Copy one displayed ID into the second invocation. The meter reads a peak level without saving audio. An idle meter alone cannot prove silence or isolation.

~~~powershell
.\tools\testing\probe-remote-support-windows.ps1
.\tools\testing\probe-remote-support-windows.ps1 -MeterEndpoint '<exact endpoint ID>' -Seconds 5
~~~

For **both manual and saved sign-in** use a disposable spoken phrase. In the lab recorder verify that the phrase is intelligible, play it locally under the lab's control and delete it. Then allow the microphone in a disposable remote browser editor with dictation, such as an approved ChatGPT test session. Check that the expected words appear. Keep application and site permissions user-controlled. Confirm there is no speaker return and no capture of the target's physical microphone. Repeat with paste during dictation, each grant combination, denied device access, missing plugin, blocked policy, app close, mute, unmute, unplug, revocation, tab close and a new session. Verify post-stop silence, stopped browser tracks, no automatic restart, and no usable signal in the other logon. Check that wrong credentials and a changed listener pin still fail closed. Do not change production policy or a live listener.

### Provider findings and preflight

[Apache's configuration guide](https://guacamole.apache.org/doc/gug/configuring-guacamole.html) documents opt-in `enable-audio-input` using the RDP `AUDIO_INPUT` dynamic channel. See [Microsoft's Terminal Services policies](https://learn.microsoft.com/en-us/windows/client-management/mdm/policy-csp-admx-terminalserver) for recording redirection. The pinned server sets FreeRDP AudioCapture independently of AudioPlayback and loads the guacai input plugin. Redirection may be denied by Windows or unavailable until a remote app opens AUDIN.

| Component | Evidence and limits |
| --- | --- |
| Guacamole server | Source `2f75f485f7939faa90a1c4cb97441699fcd2e113`, SHA-256 `743d11f5cc9910b433ab0c0b51660274c16853407f5d84eb47b0ac7b279960e6`, guacd 1.6.1. Ubuntu 24.04 builder installed `libguacai-client.so`. The image carries Apache LICENSE and NOTICE. |
| FreeRDP | Ubuntu amd64 `libfreerdp-client3-3 3.33.1+dfsg-0ubuntu0.24.04.1` in this run. The archive is pinned. The Ubuntu packages track security updates. Rerun the preflight on the candidate image. |
| Browser | Vendored Guacamole JS 1.6.0 includes AudioRecorder, RawAudioRecorder, createAudioStream, ArrayBufferWriter and StringWriter. RawAudioRecorder reports L8 and L16 with Web Audio and uses ScriptProcessor with default getUserMedia. NetRatel uses its own AudioWorklet, device choices and typed binary messages. The API is the sole Guacamole writer. |
| Interactive Windows | NAudio.Wasapi 3.4.0 (MIT) for selected, shared-mode communications endpoints. No audio driver installation. |

The [clipboard patch](../../docker/api/browser-rdp-clipboard.patch) blocks reverse retrieval, preserves supplementary Unicode, allows the worst-case CRLF expansion plus terminator and correlates one CLIPRDR format response. A delayed Windows read during assembly sees the prior complete value. A second authorization and ownership check precedes publication, with a three-second deadline on the transfer. The provider publishes the new value only at stream end. The [audio patch](../../docker/api/browser-rdp-audio.patch) accepts only 16 kHz mono 16-bit PCM, limits a Windows packet to 100 ms, acknowledges chunk consumption and clears the provider queue on end. Stock guacd ignores this stream end. Input uses `audio/L16;rate=16000,channels=1`, 640-byte PCM chunks and six outstanding credits. The provider sizes its buffer for about 250 ms rounded to a whole Windows packet. Keep the installed gate open for app-specific format compatibility and buffering. Failure to open a compatible channel leaves recording unavailable. A credit proves provider handling only. Never treat it as an app result.

From a Linux checkout with Docker Engine and BuildKit, build only the disposable provider stage. The probe opens an isolated loopback daemon and sends a protocol selection. It deliberately ends before authentication, so a missing-connect diagnostic from the daemon is expected. No ports are published. The second script uses the build stage compiler to simulate FreeRDP requests during and after a fragmented Unicode transfer. The third script feeds synthetic AUDIN offers and open requests to the compiled audio plugin and checks the responses on a private socket pair. Run the two callback tests in the build stage only.

~~~sh
docker build --target browser-rdp -f docker/api/Dockerfile -t local-v3-provider:probe .
docker run --rm -i --network none local-v3-provider:probe bash -s < tools/testing/probe-remote-support-rdp.sh
docker run --rm -i --network none local-v3-provider:probe bash -s < tools/testing/test-remote-support-clipboard.sh
docker run --rm -i --network none local-v3-provider:probe bash -s < tools/testing/test-remote-support-audin.sh
~~~

Use the first `docker run` command with `--entrypoint bash` before an approved API image and `-s` after its name to check its final package layout. The probe verifies dynamic dependencies and advertised options. The provider build marker gates patched features. A missing plugin disables microphone redirection. No probe here establishes Windows recording.

## Existing managed desktop decision

**No-go for #1157.** An existing interactive logon has no verified, isolated recording endpoint supplied by NetRatel. No signed virtual audio INF, CAT, SYS package or approved provider contract was found in the repository. The product offers eligible Windows sign-in explicitly in Fleet. The choice changes only the launcher. It does not reconnect, install anything, change the active session or select a Windows default device.

| Candidate | Evidence | Decision |
| --- | --- | --- |
| WASAPI playback or loopback | [Microsoft loopback guidance](https://learn.microsoft.com/en-us/windows/win32/coreaudio/loopback-recording) states default loopback can include other Terminal Services sessions. It captures a render mix. | Reject. No isolated app-selectable recording endpoint is created. |
| RDP recording redirection | Windows can create devices scoped to a redirected session. AUDIN requires a separate RDP connection. | Offer the authorized sign-in path only. Installed isolation remains unverified. |
| [SYSVAD](https://learn.microsoft.com/en-us/windows-hardware/drivers/audio/sample-audio-drivers) or a third-party virtual cable | A sample or a machine-wide endpoint supplies no evidence of logon isolation. No redistributable signed package, support agreement or approved servicing chain was supplied. | Do not ship or install. |

Before reconsidering, obtain an owner-approved provider with [supported driver signatures](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/driver-signing), redistribution and servicing rights, supported OS and CPU matrix, integrity checks, least-privilege service/endpoint ACLs, documented elevation and reboot requirements, update ownership, incident response and a tested removal and rollback path. Verify device access using [Core Audio enumeration](https://learn.microsoft.com/en-us/windows/win32/coreaudio/audio-endpoint-devices) and an actual recorder in two concurrent Windows logons. Challenge the wrong user, a second session of the same account and a noninteractive service. Prove the other logon cannot open or hear the operator input. Repeat after switch, crash, reconnect and uninstall. Check that physical input, default devices and prior audio settings are unchanged. Only then review a separate adapter and readiness capability.

## Rollback

1. End affected sessions from Support sessions or use the local Stop control. Verify browser device indicators clear, the helper exits, owner leases expire and no new media is accepted. Disconnecting an RDP session can leave its user signed in. Sign out the disposable user separately.
2. Save **Off** for the affected features in **Text paste and audio** and remove the affected tenant role assignments. Off overrides any server default without a restart. Recheck inventory and negative tests in a fresh session. A grant change may close the entire RDP tunnel.
3. To revert binaries, drain sessions. Older APIs ignore saved overrides, so first remove any enabled environment defaults on every replica. Restore the prior approved matching API image including its guacd, Web and Windows Client. Leave the additive tenant columns in place. Clear synthetic clipboard history locally according to the lab's policy. NetRatel never retrieves earlier contents.

## Verification matrix

Base `293975ae9f1a050ee8062e3856488a6dfb3d9e48` on main. The Linux Cloud run used .NET SDK 10.0.405. The provider reference below means patched guacd 1.6.1 and FreeRDP 3.33.1 on Ubuntu 24.04. Record the actual installed version on every run. Each slash-separated browser, authentication path and target edition needs its own result.

| Operator OS and browser | Windows target | Mode and provider | Paste | Voice or dictation |
| --- | --- | --- | --- | --- |
| Debian 13, Chromium 151.0.7922.173 | Synthetic browser harness | Shared browser modules and simulated sockets | Ctrl+V, local fields, denied access and clipboard-only fallback passed | Synthetic consent, mute, loss, credits and denial passed |
| macOS, Safari / Chrome | Windows 11 / Server GUI | Attended helper | Unverified | Two humans, LAN/WAN unverified |
| Windows 11, Edge / Chrome / Firefox | Windows 11 / Server GUI | Attended helper | Unverified | Two humans, LAN/WAN unverified |
| macOS, Safari / Chrome | Windows 11 / Server GUI, two logons | ManagedDesktop | Unverified | No-go, second-logon proof open |
| Windows 11, Edge / Chrome / Firefox | Windows 11 / Server GUI, two logons | ManagedDesktop | Unverified | No-go, second-logon proof open |
| macOS, Safari / Chrome | Windows 11 / Server GUI | ManagedWindowsSignIn, manual / saved, provider reference | Unverified | Sound, recorder, editor and isolation unverified |
| Windows 11, Edge / Chrome / Firefox | Windows 11 / Server GUI | ManagedWindowsSignIn, manual / saved, provider reference | Unverified | Sound, recorder, editor and isolation unverified |

The Windows editions above require supported RDP hosting and licensing. Add each supported Windows 10 edition to the same matrix before claiming compatibility. Record PASS, FAIL or NOT RUN per case, with sanitized reason, human verifier and timing summary. No native Windows, macOS, physical audio hardware or deployed replica environment was available for this run.

## Reproduce the Cloud checks

Use the SDK in [global.json](../../global.json), Docker with the repository's [Testcontainers preparation script](../../tools/ci/prepare-fast-test-containers.sh), Python 3 and Chromium. The browser harness uses local, synthetic peers. No user accounts or production instances are needed. On Debian, install the distribution's `chromium` package. Run in Bash from the checkout root. The class selection intentionally includes the opt-in synthetic cluster and three-ingress tests. It leaves the explicit installed Windows provider case disabled.

~~~bash
dotnet tool restore
bash tools/ci/prepare-fast-test-containers.sh
cd src/NetRatel
dotnet restore NetRatel.Tests/NetRatel.Tests.csproj
dotnet restore NetRatel.API.IntegrationTests/NetRatel.API.IntegrationTests.csproj
dotnet restore NetRatel.Web.ComponentTests/NetRatel.Web.ComponentTests.csproj
dotnet restore NetRatel.Web.PlaywrightTests/NetRatel.Web.PlaywrightTests.csproj
dotnet build NetRatel.API.IntegrationTests --no-restore -v:q
dotnet test --project NetRatel.API.IntegrationTests/NetRatel.API.IntegrationTests.csproj --no-build --no-restore --filter-class NetRatelOpenApiTaxonomyTests
dotnet build NetRatel.Tests --no-restore -v:q
dotnet build NetRatel.Client -r win-x64 --no-restore -v:q
dotnet test --project NetRatel.Tests/NetRatel.Tests.csproj --no-restore --no-build \
  --filter-class NetRatel.Tests.API.RemoteSupportPasteTests \
  --filter-class NetRatel.Tests.API.RemoteSupportV3WireTests \
  --filter-class NetRatel.Tests.API.WindowsProviderTests \
  --filter-class NetRatel.Tests.API.FileGatewayOpenApiTests \
  --filter-class NetRatel.Tests.API.RemoteSupportVoiceTests \
  --filter-class NetRatel.Tests.API.WindowsMicrophoneTests \
  --filter-class NetRatel.Tests.API.RemoteSupportCapabilityResolverTests \
  --filter-class NetRatel.Tests.API.RemoteSupportLegacyRetirementSourceTests \
  --filter-class NetRatel.Tests.API.RemoteSupportV3ManagedDesktopPolicyTests \
  --filter-class NetRatel.Tests.API.BrowserWindowsAccessTests \
  --filter-class NetRatel.Tests.API.McpOperatorRemoteSupportEndpointTests \
  --filter-class NetRatel.Tests.Client.RemoteSupportV3CaptureStreamTests \
  --filter-class NetRatel.Tests.Client.RemoteSupportV3ControlWriterTests \
  --filter-class NetRatel.Tests.Client.RemoteSupportV3DisplayTests \
  --filter-class NetRatel.Tests.Client.RemoteSupportV3LocalPriorityTests \
  --filter-class NetRatel.Tests.Client.RemoteSupportV3PackageTests \
  --filter-class NetRatel.Tests.Infrastructure.EffectiveAccessServiceTests \
  --filter-class NetRatel.Tests.Infrastructure.RemoteSupportV3AuthorityPostgresTests \
  --filter-class NetRatel.Tests.Infrastructure.RemoteSupportV3ClusterAuthorityPostgresTests \
  --filter-class NetRatel.Tests.API.RemoteSupportV3GatewayTests
dotnet test --project NetRatel.Web.ComponentTests/NetRatel.Web.ComponentTests.csproj --no-restore \
  --filter-class NetRatel.Web.ComponentTests.RemoteSupportV3DialogTests \
  --filter-class NetRatel.Web.ComponentTests.RemoteSupportViewerProxyTests
dotnet build NetRatel.Web.PlaywrightTests --no-restore -v:q
dotnet build NetRatel.Web.PlaywrightTests --no-restore --no-dependencies
NETRATEL_PLAYWRIGHT_CHROMIUM_PATH=/usr/bin/chromium dotnet test \
  --project NetRatel.Web.PlaywrightTests/NetRatel.Web.PlaywrightTests.csproj --no-restore --no-build \
  --filter-class NetRatel.Web.PlaywrightTests.DesktopExtensionTests \
  --filter-class NetRatel.Web.PlaywrightTests.RemoteSupportV3ViewerBrowserTests \
  --filter-class NetRatel.Web.PlaywrightTests.WindowsViewerTests \
  --filter-class NetRatel.Web.PlaywrightTests.RemoteSupportV3ModeChooserTests
cd ../..
python3 tools/ci/run-slopwatch.py
bash tools/ci/validate-layout.sh
git diff --check 293975ae9f1a050ee8062e3856488a6dfb3d9e48
~~~

| Check | Result in Cloud |
| --- | --- |
| Debug test graph and Windows x64 cross-build | Passed in 130.95 s and 9.79 s. Zero errors, 137 and 6 warnings respectively. Includes nullable warnings and ASP.NET route analyzer AD0001 on the test graph. No warning suppression added. |
| Generated OpenAPI and authorization inventory | Production and Development passed, 2 tests in 51.35 s. The integration project built in 162.25 s with 56 warnings and zero errors. This includes the Web proxy document comparison. |
| Selected API, authority, Client, permission and wire tests | 122 passed in 54.21 s, one explicit installed test skipped (`Real_provider_rejects_changed_pin_and_password_then_reopens_the_desktop`). Includes PostgreSQL, three in-process Kestrel ingress instances, three Akka cluster nodes, stale grants, one synthetic round trip each way, concurrent keyboard and fragmented maximum-size paste, revocation during RDP assembly, mixed ACKs and slow sinks. |
| Dialog and proxy | 22 passed in 3.24 s. Includes the explicit eligible sign-in choice without starting a session. |
| Playwright | 14 passed in 29.43 s. Real Chromium paste, local fields, denied clipboard access with manual clipboard-only and insertion choices, UTF-8 byte limits, simulated media devices and WSS, mute silence, disconnect, permission denial, capture gating and credit exhaustion. No installed browser claim. |
| Isolated provider | Both source patches applied with zero fuzz. Provider build and loopback argument probe passed. The CLIPRDR callback test passed on the rebuilt provider with FreeRDP header deprecation warnings. It verified delayed reads between blobs, split UTF-8, a UTF-16 surrogate pair, tab, CRLF and terminator. The synthetic AUDIN test passed format selection, the 100 ms packet limit, readiness, chunk credit, queue clearing, new stream and channel close checks. This Cloud network required HTTPS Ubuntu mirrors and the environment CA mounted as a temporary build secret for the provider-only stage. No trust changes to shipped images. |
| Lab tools | PowerShell 7.6.0 parsed the Windows script and compiled its embedded C# on Linux. The Python nearest-rank calculator passed a synthetic three-pair fixture. Neither result is an installed measurement. |
| Repository gates | Slopwatch 0.5.0, zero findings with the existing baseline. Documentation placement, local links and layout tests passed. Diff whitespace clean. |

An [earlier hosted check](https://github.com/BostonTechnologies/netratel/actions/runs/50473707953) found two missing authorization inventory entries for the voice gateway. The inventory now covers the authenticated connection and the unimplemented-method fallback. Both generated-document tests check the registered routes. The production test also checks the optional voice query, permission and tag. After the API documentation update, the focused tests were rebuilt using `dotnet build NetRatel.Tests --no-restore --no-dependencies -v:q` in `src/NetRatel` and run with the same class filters.

Earlier runs exposed a replica budget collision during teardown and a tenant-wide scope interpreted as an empty Client selection. Both were corrected and rerun. Playwright's synthetic origin needed an in-memory URL for the real worklet script. The product loads that script from its own origin. The local run excluded the unfiltered suite, installed tests, release builds and deployment. GitHub Actions runs PR builds separately.
