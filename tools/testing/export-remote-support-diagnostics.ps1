#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string] $LogPath,
    [guid] $SessionId = [guid]::Empty,
    [guid] $ControllerId = [guid]::Empty,
    [ValidateRange(1, 500)][int] $MaxRecords = 100
)
$ErrorActionPreference = 'Stop'

# Only complete, known metadata rows are accepted. Raw log lines and identifiers
# never appear in the JSON. The service log retains its installed ACL.
$guid = '[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}'
$time = '^(?<time>\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d) - '
$summary = $time + "Remote Support V3 input summary\. session=(?<session>$guid) controller=(?<controller>$guid) routeEpoch=(?<epoch>\d{1,19}) " +
    'attempted=(?<attempted>\d{1,10}) emitted=(?<emitted>\d{1,10}) injected=(?<injected>\d{1,10}) noOp=(?<noop>\d{1,10}) ' +
    'refused=(?<refused>\d{1,10}) acknowledged=(?<acknowledged>\d{1,10}) discarded=(?<discarded>\d{1,10}) ' +
    'timedOut=(?<timeout>True|False) lastStage=(?<stage>gateway_read|sequence_and_display_check|logon_check|helper_write|helper_ack|helper_refused|gateway_ack) ' +
    'outcome=(?<outcome>Unspecified|NativeRefused|HigherIntegrity|DesktopUnavailable|TargetChanged|LocalPriority|LocalStop|HeldReleaseFailed|LocalPriorityUnavailable|Expired) ' +
    'release=(?<release>Confirmed|Unconfirmed|HelperEnded)\.$'
$consent = $time + "Remote Support V3 input consent reply\. session=(?<session>$guid) controller=(?<controller>$guid) routeEpoch=(?<epoch>\d{1,19}) " +
    'decision=(?<decision>Allowed|Denied|ManagedAllowed|TargetUnavailable|DesktopUnavailable|LocalPriorityUnavailable)\.$'
$view = $time + "\[Gateway\] (?:Warning: )?Remote Support V3 view ended\. session=(?<session>$guid) connection=$guid epoch=(?<epoch>\d{1,20}) " +
    'stage=(?<stage>Stop|TargetUnavailable|CaptureFailed|DenyView) reason=(?<reason>Unspecified|LocalStop|HelperUnavailable|DesktopUnavailable|LogonChanged|PipeEof|PipeFailure|MediaTransport|OperatorStop|Cancelled|IntegrityFailure|AccessRefused|CaptureFailure) ' +
    'exitCode=(?<exit>unknown|-?\d{1,10}) firstFailure=.{0,1024}$'
$ready = $time + "\[Gateway\] Remote Support V3 control gateway admitted\. connection=$guid epoch=(?<epoch>\d{1,20})\.$"

$sessions = @{}
$controllers = @{}
$records = [Collections.Generic.Queue[object]]::new()
foreach ($line in Get-Content -LiteralPath $LogPath -Tail 5000 -ErrorAction Stop) {
    if ($line.Length -gt 2048) { continue }
    if ($line -match $summary) {
        $entry = [ordered]@{ event = 'inputSummary'; routeEpoch = $Matches.epoch; attempted = [long]$Matches.attempted
            emitted = [long]$Matches.emitted; injected = [long]$Matches.injected; noOp = [long]$Matches.noop
            refused = [long]$Matches.refused; acknowledged = [long]$Matches.acknowledged
            discarded = [long]$Matches.discarded; timedOut = $Matches.timeout -eq 'True'
            stage = $Matches.stage; outcome = $Matches.outcome; release = $Matches.release }
    } elseif ($line -match $consent) {
        $entry = [ordered]@{ event = 'inputConsent'; routeEpoch = $Matches.epoch; decision = $Matches.decision }
    } elseif ($line -match $view) {
        $entry = [ordered]@{ event = 'viewEnded'; connectionEpoch = $Matches.epoch; stage = $Matches.stage
            outcome = $Matches.reason; helperExit = $Matches.exit }
    } elseif ($line -match $ready) {
        $entry = [ordered]@{ event = 'controlAdmitted'; connectionEpoch = $Matches.epoch }
    } else { continue }

    if ($ControllerId -ne [guid]::Empty -and (!$Matches.controller -or [guid]$Matches.controller -ne $ControllerId)) { continue }
    if ($Matches.session) {
        if ($SessionId -ne [guid]::Empty -and [guid]$Matches.session -ne $SessionId) { continue }
        if (!$sessions.ContainsKey($Matches.session)) { $sessions[$Matches.session] = 'session-' + ($sessions.Count + 1) }
        $entry.session = $sessions[$Matches.session]
    }
    if ($Matches.controller) {
        if (!$controllers.ContainsKey($Matches.controller)) { $controllers[$Matches.controller] = 'grant-' + ($controllers.Count + 1) }
        $entry.grant = $controllers[$Matches.controller]
    }
    $entry.time = ([DateTimeOffset]::ParseExact($Matches.time, 'yyyy-MM-dd HH:mm:ss.fff zzz',
        [Globalization.CultureInfo]::InvariantCulture)).ToUniversalTime().ToString('o')
    if ($records.Count -eq $MaxRecords) { [void]$records.Dequeue() }
    $records.Enqueue($entry)
}
[ordered]@{ schema = 1; records = @($records.ToArray()) } | ConvertTo-Json -Depth 4
