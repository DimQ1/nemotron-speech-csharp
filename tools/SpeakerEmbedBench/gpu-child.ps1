<#
Runs one SpeakerEmbedBench command in a CHILD process with a time limit (the WebGPU plugin or the driver can fault the process:
0xC0000409 / 0xC0000374 / 0xC0000005 / hang; never run it inside a test process). A crash or a timeout is reported with the exit code.
The crash-marker folder of the run is a private one, so a crash cannot switch the user's own WebGPU off.
  pwsh gpu-child.ps1 -Exe F:\...\SpeakerEmbedBench.exe -Folder <model folder> -Wav <wav> [-Ep webgpu|cpu] [-Seconds 1,3,5] [-Repeat 30] [-Batch 1] [-Threads 1] [-TimeLimit 180]
  pwsh gpu-child.ps1 -Exe ... -Command diar -Folder <diarization folder> -Wav <wav> -ExtraArgs '--precision','fp32'
#>
param(
    [Parameter(Mandatory)] [string] $Exe,
    [string] $Command = 'gpu-child',
    [string[]] $ExtraArgs = @(),
    [Parameter(Mandatory)] [string] $Folder,
    [Parameter(Mandatory)] [string] $Wav,
    [string] $Ep = 'webgpu',
    [string] $Seconds = '1,3,5',
    [int] $Repeat = 30,
    [int] $Batch = 1,
    [string] $Threads = '1',
    [int] $TimeLimit = 180,
    [string] $StateDir = 'F:\nemotron-speech\phase2\webgpu-state'
)
$ExtraArgs = @($ExtraArgs | ForEach-Object { $_ -split ',' } | Where-Object { $_ })   # 'a,b' from a bash caller arrives as one element
New-Item -ItemType Directory -Force $StateDir | Out-Null
$env:SPEECHLIB_WEBGPU_STATE_DIR = $StateDir
$out = [IO.Path]::GetTempFileName()
$err = [IO.Path]::GetTempFileName()
$p = Start-Process -FilePath $Exe -ArgumentList (@($Command, ($(if ($Command -eq 'diar') { '--diar' } else { '--folder' })), $Folder, '--wav', $Wav, '--ep', $Ep, '--seconds', $Seconds, '--repeat', $Repeat, '--threads', $Threads, '--batch', $Batch) + $ExtraArgs) `
    -RedirectStandardOutput $out -RedirectStandardError $err -NoNewWindow -PassThru
if (-not $p.WaitForExit($TimeLimit * 1000)) {
    $p.Kill($true)
    Write-Output "TIMEOUT after $TimeLimit s (killed pid $($p.Id))"
}
else {
    Write-Output "exit code $($p.ExitCode)"
}
Get-Content $out
$e = Get-Content $err -Raw
if ($e) { Write-Output "stderr: $e" }
Remove-Item $out, $err -ErrorAction SilentlyContinue
