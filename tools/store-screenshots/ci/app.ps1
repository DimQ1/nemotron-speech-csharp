# The app on a runner, shared by shoot.ps1 and meeting.ps1: settings, start and stop, MCP, imports, and a log line and a time
# limit for every step. Dot-sourced after drive.ps1 and screen.ps1; uses the caller's $Exe, $Models, $Audio, $Work.
$script:data = Get-Content "$PSScriptRoot\meetings.json" -Raw -Encoding utf8 | ConvertFrom-Json
$port = 47321

function Say($text) { Write-Host "$((Get-Date).ToString('HH:mm:ss')) $text" }

# A step that outlives its limit ends the script (a watchdog thread kills this process), so that nothing hangs unseen.
$script:deadline = [hashtable]::Synchronized(@{ At = [DateTime]::MaxValue; Step = ''; Done = $false })
$script:watchdog = Start-ThreadJob -StreamingHost $Host -ArgumentList $script:deadline, $PID {
    param($deadline, $me)
    while (-not $deadline.Done) {
        if ([DateTime]::Now -gt $deadline.At) {
            [Console]::WriteLine("::error::time limit of step '$($deadline.Step)'")
            Get-Process VoiceType.Uno -ErrorAction SilentlyContinue | Stop-Process -Force
            Stop-Process -Id $me -Force
        }
        Start-Sleep 2
    }
}
function Step([string]$name, [int]$seconds) { $script:deadline.Step = $name; $script:deadline.At = [DateTime]::Now.AddSeconds($seconds); Say "== $name (limit $seconds s)" }
function Stop-Watchdog { $script:deadline.Done = $true }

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

# The window alone, exactly 1920x1080: a window with a title bar cannot be taller than the screen, so its frame goes.
function Set-Borderless {
    $style = [CiKeys]::GetWindowLong($script:h, -16)
    [void][CiKeys]::SetWindowLong($script:h, -16, $style -band (-bnot 0x00C40000))   # WS_CAPTION | WS_THICKFRAME
    [void][StoreShot]::SetWindowPos($script:h, [IntPtr]::Zero, 0, 0, 1920, 1080, 0x0060)   # SWP_FRAMECHANGED | SWP_SHOWWINDOW
    Start-Sleep 2
}

function Save-Window([string]$file) {
    Set-Borderless
    # A real click on an empty part of the header takes the keyboard focus frame off whatever was opened last.
    [CiKeys]::Click(1150, 40)
    [void][CiKeys]::SetCursorPos(1919, 500)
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
        if ($status -match '"importRunning"\s*:\s*false' -and $status -match '"unfinished"\s*:\s*0') { break }
    }
    Say $status
    Start-Sleep 15   # the speaker job follows the recognition
    for ($i = 0; $i -lt 60; $i++) {
        $speakers = Invoke-Mcp $root 'list_speakers' @{ recordingId = $id }
        if ($speakers -match '"hasLayer"\s*:\s*true|"talkSeconds"') { break }
        Start-Sleep 5
    }
    Start-Sleep 10   # voices are identified after the layer is saved
    # Speakers are numbered in the order of their first turns (p1, p2 ...); one the voice library knows already has its name.
    $speakers = Invoke-Mcp $root 'list_speakers' @{ recordingId = $id }
    Write-Host $speakers
    $order = @($recording.turns | ForEach-Object { $_[0] } | Select-Object -Unique)
    $people = @(($speakers | ConvertFrom-Json).speakers | Sort-Object id)
    if ($people.Count -ne $order.Count) {
        # Do not guess which person is which: the recording stays as the app made it.
        Write-Warning "$key : $($people.Count) speakers found, $($order.Count) speak"
        $order = @()
    }
    for ($i = 0; $i -lt $order.Count; $i++) {
        if (-not $people[$i].hasOwnName) { Write-Host (Invoke-Mcp $root 'rename_speaker' @{ recordingId = $id; speaker = $people[$i].id; newName = $order[$i] }) }
        elseif ($people[$i].name -ne $order[$i]) { Write-Warning "$key : $($people[$i].id) is $($people[$i].name), the script says $($order[$i])" }
    }
    Write-Host (Invoke-Mcp $root 'rename_recording' @{ recordingId = $id; title = $recording.title })
    Start-Sleep 5
    Write-Host (Invoke-Mcp $root 'get_transcript' @{ recordingId = $id })
}

