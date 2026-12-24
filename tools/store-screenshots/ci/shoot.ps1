# The Store pictures on a CI runner: the DEBUG build of the Windows head, synthetic meetings, its own screen.
# Never run on a developer's computer: it takes over the screen.
#   pwsh shoot.ps1 -Exe <VoiceType.Uno.exe> -Models <models root> -Audio <folder of make_audio.py> -Work <dir> -Out <dir> -Langs en,ru
param(
    [Parameter(Mandatory)][string]$Exe, [Parameter(Mandatory)][string]$Models, [Parameter(Mandatory)][string]$Audio,
    [Parameter(Mandatory)][string]$Work, [Parameter(Mandatory)][string]$Out, [string[]]$Langs = @('en'))
$ErrorActionPreference = 'Stop'
if (-not $env:GITHUB_ACTIONS) { throw 'Only for a CI runner.' }
$Langs = @($Langs -split ',')
. "$PSScriptRoot\..\drive.ps1"
. "$PSScriptRoot\screen.ps1"

$script:data = Get-Content "$PSScriptRoot\meetings.json" -Raw -Encoding utf8 | ConvertFrom-Json
$port = 47321
New-Item -ItemType Directory -Force $Work, $Out, "$Work\logs" | Out-Null

# -- the app ----------------------------------------------------------------
function Write-Settings([string]$root, [string]$lang, [string]$target, [bool]$translate, [bool]$meetings) {
    $file = "$root\settings.json"
    $s = if (Test-Path $file) { Get-Content $file -Raw -Encoding utf8 | ConvertFrom-Json -AsHashtable } else { @{} }
    $values = @{
        UiLanguage = $lang; SpokenLanguages = @('en'); Language = 'en'; FirstRunCompleted = $true; CheckUpdatesOnStart = $false
        ModelsRootPath = $Models; SelectedModel = 'parakeet-ultra-onnx-int4-v2'; ModelPath = "$Models\asr\parakeet-ultra-onnx-int4-v2"
        IsTextInjectionEnabled = $false; AlwaysOnTop = $false; TranslationEnabled = $translate; TranslationTargetLanguage = $target
    }
    foreach ($k in $values.Keys) { $s[$k] = $values[$k] }
    if (-not $s.Meetings) { $s.Meetings = @{} }
    $s.Meetings.Enabled = $meetings
    if (-not $s.Mcp) { $s.Mcp = @{} }
    $s.Mcp.Enabled = $true; $s.Mcp.Port = $port
    if (-not $s.History) { $s.History = @{} }
    if (-not $s.History.Speakers) { $s.History.Speakers = @{} }
    $s.History.AutoTitles = $false
    $s.History.Speakers.LiveLabels = $true
    $s.History.Speakers.AutoAfterStop = 'Best'
    if (-not $s.History.Speakers.Voices) { $s.History.Speakers.Voices = @{} }
    $s.History.Speakers.Voices.Enabled = $true
    $s | ConvertTo-Json -Depth 20 | Set-Content $file -Encoding utf8
}

function Start-App([string]$root, [hashtable]$env = @{}) {
    $vars = @{ VOICETYPE_DATA_ROOT = $root; VOICETYPE_FILE_AUDIO = "$Audio\weekly.wav"; VOICETYPE_MEETING_FAKE = ''; VOICETYPE_START_PAGE = ''; VOICETYPE_MEETING_LOG = '1' }
    foreach ($k in $env.Keys) { $vars[$k] = $env[$k] }
    foreach ($k in $vars.Keys) { [Environment]::SetEnvironmentVariable($k, $vars[$k]) }
    $script:app = Start-Process $Exe -PassThru -WorkingDirectory (Split-Path $Exe)
    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep -Milliseconds 500
        $script:app.Refresh()
        if ($script:app.HasExited) { throw "the app ended with $($script:app.ExitCode)" }
        if ($script:app.MainWindowHandle -ne 0) { $script:h = $script:app.MainWindowHandle; return }
    }
    throw 'no window'
}

function Stop-App {
    if (-not $script:app -or $script:app.HasExited) { return }
    [void]$script:app.CloseMainWindow()
    if (-not $script:app.WaitForExit(30000)) { Stop-Process -Id $script:app.Id -Force; 'the app had to be killed' }
    Start-Sleep 2
}

