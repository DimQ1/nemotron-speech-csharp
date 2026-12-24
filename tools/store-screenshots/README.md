# Store screenshots

How the Microsoft Store screenshots of VoiceType 2.0 (`docs/store/imports/v2.0.0/screenshots/`) were made: real
recognition, speaker detection and Gemma output in the installed Release package, without playing or capturing any audio.

1. `pwsh make-audio.ps1 [-Out <dir>]`: four recordings rendered by SAPI voices straight into 16 kHz mono WAV files
   (two speakers in two of them, one in Russian). Edit the texts in the script.
2. `dotnet run seed.cs -- <sessions dir> <asr models dir> <model folder> <audio dir>`: recognizes each WAV with the real model
   through `OfflineTranscriber` (the History "recognize again" path) and writes the recordings with `RecordingStore`.
   Example: `dotnet run seed.cs -- ..\..\work\store-shots\data\sessions ..\..\models\asr parakeet-tdt-0.6b-v3-onnx-int4 ..\..\work\store-shots\audio`.
3. Install the preview package (`apps/VoiceType.Uno/src/VoiceType.Uno/build-store-msix.ps1 -Version x.y.z -Preview -Install`),
   copy the recordings into `%LOCALAPPDATA%\Packages\DimQ1.VoiceType.UnoPreview_310ax279fjzmt\LocalCache\Local\VoiceType\sessions`,
   and copy (never link) the models into `models\asr|llm|diarization` there. Start it from `shell:AppsFolder\DimQ1.VoiceType.UnoPreview_310ax279fjzmt!App`.
4. `. .\shot.ps1` gives `Get-VoiceTypeWindow`, `Set-ClientSize $h 1920 1080`, `Invoke-ByName $h '<UIA name>'`,
   `Get-Names $h` and `Save-Client $h <file.png>` (PrintWindow: the window may be covered; restore it if it is minimized).
   The app was driven through UI Automation: Detect speakers, rename speakers, Ask Gemma with two recordings, Translate to
   English, Manual input + Live translation to German, Settings > Typing into apps / Keyboard shortcuts, Models.

Keep the preview package and its data apart from a real VoiceType install: a different identity is a different data folder.
Remove it with `Get-AppxPackage DimQ1.VoiceType.UnoPreview | Remove-AppxPackage` (this also deletes its data folder).

## One set per interface language (2.0.1)

`pwsh shoot-all.ps1 [-Langs ru,de]` writes `docs/store/imports/v2.0.0/screenshots/<lang>/01..06-*.png` for the 16 interface
languages, one language after another (`shoot-lang.ps1 -Lang <code> -Out <dir>`; log `%TEMP%oicetype-shoot-all.log`). It drives the
installed **preview** package through UI Automation by the app's own string tables (`drive.ps1`: `L <lang> <key>`), sets
`UiLanguage` and the live-translation target (the UI language; German for English) in its `settings.json`, starts it, and
captures with `PrintWindow` on the monitor left of the primary one; the window is never activated. Prerequisites: the preview
data folder seeded as above, plus, done once in the app: speakers detected and renamed in "Product sync", the Russian recording
translated to English, the chat "Release 2.0 and customer feedback" over two recordings. Run only ONE copy at a time: two runs
close each other's window. The Models screenshot was dropped (its Settings link is not reliably reachable through UIA).
`make-listing-v2.0.0.py` uses a language's own set when all six files exist, the English set otherwise.

## On a CI runner (2.3.0: meetings, speakers, voices)

The workflow `.github/workflows/store-screenshots.yml` takes the pictures of `docs/store/imports/v2.3.0/screenshots/<lang>/`
on a `windows-2025` runner. Nothing runs on a developer's computer (`ci/shoot.ps1` refuses outside GitHub Actions).

- The Windows head (`net11.0-windows10.0.26100`, Debug hooks with `Optimize=true`), screen 1920x1080 at 150 %.
- Models from Hugging Face (`ci/fetch_models.py`, cached): Parakeet Ultra INT4, the INT8 diarizer, ReDimNet2+, Gemma 4 E2B.
- Meetings of invented people spoken by four Piper voices (`ci/meetings.json`, `ci/make_audio.py`).
- `ci/shoot.ps1`: imports two recordings through the app's MCP server and names the speakers (the voice library learns them),
  then per language records the third one live from the file (`VOICETYPE_FILE_AUDIO`, `VOICETYPE_MEETING_FAKE`), and takes
  `01-meeting-offer` (full screen with the Windows notification), `02-live-speakers`, `03-history-speakers`,
  `04-meetings-settings`, `05-voices`. `ci/screen.ps1` switches "Do not disturb" off and puts a plain window behind the app.
- A push to `feat/store-shots` with `[shots]` in the commit message runs it; later `gh workflow run store-screenshots.yml`.
  Pictures and logs are the artifact `store-screenshots`.

Six pictures per language: `06-meeting-recording` is taken just after the offer is accepted. Commit message `[shots]` = `en`, `[shots all]` = the other 15 languages in four parallel jobs. Check picture 02 of a run against the script:
`python tools/store-screenshots/ci/check_live.py tools/store-screenshots/ci/meetings.json <logs>/<lang>-live.txt`
`[shots:ru,de]` retakes only the named languages.
