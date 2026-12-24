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
. "$PSScriptRoot\app.ps1"

New-Item -ItemType Directory -Force $Work, $Out, "$Work\logs" | Out-Null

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
    Step "pictures: $lang" 1200
    $target = @{ 'en' = 'es'; 'zh-CN' = 'zh'; 'pt-BR' = 'pt' }[$lang]; if (-not $target) { $target = $lang }
    $dir = "$Out\$lang"; New-Item -ItemType Directory -Force $dir | Out-Null
    $root = "$Work\run-$lang"
    Remove-Item $root -Recurse -Force -ErrorAction SilentlyContinue
    Copy-Item "$Work\seed" $root -Recurse
    Write-Settings $root $lang $target $true $true

    # 01 and 02: the meeting, live.
    Start-App $root @{ VOICETYPE_MEETING_FAKE = '1200' }
    Set-Window 30 30 1300 990
    $banner = $null
    for ($i = 0; $i -lt 240 -and -not $banner; $i++) { Start-Sleep -Milliseconds 500; $banner = Find-ById 'MeetingBannerRecord' }
    if (-not $banner) { throw 'no meeting offer' }
    $offered = Get-Date
    Start-Sleep -Milliseconds 1200
    Save-Screen "$dir\01-meeting-offer.png"
    # 06: the answer comes 12 s after the offer (the notification is gone by then); the transcript starts with what was said before it.
    while (((Get-Date) - $offered).TotalSeconds -lt 12) { Start-Sleep -Milliseconds 250 }
    $banner.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    Start-Sleep 4
    # The keyboard focus moves to "Clear transcript" when the banner goes: a click on an empty part of the header takes it off.
    [CiKeys]::Click(900, 117)
    [void][CiKeys]::SetCursorPos(1919, 500)
    # A few seconds more until the first reply has its name (not more: the catching up line has to be there).
    for ($i = 0; $i -lt 6 -and (Get-Text) -notmatch '(?m)^Anna\b'; $i++) { Start-Sleep -Milliseconds 500 }
    Start-Sleep -Milliseconds 700
    Save-Screen "$dir\06-meeting-recording.png"
    Get-Text | Set-Content "$Work\logs\$lang-recording.txt" -Encoding utf8
    Set-Borderless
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
    $speakers = Invoke-Mcp $root 'list_speakers' @{ recordingId = $id }
    Write-Host $speakers
    $expected = @($script:data.recordings.weekly.turns | ForEach-Object { $_[0] } | Select-Object -Unique)
    $found = @(($speakers | ConvertFrom-Json).speakers)
    Stop-App
    if ($found.Count -ne $expected.Count) { throw "weekly : $($found.Count) speakers found after the offline job, $($expected.Count) speak (recording $id)" }

    # 03: History with the meeting open.
    Start-App $root
    Start-Sleep 8
    Set-Borderless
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
        Set-Borderless
        Start-Sleep 2
        if ($page[0] -eq 'history-settings') {
            # The Voices group is the last one of the page: to the end of every scrolling area.
            foreach ($el in [Windows.Automation.AutomationElement]::FromHandle($script:h).FindAll([Windows.Automation.TreeScope]::Descendants,
                    (New-Object Windows.Automation.PropertyCondition ([Windows.Automation.AutomationElement]::IsScrollPatternAvailableProperty), $true))) {
                $scroll = $el.GetCurrentPattern([Windows.Automation.ScrollPattern]::Pattern)
                if ($scroll.Current.VerticallyScrollable) { $scroll.SetScrollPercent(-1, 100); Start-Sleep 1; $scroll.SetScrollPercent(-1, 100) }
            }
            Start-Sleep 2
            # The people with their names are in the sheet behind "Manage voices".
            Invoke-ByName $script:h (L $lang 'Voices.Settings.Manage') 4000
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
    Step 'seed: the recordings of the past' 900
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
    Stop-Watchdog
    if ($script:background) { Stop-Process -Id $script:background.Id -Force -ErrorAction SilentlyContinue }
}
