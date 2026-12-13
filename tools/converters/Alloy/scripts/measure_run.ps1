# One WerEval run with the process' peak working set / peak private memory and the wall time, for the alloy comparison tables.
# usage: measure_run.ps1 -Label x -Provider parakeet|nemotron -Model <dir> -Audio <dir> [-Max N] [-Extra "--right 0.64"] [-Out <log>]
param(
    [Parameter(Mandatory)] [string] $Label,
    [Parameter(Mandatory)] [string] $Provider,
    [Parameter(Mandatory)] [string] $Model,
    [Parameter(Mandatory)] [string] $Audio,
    [int] $Max = 0,
    [string] $Extra = "--streaming",
    [string] $Out = ""
)
$wer = "E:\Learn\nemotron-speech-csharp\.claude\worktrees\agent-a9bb980e61e9f10a5\tools\WerEval\bin\Release\net11.0\WerEval.dll"
$argList = @($wer, $Provider, $Model, $Audio) + ($Extra -split " " | Where-Object { $_ }) + $(if ($Max -gt 0) { @("--max", $Max) } else { @() })
$stdout = [IO.Path]::GetTempFileName()
$sw = [Diagnostics.Stopwatch]::StartNew()
$p = Start-Process dotnet -ArgumentList $argList -PassThru -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError "$stdout.err"
$peakWs = 0; $peakPriv = 0
while (-not $p.HasExited) {
    try { $p.Refresh(); $peakWs = [Math]::Max($peakWs, $p.PeakWorkingSet64); $peakPriv = [Math]::Max($peakPriv, $p.PeakPagedMemorySize64) } catch {}
    Start-Sleep -Milliseconds 300
}
$sw.Stop()
$total = (Get-Content $stdout | Where-Object { $_ -match "^TOTAL" } | Select-Object -First 1)
$line = "{0} | {1} | peakWS {2:N0} MB | peakPrivate {3:N0} MB | wall {4:N0} s" -f $Label, $total, ($peakWs / 1MB), ($peakPriv / 1MB), $sw.Elapsed.TotalSeconds
Write-Output $line
if ($Out) { Add-Content -Path $Out -Value $line; Copy-Item $stdout ($Out + "." + $Label + ".txt") -Force }
Remove-Item $stdout, "$stdout.err" -ErrorAction SilentlyContinue
