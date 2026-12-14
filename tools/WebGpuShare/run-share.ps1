<#
Runs WebGpuShare in CHILD processes with a time limit and records exit code, duration and output of every run.
  pwsh run-share.ps1 -Sharing serial -Components asr,diar,embed -Loops 2 [-Paced] -Runs 10 -TimeLimit 300 -Log F:\...\share.log
Exit codes: 0 ok; 3 a component threw (managed); anything else (0xC0000409, 0xC0000374, 0xC0000005...) = a native crash; TIMEOUT = hang (killed).
#>
param(
    [string] $Sharing = 'serial',
    [string[]] $Components = @('asr', 'diar', 'embed'),
    [int] $Loops = 2,
    [switch] $Paced,
    [int] $Runs = 1,
    [int] $TimeLimit = 300,
    [string] $Log = 'F:\nemotron-speech\phase2\share.log',
    [string] $Exe = 'F:\nemotron-speech\phase2\share\WebGpuShare.exe',
    [string] $Asr = 'E:\Learn\nemotron-speech-csharp\models\asr\nemotron-3.5-asr-streaming-0.6b-onnx-int4-c056-cpu',
    [string] $Diar = 'E:\Learn\nemotron-speech-csharp\models\diarization\nemotron-3-diarization-onnx',
    [string] $Embed = 'E:\Learn\nemotron-speech-csharp\models\diarization\campplus-zh-en-advanced-onnx',
    [string] $Wav = 'F:\nemotron-speech\speaker-id\conv\cv_ru_03.wav',
    [string[]] $Extra = @(),
    [string] $StateDir = 'F:\nemotron-speech\phase2\webgpu-state'
)
$Extra = @($Extra | ForEach-Object { $_ -split ',' } | Where-Object { $_ })   # 'a,b' from a bash caller arrives as one element
$Components = @($Components | ForEach-Object { $_ -split ',' } | Where-Object { $_ })
New-Item -ItemType Directory -Force $StateDir | Out-Null
$env:SPEECHLIB_WEBGPU_STATE_DIR = $StateDir
$env:SPEECHLIB_WEBGPU_SHARING = $Sharing
$summary = @()
foreach ($i in 1..$Runs) {
    Remove-Item "$StateDir\active-*.marker" -ErrorAction SilentlyContinue   # a crash of the previous run must not switch WebGPU off for this one
    $o = [IO.Path]::GetTempFileName(); $e = [IO.Path]::GetTempFileName()
    $a = @('multi', '--wav', $Wav, '--components', ($Components -join ','), '--asr', $Asr, '--diar', $Diar, '--embed', $Embed, '--loops', $Loops) + $Extra
    if ($Paced) { $a += '--paced' }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $p = Start-Process $Exe -ArgumentList $a -RedirectStandardOutput $o -RedirectStandardError $e -NoNewWindow -PassThru
    $res = if ($p.WaitForExit($TimeLimit * 1000)) { "exit $($p.ExitCode) (0x{0:X})" -f $p.ExitCode } else { $p.Kill($true); 'TIMEOUT (hang, killed)' }
    $stale = (Get-ChildItem "$StateDir\active-*.marker" -ErrorAction SilentlyContinue | Measure-Object).Count
    Add-Content $Log ("### $Sharing $($Components -join '+') loops=$Loops paced=$Paced run $i/$Runs : $res in {0:N0}s, stale marker files left: $stale" -f $sw.Elapsed.TotalSeconds)
    Add-Content $Log (Get-Content $o | Where-Object { $_ -notmatch '^\s*$' })
    $err = Get-Content $e -ErrorAction SilentlyContinue | Where-Object { $_ -match 'rror|xception|Warning' } | Select-Object -First 3
    if ($err) { Add-Content $Log "stderr: $($err -join ' | ')" }
    Remove-Item $o, $e -ErrorAction SilentlyContinue
    $summary += $res
}
Add-Content $Log "SUMMARY $Sharing $($Components -join '+') loops=$Loops paced=$Paced : $($summary -join '; ')"
