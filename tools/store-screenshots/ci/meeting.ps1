# The whole meeting path on a runner's real Windows desktop, with synthetic voices; no pictures are needed for it to pass:
# the call starts, the offer appears, it is accepted late, the earlier words and the live ones arrive with speakers, the call
# ends, the recording is finished and stands in History. Never run on a developer's computer.
#   pwsh meeting.ps1 -Exe <VoiceType.Uno.exe> -Models <models root> -Audio <folder of make_audio.py> -Work <dir>
param([Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Models, [Parameter(Mandatory)][string]$Audio, [Parameter(Mandatory)][string]$Work)
$ErrorActionPreference = 'Stop'
if (-not $env:GITHUB_ACTIONS) { throw 'Only for a CI runner.' }
. "$PSScriptRoot\..\drive.ps1"
. "$PSScriptRoot\screen.ps1"
. "$PSScriptRoot\app.ps1"
New-Item -ItemType Directory -Force "$Work\logs" | Out-Null
Set-ScreenSize 1920 1080   # the screen only: scale, notifications and the desktop stay as the image has them

$root = "$Work\meeting"
New-Item -ItemType Directory -Force $root | Out-Null
$failed = @()
function Check([string]$what, [bool]$ok) { Say "$(if ($ok) { 'PASS' } else { 'FAIL' }): $what"; if (-not $ok) { $script:failed += $what } }

try {
    Step 'seed: import the kickoff and name its speakers (the voice library learns them)' 420
    Write-Settings $root 'en' 'es' $false $false
    Start-App $root
    try { Import-Meeting $root 'kickoff' (Get-Date).Date.AddDays(-7).AddHours(10) }
    catch { Say "seeding failed, the meeting is tested without known voices: $_" }
    Stop-App

    Step 'start the app with a pretended call over the weekly meeting' 120
    Write-Settings $root 'en' 'es' $false $true
    $callSeconds = 130
    Start-App $root @{ VOICETYPE_MEETING_FAKE = "$callSeconds" }
    $started = Get-Date

    Step 'wait for the offer' 120
    $banner = $null
    for ($i = 0; $i -lt 180 -and -not $banner; $i++) { Start-Sleep -Milliseconds 500; $banner = Find-ById 'MeetingBannerRecord' }
    Check "the offer appears in the window ($([int]((Get-Date) - $started).TotalSeconds) s after the start)" ([bool]$banner)
    if (-not $banner) { throw 'no meeting offer' }
    Save-Screen "$Work\logs\offer.png"

    Step 'answer late: 25 seconds of the call have passed' 90
    Start-Sleep 25
    Check 'nothing is recorded before the answer' ((Invoke-Mcp $root 'recording_status') -match '"(isRecording|recording)"\s*:\s*false')
    $banner = Find-ById 'MeetingBannerRecord'
    $banner.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Say "accepted $([int]((Get-Date) - $started).TotalSeconds) s after the start"

    Step 'live text while the call goes on' 200
    $seen = ''; $live = ''
    for ($i = 0; $i -lt 30; $i++) {
        Start-Sleep 5
        $status = Invoke-Mcp $root 'recording_status'
        if ($status -notmatch '"(isRecording|recording)"\s*:\s*true') { break }
        $live = Invoke-Mcp $root 'get_live_text'
        if ($live -ne $seen) { Say "live: $live"; $seen = $live; Get-Text | Set-Content "$Work\logs\live-window.txt" -Encoding utf8; Save-Screen "$Work\logs\live.png" }
    }
    Say "status after the loop: $status"
    Check 'the words from before the answer are there' ($seen -match '(?i)quick round')
    Check 'the live text goes on to the later turns' ($seen -match '(?i)(smallest screen|five phones|release notes)')
    $window = Get-Content "$Work\logs\live-window.txt" -Raw -ErrorAction SilentlyContinue
    Check 'speaker names or labels in the window' ($window -match '(Anna|Priya|Marco|Tom|Voice \d|Speaker \d)')

    Step 'the call ends and the recording finishes by itself' 240
    for ($i = 0; $i -lt 40; $i++) {
        $status = Invoke-Mcp $root 'recording_status'
        if ($status -match '"(isRecording|recording)"\s*:\s*false') { break }
        Start-Sleep 5
    }
    Say "status: $status"
    Check 'the recording stops after the call' ($status -match '"(isRecording|recording)"\s*:\s*false')

    Step 'the recording in History, with speakers' 180
    Start-Sleep 60   # the speaker job after the recording
    $list = Invoke-Mcp $root 'list_recordings'
    Say $list
    $ids = @(($list | Select-String -Pattern '"(?:recordingId|id)"\s*:\s*"([^"]+)"' -AllMatches).Matches | ForEach-Object { $_.Groups[1].Value })
    $id = $null
    foreach ($candidate in $ids) { if ((Invoke-Mcp $root 'get_transcript' @{ recordingId = $candidate }) -match '(?i)quick round') { $id = $candidate } }
    Check 'the meeting stands in History' ([bool]$id)
    if ($id) {
        $transcript = Invoke-Mcp $root 'get_transcript' @{ recordingId = $id }
        Say $transcript
        $speakers = Invoke-Mcp $root 'list_speakers' @{ recordingId = $id }
        Say $speakers
        Check 'the whole call is in the transcript' ($transcript -match '(?i)release notes')
        Check 'it has speakers' ($speakers -match '"talkSeconds"')
    }
    Get-Text | Set-Content "$Work\logs\end-window.txt" -Encoding utf8
    Save-Screen "$Work\logs\end.png"
    Stop-App
}
catch {
    Say "ERROR: $_ $($_.ScriptStackTrace)"
    try { Save-Screen "$Work\logs\failure.png"; Get-Text | Set-Content "$Work\logs\failure.txt" -Encoding utf8 } catch { Say "no failure picture: $_" }
    $failed += "$_"
}
finally {
    Stop-App
    Stop-Watchdog
}
if ($failed) { throw "meeting path failed: $($failed -join '; ')" }
Say 'meeting path passed'
