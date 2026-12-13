# RTF, peak working set and peak private memory of every compared model in ONE batch, strictly one after another on an idle CPU: 30 en + 30 ru DEV clips
# (work/alloy/data/rtf60), WerEval --streaming at the catalog settings. WER on 60 clips is only a sanity check; the TEST table has the WER.
# usage: pwsh -Command "& rtf_batch.ps1"      log: work/alloy/reports/rtf-batch.log
$root = "E:\Learn\nemotron-speech-csharp"
$audio = "$root\work\alloy\data\rtf60"
$log = "$root\work\alloy\reports\rtf-batch.log"
$hyb = "$root\work\alloy\out\hybrid"
$ultra = "$root\work\parakeet-ultra\out"
$m = "$root\models\asr"
$measure = Join-Path $PSScriptRoot "measure_run.ps1"
$runs = @(
    @{ L = "alloy-compact";   P = "parakeet"; M = "$hyb\pg-c4b64g8b128";               X = "--streaming" },
    @{ L = "ultra-int4";      P = "parakeet"; M = "$ultra\parakeet-ultra-onnx-int4";    X = "--streaming" },
    @{ L = "ultra-fp32";      P = "parakeet"; M = "$ultra\parakeet-ultra-onnx-fp32";    X = "--streaming" },
    @{ L = "alloy-fp32";      P = "parakeet"; M = "$hyb\pg-fp32";                        X = "--streaming" },
    @{ L = "gigaam-window";   P = "parakeet"; M = "$hyb\pg-g1";                         X = "--streaming" },
    @{ L = "v3-int4";         P = "parakeet"; M = "$m\parakeet-tdt-0.6b-v3-onnx-int4";  X = "--streaming" },
    @{ L = "v3-fp32";         P = "parakeet"; M = "$m\parakeet-tdt-0.6b-v3-onnx-fp32";  X = "--streaming" },
    @{ L = "nemotron-fp32-c056"; P = "nemotron"; M = "$m\nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c056-cpu"; X = "--streaming" },
    @{ L = "nemotron-fp32-c112"; P = "nemotron"; M = "$m\nemotron-3.5-asr-streaming-0.6b-onnx-fp32-c112-cpu"; X = "--streaming" },
    @{ L = "nemotron-int4-c056"; P = "nemotron"; M = "$m\nemotron-3.5-asr-streaming-0.6b-onnx-int4-c056-cpu"; X = "--streaming" },
    @{ L = "nemotron-int4-c112"; P = "nemotron"; M = "$m\nemotron-3.5-asr-streaming-0.6b-onnx-int4-c112-cpu"; X = "--streaming" }
)
foreach ($r in $runs) {
    if (-not (Test-Path $r.M)) { Add-Content $log ("{0} | model folder missing: {1}" -f $r.L, $r.M); continue }
    & $measure -Label $r.L -Provider $r.P -Model $r.M -Audio $audio -Extra $r.X -Out $log
}
