# Facts about a runner's screen: session, shell, resolution, scale, notifications. Writes a full-screen picture.
param([string]$Out = 'build/probe')
$ErrorActionPreference = 'Continue'
New-Item -ItemType Directory -Force $Out | Out-Null
. "$PSScriptRoot\screen.ps1"
"session: $([Diagnostics.Process]::GetCurrentProcess().SessionId)  user: $env:USERNAME  interactive: $([Environment]::UserInteractive)"
"explorer: $((Get-Process explorer -ErrorAction SilentlyContinue | ForEach-Object { $_.SessionId }) -join ',')"
"os: $((Get-CimInstance Win32_OperatingSystem).Caption)"
"before: $(Get-ScreenInfo)"
Set-ScreenSize 1920 1080
"after resolution: $(Get-ScreenInfo)"
Set-ScreenScale 150
Start-Sleep 3
"after scale: $(Get-ScreenInfo)"
$script:probeDir = "$Out/"
Disable-DoNotDisturb
Save-Screen "$Out/after-dnd.png"
Show-Background
Add-Type -AssemblyName System.Windows.Forms, System.Drawing
$n = New-Object System.Windows.Forms.NotifyIcon
$n.Icon = [System.Drawing.SystemIcons]::Information; $n.Visible = $true
$n.ShowBalloonTip(10000, 'Probe notification', 'Is a notification shown on this runner?', [System.Windows.Forms.ToolTipIcon]::Info)
for ($i = 0; $i -lt 8; $i++) { [System.Windows.Forms.Application]::DoEvents(); Start-Sleep -Milliseconds 500 }
Save-Screen "$Out/screen.png"
$n.Dispose()
Add-Type -AssemblyName System.Speech
"voices: $((New-Object System.Speech.Synthesis.SpeechSynthesizer).GetInstalledVoices().VoiceInfo.Name -join '; ')"
