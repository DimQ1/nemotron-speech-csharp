# Installs the signed Microsoft Store package and starts it twice (.github/workflows/store-package-smoke.yml).
# For a throw-away runner only: it installs the REAL package identity and trusts its certificate for the whole machine.
param(
    [Parameter(Mandatory)] [string]$Packages,
    [Parameter(Mandatory)] [string]$Out
)
$ErrorActionPreference = 'Stop'
if (-not $env:GITHUB_ACTIONS) { throw 'This script is for a CI runner: on a computer with VoiceType it would replace the installed app. Use build-store-msix.ps1 -Preview -Install there.' }

New-Item -ItemType Directory -Force $Out | Out-Null
$msix = Get-ChildItem $Packages -Filter '*_signed.msix' | Select-Object -First 1
if (-not $msix) { throw "No signed package in $Packages" }

$cer = Join-Path $Out 'smoke.cer'
$certificate = (Get-AuthenticodeSignature $msix.FullName).SignerCertificate
[IO.File]::WriteAllBytes($cer, $certificate.Export('Cert'))
Import-Certificate -FilePath $cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople | Out-Null
Add-AppxPackage -Path $msix.FullName
$package = Get-AppxPackage -Name 'DimQ1.VoiceType'
if (-not $package) { throw 'The package is not installed' }
"installed $($package.PackageFullName)"

$data = Join-Path $env:LOCALAPPDATA "Packages\$($package.PackageFamilyName)\LocalCache\Local\VoiceType"
$failures = @()

function Get-App { Get-Process -Name 'VoiceType.Uno' -ErrorAction SilentlyContinue }

function Start-Once([string]$Name, [int]$Seconds, [switch]$CloseWindow) {
    $since = Get-Date
    Start-Process explorer.exe "shell:AppsFolder\$($package.PackageFamilyName)!App"
    for ($i = 0; $i -lt 30 -and -not (Get-App); $i++) { Start-Sleep 1 }
    $app = Get-App | Select-Object -First 1
    if (-not $app) { return "${Name}: the program did not start" }
    Start-Sleep $Seconds
    $app.Refresh()
    if ($app.HasExited) { return "${Name}: the program ended by itself with code $($app.ExitCode)" }
    if ($app.MainWindowHandle -eq 0) { "${Name}: no window" }
    if (-not $app.Responding) { "${Name}: the window does not answer" }
    Write-Host "${Name}: window '$($app.MainWindowTitle)', $([int]($app.WorkingSet64 / 1MB)) MB, alive after $Seconds s"
    if ($CloseWindow) {
        [void]$app.CloseMainWindow()
        Start-Sleep 5
        $app.Refresh()
        if ($app.HasExited) { "${Name}: closing the window ended the program although it is to stay in the tray" }
        else { Write-Host "${Name}: stays in the tray after the window is closed" }
    }
    Get-App | Stop-Process -Force
    Start-Sleep 2
    $crashes = Get-WinEvent -FilterHashtable @{ LogName = 'Application'; Id = 1000, 1026; StartTime = $since } -ErrorAction SilentlyContinue |
        Where-Object Message -match 'VoiceType'
    foreach ($crash in $crashes) { "${Name}: $($crash.Message.Split("`n")[0..3] -join ' ')" }
}

$failures += Start-Once 'new user' 25

$settings = Join-Path $data 'settings.json'
$json = if (Test-Path $settings) { Get-Content $settings -Raw | ConvertFrom-Json -AsHashtable } else { @{} }
Write-Host "data folder: $data, settings written by the first start: $(Test-Path $settings)"
$json['UiLanguage'] = 'en'
$json['SpokenLanguages'] = @('en')
$json['Meetings'] = @{ Enabled = $true; Mode = 'Offer'; StayInTray = $true }
New-Item -ItemType Directory -Force $data | Out-Null
$json | ConvertTo-Json -Depth 20 | Set-Content $settings

$failures += Start-Once 'meetings on' 25 -CloseWindow

Get-ChildItem $data -File -ErrorAction SilentlyContinue | Where-Object Name -ne 'mcp-token.txt' | Copy-Item -Destination $Out
$errors = Join-Path $data 'errors.log'
if (Test-Path $errors) { Write-Host '--- errors.log'; Get-Content $errors }
$failures = @($failures | Where-Object { $_ })
if ($failures) { $failures | ForEach-Object { Write-Host "::error::$_" }; exit 1 }
Write-Host 'The package installs, starts and keeps running.'