# -- MCP (stateless Streamable HTTP inside the app) --------------------------
function Invoke-Mcp([string]$root, [string]$tool, [hashtable]$arguments = @{}) {
    $token = $null
    for ($i = 0; $i -lt 60; $i++) {
        try {
            $token = (Get-Content "$root\mcp-token.txt" -Raw).Trim()
            $body = @{ jsonrpc = '2.0'; id = 1; method = 'tools/call'; params = @{ name = $tool; arguments = $arguments } } | ConvertTo-Json -Depth 10
            $r = Invoke-WebRequest "http://127.0.0.1:$port/mcp" -Method Post -ContentType 'application/json' -TimeoutSec 120 `
                -Headers @{ Authorization = "Bearer $token"; Accept = 'application/json, text/event-stream' } -Body ([Text.Encoding]::UTF8.GetBytes($body))
            break
        }
        catch { if ($i -eq 59) { throw }; Start-Sleep 2 }
    }
    $text = if ($r.Content -is [byte[]]) { [Text.Encoding]::UTF8.GetString($r.Content) } else { $r.Content }
    $json = if ($text -match '(?m)^data: (.+)$') { $Matches[1] } else { $text }
    $reply = $json | ConvertFrom-Json
    if ($reply.error) { throw "$tool : $($reply.error.message)" }
    $answer = ($reply.result.content | ForEach-Object { $_.text }) -join "`n"
    if ($reply.result.isError) { throw "$tool : $answer" }
    return $answer
}

# -- pictures ----------------------------------------------------------------
function Set-Window([int]$x, [int]$y, [int]$w, [int]$h) {
    [void][StoreShot]::SetWindowPos($script:h, [IntPtr]::Zero, $x, $y, $w, $h, 0x0040)
    [void][StoreShot]::SetForegroundWindow($script:h)
    Start-Sleep 1
}

# The window alone, its client area exactly 1920x1080.
function Save-Window([string]$file) {
    Set-ClientSize $script:h 1920 1080 0 0
    Start-Sleep 2
    Save-Client $script:h $file
}

function Find-ById([string]$id) {
    $cond = New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::AutomationIdProperty), $id
    [Windows.Automation.AutomationElement]::FromHandle($script:h).FindFirst([Windows.Automation.TreeScope]::Descendants, $cond)
}

function Get-Text { (Get-Names $script:h 800) -join "`n" }

# Wait until the window's texts stay the same for $still seconds (recognition and translation have caught up).
function Wait-Still([string]$must, [int]$still = 30, [int]$seconds = 600) {
    $deadline = (Get-Date).AddSeconds($seconds); $last = ''; $since = Get-Date
    while ((Get-Date) -lt $deadline) {
        Start-Sleep 5
        # Level meters and the elapsed time change all the time.
        $now = (Get-Names $script:h 800 | Where-Object { $_ -notmatch '\d{1,2}:\d\d|dB' }) -join "`n"
        if ($now -ne $last) { $last = $now; $since = Get-Date; continue }
        if (((Get-Date) - $since).TotalSeconds -ge $still -and $now -match $must) { return }
    }
    Write-Warning "the window did not come to rest with /$must/"
}

# Which invented person is which "Speaker N": the script turn each transcript line shares most words with.
function Get-SpeakerNames([string]$transcript, $recording) {
    $votes = @{}
    foreach ($line in $transcript -split "`n") {
        if ($line -notmatch '^\[[^\]]+\]\s*([^:\[\]]{1,40}):\s*(.+)$') { continue }
        $label = $Matches[1].Trim(); $words = @($Matches[2].ToLowerInvariant() -split '\W+' | Where-Object { $_.Length -gt 3 })
        $best = $null; $score = 0
        foreach ($turn in $recording.turns) {
            $said = @($turn[1].ToLowerInvariant() -split '\W+')
            $n = @($words | Where-Object { $said -contains $_ }).Count
            if ($n -gt $score) { $score = $n; $best = $turn[0] }
        }
        if ($best) { if (-not $votes[$label]) { $votes[$label] = @{} }; $votes[$label][$best] = $score + $votes[$label][$best] }
    }
    $names = @{}
    foreach ($label in $votes.Keys) { $names[$label] = ($votes[$label].GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 1).Key }
    return $names
}

# -- 1. the recordings of the past: import, recognize, name the voices ---------
function Import-Meeting([string]$root, [string]$key, [datetime]$ended) {
    $recording = $script:data.recordings.$key
    $file = "$Work\import\$($recording.title).wav"
    New-Item -ItemType Directory -Force "$Work\import" | Out-Null
    Copy-Item "$Audio\$key.wav" $file
    (Get-Item $file).LastWriteTime = $ended
    $reply = Invoke-Mcp $root 'import_audio_files' @{ paths = @($file); mode = 'sequential' }
    Write-Host $reply
    $id = ($reply | Select-String -Pattern '"recordingId"\s*:\s*"([^"]+)"').Matches[0].Groups[1].Value
    for ($i = 0; $i -lt 120; $i++) {
        Start-Sleep 5
        $status = Invoke-Mcp $root 'import_status' @{}
        if ($status -match '"(isRunning|running)"\s*:\s*false' -and $status -notmatch '(?i)"(queued|running|pending|waiting)"') { break }
    }
    Write-Host $status
    Start-Sleep 15   # the speaker job follows the recognition
    for ($i = 0; $i -lt 60; $i++) {
        $speakers = Invoke-Mcp $root 'list_speakers' @{ recordingId = $id }
        if ($speakers -match '"hasLayer"\s*:\s*true|"talkSeconds"') { break }
        Start-Sleep 5
    }
    Start-Sleep 10   # voices are identified after the layer is saved
    $transcript = Invoke-Mcp $root 'get_transcript' @{ recordingId = $id }
    Write-Host $transcript
    Write-Host (Invoke-Mcp $root 'list_speakers' @{ recordingId = $id })
    $names = Get-SpeakerNames $transcript $recording
    foreach ($label in $names.Keys) {
        if ($label -ne $names[$label]) { Write-Host (Invoke-Mcp $root 'rename_speaker' @{ recordingId = $id; speaker = $label; newName = $names[$label] }) }
    }
    Write-Host (Invoke-Mcp $root 'rename_recording' @{ recordingId = $id; title = $recording.title })
    Start-Sleep 5
    Write-Host (Invoke-Mcp $root 'get_transcript' @{ recordingId = $id })
}

function New-Seed {
    $root = "$Work\seed"
    if (Test-Path "$root\voices\library.json") { return }
    New-Item -ItemType Directory -Force $root | Out-Null
    Write-Settings $root 'en' 'es' $false $false
    Start-App $root
    Start-Sleep 10
    Import-Meeting $root 'kickoff' (Get-Date).Date.AddDays(-7).AddHours(10)
    Import-Meeting $root 'design' (Get-Date).Date.AddDays(-2).AddHours(15)
    Stop-App
}

# -- 2. one language ----------------------------------------------------------
function Shoot-Language([string]$lang) {
    $target = @{ 'en' = 'es'; 'zh-CN' = 'zh'; 'pt-BR' = 'pt' }[$lang]; if (-not $target) { $target = $lang }
    $dir = "$Out\$lang"; New-Item -ItemType Directory -Force $dir | Out-Null
    $root = "$Work\run-$lang"
    Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item "$Work\seed" $root -Recurse
    Write-Settings $root $lang $target $true $true

    # 01 and 02: the meeting, live.
    Start-App $root @{ VOICETYPE_MEETING_FAKE = '1200' }
    Set-Window 40 30 1330 990
    $banner = $null
    for ($i = 0; $i -lt 240 -and -not $banner; $i++) { Start-Sleep -Milliseconds 500; $banner = Find-ById 'MeetingBannerRecord' }
    if (-not $banner) { throw 'no meeting offer' }
    Start-Sleep -Milliseconds 1200
    Save-Screen "$dir\01-meeting-offer.png"
    $banner.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep 2
    Set-ClientSize $script:h 1920 1080 0 0
    Wait-Still '(?i)tomorrow' 40 600
    Save-Window "$dir\02-live-speakers.png"
    Get-Text | Set-Content "$Work\logs\$lang-live.txt" -Encoding utf8
    Write-Host (Invoke-Mcp $root 'stop_recording')
    Start-Sleep 60   # the speaker job after the recording
    $list = Invoke-Mcp $root 'list_recordings'
    Write-Host $list
    $id = ($list | Select-String -Pattern '"(?:recordingId|id)"\s*:\s*"([^"]+)"').Matches[0].Groups[1].Value
    Write-Host (Invoke-Mcp $root 'rename_recording' @{ recordingId = $id; title = $script:data.recordings.weekly.title })
    Write-Host (Invoke-Mcp $root 'get_transcript' @{ recordingId = $id })
    Stop-App

    # 03: History with the meeting open.
    Start-App $root
    Start-Sleep 8
    Set-ClientSize $script:h 1920 1080 0 0
    Invoke-ByName $script:h (L $lang 'Main.TopBar.OpenMenu') 1500
    Invoke-ByName $script:h (L $lang 'Main.Menu.History') 4000
    $title = [regex]::Escape($script:data.recordings.weekly.title)
    $row = (Get-Names $script:h 600 | Where-Object { $_ -match "^$title.*\[(Button|ListItem)\]" } | Select-Object -First 1) -replace ' \[[A-Za-z]+\]$', ''
    if ($row) { Invoke-ByName $script:h $row 4000 } else { Write-Warning 'row of the meeting not found' }
    Save-Window "$dir\03-history-speakers.png"
    Get-Text | Set-Content "$Work\logs\$lang-history.txt" -Encoding utf8
    Stop-App

    # 04, 05: settings.
    foreach ($page in @(@('settings:meetings', '04-meetings-settings.png'), @('history-settings', '05-voices.png'))) {
        Start-App $root @{ VOICETYPE_START_PAGE = $page[0] }
        Start-Sleep 8
        Set-ClientSize $script:h 1920 1080 0 0
        Start-Sleep 2
        if ($page[0] -eq 'history-settings') {
            # Down to the Voices group (the end of the page is checked by eye).
            $last = (Get-Names $script:h 600) -join "`n"
            foreach ($el in [Windows.Automation.AutomationElement]::FromHandle($script:h).FindAll([Windows.Automation.TreeScope]::Descendants,
                    (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::IsScrollPatternAvailableProperty), $true))) {
                $scroll = $el.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
                if ($scroll.Current.VerticallyScrollable) {
                    $voices = $el.FindFirst([Windows.Automation.TreeScope]::Descendants, (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::NameProperty), 'Anna'))
                    $item = $null
                    if ($voices -and $voices.TryGetCurrentPattern([Windows.Automation.ScrollItemPattern]::Pattern, [ref]$item)) { $item.ScrollIntoView() }
                    else { $scroll.SetScrollPercent(-1, 55) }
                }
            }
            Start-Sleep 2
        }
        Save-Window "$dir\$($page[1])"
        Get-Text | Set-Content "$Work\logs\$lang-$($page[0] -replace ':', '-').txt" -Encoding utf8
        Stop-App
    }
    Copy-Item "$root\*.log" "$Work\logs" -ErrorAction SilentlyContinue
}

# -- the screen ---------------------------------------------------------------
$theme = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize'
New-Item $theme -Force | Out-Null
Set-ItemProperty $theme AppsUseLightTheme 0 -Type DWord
Set-ItemProperty $theme SystemUsesLightTheme 0 -Type DWord
Set-ScreenSize 1920 1080
Set-ScreenScale 150
Start-Sleep 3
$script:probeDir = "$Work\logs\"
Disable-DoNotDisturb
Show-Background

try {
    New-Seed
    foreach ($lang in $Langs) { Shoot-Language $lang; "done $lang" }
}
catch {
    Save-Screen "$Work\logs\failure.png"
    if ($script:app -and -not $script:app.HasExited) { try { Get-Text | Set-Content "$Work\logs\failure.txt" -Encoding utf8 } catch { } }
    Get-ChildItem $Work -Recurse -Filter *.log -ErrorAction SilentlyContinue | Where-Object FullName -notlike "$Work\logs\*" | ForEach-Object { Copy-Item $_.FullName "$Work\logs\$($_.Directory.Name)-$($_.Name)" }
    throw
}
finally {
    Stop-App
    if ($script:background) { Stop-Process -Id $script:background.Id -Force -ErrorAction SilentlyContinue }
}
