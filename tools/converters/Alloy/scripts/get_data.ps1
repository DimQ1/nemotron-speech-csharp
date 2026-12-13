# CAL (validation split, label-free use) and DEV (test split rows 400+, disjoint from TEST = first rows) sets for the alloy experiments.
$py = "E:\Learn\nemotron-speech-csharp\work\alloy\venv\Scripts\python.exe"
$dl = Join-Path $PSScriptRoot "..\..\..\eval\download_cv_test.py"
$d = "E:\Learn\nemotron-speech-csharp\work\alloy\data"
foreach ($lang in "ru", "en") {
    & $py $dl --lang $lang --count 200 --split test --start-offset 400 --out "$d\dev\$lang"
    & $py $dl --lang $lang --count 600 --split validation --start-offset 0 --out "$d\cal\$lang"
}
