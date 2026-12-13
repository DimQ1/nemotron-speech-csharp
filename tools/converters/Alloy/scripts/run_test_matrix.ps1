# The TEST comparison matrix (500 clips = Test-Audio/cv17/{en,ru}, WerEval --streaming, catalog settings), run strictly one after another so
# RTF and memory are comparable. Nothing else should use the CPU meanwhile.
# usage: run_test_matrix.ps1 [-Only label1,label2] ; log: work/alloy/reports/test-matrix.log
param([string[]] $Only = @())
$root = "E:\Learn\nemotron-speech-csharp"
$audio = "$root\Test-Audio\cv17"
$log = "$root\work\alloy\reports\test-matrix.log"
$hyb = "$root\work\alloy\out\hybrid"
$ultra = "$root\work\parakeet-ultra\out"
$m = "$root\models\asr"
$measure = Join-Path $PSScriptRoot "measure_run.ps1"
$runs = @(
    @{ L = "Q-alloy-compact";   P = "parakeet"; M = "$hyb\pg-c4b64g8b128";               X = "--streaming" },
    @{ L = "F-alloy-compact";   P = "parakeet"; M = "$hyb\pg-c4b64g8b128";               X = "--streaming --right 0.64" },
    @{ L = "Q-alloy-fp32";      P = "parakeet"; M = "$hyb\pg-fp32";                        X = "--streaming" },
    @{ L = "Q-ultra-fp32";      P = "parakeet"; M = "$ultra\parakeet-ultra-onnx-fp32";    X = "--streaming" },
    @{ L = "Q-ultra-int4";      P = "parakeet"; M = "$ultra\parakeet-ultra-onnx-int4";    X = "--streaming" },
    @{ L = "Q-gigaam-window";   P = "parakeet"; M = "$hyb\pg-g1";                         X = "--streaming" },
    @{ L = "Q-alloy-int4trunk"; P = "parakeet"; M = "$hyb\pg-int4-trunk";                 X = "--streaming" },
    @{ L = "Q-v3-fp32";         P = "parakeet"; M = "$m\parakeet-tdt-0.6b-v3-onnx-fp32";  X = "--streaming" },
    @{ L = "Q-v3-int4";         P = "parakeet"; M = "$m\parakeet-tdt-0.6b-v3-onnx-int4";  X = "--streaming" },
    @{ L = "N-fp32-c056";       P = "nemotron"; M = "$m\nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c056-cpu"; X = "--streaming" },
    @{ L = "N-fp32-c112";       P = "nemotron"; M = "$m\nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c112-cpu"; X = "--streaming" },
    @{ L = "N-int4-c056";       P = "nemotron"; M = "$m\nemotron-3.5-asr-streaming-0.6b-onnx-int4-c056-cpu"; X = "--streaming" },
    @{ L = "N-int4-c112";       P = "nemotron"; M = "$m\nemotron-3.5-asr-streaming-0.6b-onnx-int4-c112-cpu"; X = "--streaming" },
    @{ L = "F-alloy-fp32";      P = "parakeet"; M = "$hyb\pg-fp32";                        X = "--streaming --right 0.64" },
    @{ L = "F-ultra-fp32";      P = "parakeet"; M = "$ultra\parakeet-ultra-onnx-fp32";    X = "--streaming --right 0.64" },
    @{ L = "F-ultra-int4";      P = "parakeet"; M = "$ultra\parakeet-ultra-onnx-int4";    X = "--streaming --right 0.64" },
    @{ L = "F-gigaam-window";   P = "parakeet"; M = "$hyb\pg-g1";                         X = "--streaming --right 0.64" }
)
$hypdir = "$root\work\alloy\reports\hyp"
New-Item -ItemType Directory -Force $hypdir | Out-Null
foreach ($r in $runs) {
    if ($Only.Count -gt 0 -and $Only -notcontains $r.L) { continue }
    & $measure -Label $r.L -Provider $r.P -Model $r.M -Audio $audio -Extra ($r.X + " --hyp-out $hypdir\$($r.L).tsv") -Out $log
}
