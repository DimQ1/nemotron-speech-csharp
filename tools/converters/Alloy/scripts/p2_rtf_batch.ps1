# Phase 2: RTF, peak working set / private memory, first-text latency of the candidates, one WerEval run after another (run it on an idle CPU).
# usage: pwsh -File p2_rtf_batch.ps1 -Tag <label prefix> -Audio <dir> -Models "label=dir;label=dir" [-Extra "--streaming"]
# log: work/alloy/phase2/logs/rtf2.log (one line per run: TOTAL line of WerEval, peak memory, wall time)
param([string] $Audio, [string] $Models, [string] $Tag = "", [string] $Extra = "--streaming")
$wer = "E:\Learn\nemotron-speech-csharp\.claude\worktrees\agent-a555bdee20965aac5\tools\WerEval\bin\Release\net11.0\WerEval.dll"
$log = "E:\Learn\nemotron-speech-csharp\work\alloy\phase2\logs\rtf2.log"
foreach ($pair in ($Models -split ";" | Where-Object { $_ })) {
    $label, $dir = $pair -split "=", 2
    $argList = @($wer, "parakeet", $dir, $Audio) + ($Extra -split " " | Where-Object { $_ })
    $stdout = [IO.Path]::GetTempFileName()
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process dotnet -ArgumentList $argList -PassThru -NoNewWindow -RedirectStandardOutput $stdout -RedirectStandardError "$stdout.err"
    $peakWs = 0; $peakPriv = 0
    while (-not $p.HasExited) {
        try { $p.Refresh(); $peakWs = [Math]::Max($peakWs, $p.PeakWorkingSet64); $peakPriv = [Math]::Max($peakPriv, $p.PeakPagedMemorySize64) } catch {}
        Start-Sleep -Milliseconds 300
    }
    $sw.Stop()
    $tot = Get-Content $stdout | Where-Object { $_ -match "^TOTAL" }
    $line = "{0}{1} | {2} | {3} | peakWS {4:N0} MB | peakPrivate {5:N0} MB | wall {6:N0} s" -f $Tag, $label, ($tot[0] -replace "\s+", " "), ($tot[1] -replace "\s+", " "), ($peakWs / 1MB), ($peakPriv / 1MB), $sw.Elapsed.TotalSeconds
    Write-Output $line
    Add-Content -Path $log -Value $line
    Remove-Item $stdout, "$stdout.err" -ErrorAction SilentlyContinue
}
