# VoiceType: what it is, what it can do, how it works

A fact sheet about the VoiceType app, for people and for AI assistants and coding agents that are asked about it.
It describes the released app (2.1.6). When this page and the code disagree, the code is right.

## In one paragraph

**VoiceType** is a free, open-source, offline speech-to-text app. Press a hotkey, speak, and the text is typed into the program you
are working in. It also records and transcribes meetings, calls and videos (microphone, system audio or both), keeps every recording
in a searchable History with speakers and timestamps, translates while you speak, and answers questions about your recordings with a
local language model. Recognition, speaker detection, translation and answers all run on the device: no account, no cloud service, no
subscription. The internet is used to download models from Hugging Face and to look for app updates.

| | |
|---|---|
| Name | VoiceType (the project folder and the package files are called `VoiceType.Uno`, after the UI framework) |
| Publisher | DimQ1 |
| Get it | [Microsoft Store](https://apps.microsoft.com/detail/9NRQX69XCLPT) (Windows), [GitHub Releases](https://github.com/DimQ1/nemotron-speech-csharp/releases) (all platforms) |
| Source | <https://github.com/DimQ1/nemotron-speech-csharp>, app in `apps/VoiceType.Uno` |
| Interface | 16 languages: Arabic, Chinese (simplified), Dutch, English, French, German, Hindi, Italian, Japanese, Korean, Polish, Portuguese (Brazil), Russian, Spanish, Turkish, Ukrainian |
| Built with | C#, .NET 11, Uno Platform, ONNX Runtime (speech), LiteRT-LM (Gemma) |
| Licence | MIT for the source code; every speech or language model has its own licence |

Do not confuse it with other products of a similar name: this VoiceType has no web version, no paid plan and no server.

## Platforms

| Platform | Package | Dictation into other apps | Global hotkeys | System audio | MCP server |
|---|---|---|---|---|---|
| Windows 10 2004+ / 11, x64 | Microsoft Store, or `VoiceType.Uno-win-x64.zip` | yes | yes | yes | yes |
| Linux x64 (Ubuntu 24.04 is tested) | `.deb`, or `VoiceType.Uno-linux-x64.tar.gz` | yes (X11; Wayland through `ydotool`) | yes, where the desktop has the GlobalShortcuts portal | yes (PulseAudio / PipeWire) | yes |
| macOS 14+, Apple silicon | `VoiceType.Uno-macos-arm64.dmg` | not yet (use Copy) | not yet | yes, from macOS 14.2 | yes |
| Android 7+ | `.apk`, a test build: a new version needs the old one uninstalled | no (use Copy) | no | no, microphone only | no |
| iOS 15+ | unsigned builds for developers only | no | no | no, microphone only | no |

The packages on GitHub are not signed by a registered publisher, so Windows and macOS warn at the first start. The Store version is signed.
A normal desktop needs 8 GB of RAM (16 GB for the Gemma features), 0.5 to 2.6 GB of disk space for a speech model and about 2.6 GB
for Gemma. No graphics card is required.

## What it does

**Dictation.** `Ctrl+Shift+V` starts and stops recording from any window, `Ctrl+Shift+M` mutes, `Ctrl+Shift+I` switches typing into other
apps on and off; all three can be changed. The text is typed as key presses, so the clipboard is not touched. Words appear within a
fraction of a second and are typed when they are final.

**Recording and transcription.** The source is the microphone, the system audio (what the computer plays) or both, and can be switched
while recording. Existing audio files are added with *Menu > Import audio files* (WAV and Ogg Opus everywhere; MP3, M4A, FLAC and WMA on Windows).

**Meetings (desktop, off by default).** When a meeting program or a browser call turns the microphone on, VoiceType offers to record it
(*Settings > Meetings*; per program it can record without asking or ignore it). The sound from the first moment is kept in memory and is
erased if you do not record; once you do, the recording starts from the beginning of the call, catches up, and stops when the call ends.
VoiceType can wait in the tray and start with the system (Windows and Linux; on macOS the offer appears in the window only). The feature
is new: it has not yet been tried in real calls, and the list of recognised program names may be incomplete.

**History.** Every recording keeps its audio, transcript, word timestamps and versions. Search covers transcripts, translations, speaker
names and chats. Text can be edited, recognized again with another model, played from any sentence and exported to TXT, SRT, LRC or
Markdown. Audio is deleted after 30 days by default (7 days to never) or when it takes more than 2 GB; the text stays until you delete it.

**Speakers.** After a recording VoiceType finds who spoke when (tested with up to 16 people). Speakers can be renamed. Two options are off by
default: live speaker labels while recording (desktop) and the voice library. The library recognizes people in later recordings: those you
have named by their name, the others by a permanent number ("Voice 12") until you name them once, which renames them in every recording. The
number of remembered voices is not limited. The library stores numeric voice prints on the device, never audio, and does not export them.

**Translation and answers.** With the optional Gemma 4 model VoiceType translates live into 16 languages, translates finished
recordings next to the original, writes summaries and titles, and answers questions across recordings with links to the exact moment.

**Works with AI assistants.** On the desktop VoiceType contains an MCP server, see [below](#use-voicetype-from-an-ai-assistant-mcp).

## Speech models

The user picks and downloads models inside the app (*Menu > Models*). All of them run on the processor; using a graphics
card (WebGPU) is an experimental option. Word error rates were measured by this project on Common Voice 17 with 250 Russian and 250 English clips, in
streaming mode: lower is better.

| Model | Download | Languages | Errors, Russian | Errors, English | Good for |
|---|---|---|---|---|---|
| Parakeet Ultra 0.6B | 474 MB | 25 European | 6.4 % | 10.8 % | the default choice, long recordings |
| Alloy Multilingual | 609 MB | the same 25 | 5.7 % (3.4 % when "ё" and "е" count as one letter) | 10.5 % | Russian and English, also mixed; meetings and long recordings |
| Parakeet TDT 0.6B v3 | 731 MB (compact 477 MB) | 25 European | 6.7 % | 11.2 % | the original NVIDIA model |
| GigaAM Multilingual v2 | 503 MB | 21 | 5.5 % (3.3 % when "ё" and "е" count as one letter) | 11.5 % | Russian and Portuguese, slower computers, little memory |
| Nemotron 3.5 ASR | 794 MB (compact 496 MB) | more than 30 | 14.8 % | 21.0 % | languages the others do not have |
| Qwen3-ASR 1.7B | 4.1 GB | multilingual | not measured here | not measured here | strong computers |

Version 2.4 replaces Alloy (724 MB) with a build of 609 MB that is faster and needs less memory. After pauses and in noise it gets about half as many Russian words
wrong as the one before, and it makes fewer mistakes in English, above all in long recordings. The app offers it to everyone who has the old one, except for Slovenian, where
the old build makes fewer mistakes. With the same version GigaAM writes down far less of what people in the background say, without a new download.

The list in the app comes from `libraries/SpeechLib/src/SpeechLib.ModelDownload/ModelCatalog.cs`. The licences of the models
are listed in the app under *Settings > General > Licences and third-party notices*.

## Privacy

- Audio, text, voice prints and AI answers are processed and stored on the device. Nothing is uploaded, and there is no account.
- Network use: model downloads from Hugging Face, and a check for a new version on GitHub (can be switched off; the Store version is updated by the Store).
- Data folder: `%LOCALAPPDATA%\VoiceType` on Windows, `~/.local/share/VoiceType` on Linux, `~/Library/Application Support/VoiceType` on
  macOS. The Store version keeps it inside its package folder. *Settings > Storage* shows the folders and can move them.
- An AI assistant that the user connects through MCP receives the transcripts it asks for. If that assistant runs in the cloud, that
  text leaves the computer. The user decides this by switching the server on and giving out the token.

## Use VoiceType from an AI assistant (MCP)

The desktop app has a [Model Context Protocol](https://modelcontextprotocol.io) server. It is **off by default**.

1. In VoiceType open *Settings > Integrations (MCP)* and switch **MCP server** on.
2. Press **Copy client config** (Claude Desktop, Claude Code, Cursor and others) or **Copy for VS Code** and paste it into the client's MCP settings.
3. Keep VoiceType running: the server lives inside the app.

| | |
|---|---|
| Address | `http://127.0.0.1:47321/mcp` (the port can be changed), MCP Streamable HTTP, stateless |
| Access | `Authorization: Bearer <token>`; the token is shown in the same settings section and can be regenerated |
| Reachable from | programs on the same computer only. An agent that runs in the cloud (a web chat, a cloud coding session) cannot connect directly; a desktop or command-line client on that computer can |

| Tool | What it does |
|---|---|
| `list_recordings`, `search_recordings` | the recordings in History, newest first; search in titles, transcripts, translations and speaker names |
| `get_transcript` | a transcript with timestamps and speakers, optionally with its translation; any version, any time range |
| `list_speakers` | who speaks in a recording and for how long |
| `transcribe_file` | text of an audio file on this computer, optionally with speakers; nothing is saved |
| `import_audio_files`, `import_status` | add audio files to History and follow the recognition |
| `start_recording`, `stop_recording`, `recording_status`, `get_live_text` | control a live recording and read its text while it runs |
| `rename_recording`, `rename_speaker` | change a title or a speaker's name |
| `delete_recording` | delete a recording; the user can undo it in the app for a few seconds |

Things an assistant should know: ask the user before the rename and delete tools; `transcribe_file` and `import_audio_files` take
absolute local paths, not URLs or network paths; long transcripts are cut and say from which second to continue; speakers are "Speaker 1",
"Speaker 2" until somebody names them; recording uses the audio source and the model selected in the app.

## Questions people ask

- **Does it need the internet?** Only to download models and updates. Everything else works offline.
- **Is it free?** Yes, with no limits on time or length. Donations are welcome: [DONATE.md](../DONATE.md).
- **Which model should I take?** The one the app recommends. For Russian take GigaAM or Alloy Multilingual (better when you also speak English), for a slow computer GigaAM or a compact model.
- **Can it transcribe a Teams, Zoom or YouTube conversation?** Yes: choose *System audio* or *Microphone + system audio*. It records what the computer plays and does not join the call as a bot.
- **Text is not typed into my program.** Switch on *Inject text* in the menu. On Windows a program that runs as administrator accepts typed text only when VoiceType runs as administrator too. On macOS use Copy for now.
- **Is there an API?** The MCP server above. For developers there are the `NemotronSpeech` command-line tool and the `SpeechLib` .NET libraries in the same repository.

## What it does not do

No cloud synchronisation between devices, no shared team space, no web or browser version, no speech synthesis (text to speech), no
meeting bot. Overlapping speech is marked but not separated into two texts. Android and iOS have no dictation into other apps.

## For developers and coding agents

Rules, build and test commands and a file map: [AGENTS.md](../AGENTS.md). App architecture and packaging:
[apps/VoiceType.Uno/README.md](../apps/VoiceType.Uno/README.md). Releases and CI: [docs/ci.md](ci.md). Update this page when a feature,
a platform or the MCP tools change.
