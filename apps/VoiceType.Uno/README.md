# VoiceType.Uno

The VoiceType dictation app, built on **Uno Platform** (Skia Desktop). It started as a cross-platform port of the
former VoiceType.WinUI app, which it has replaced (also in the Microsoft Store, see `docs/store/uno-store-release.md`).
Primary target platform: **Linux (Ubuntu, X11)**. Windows/macOS desktop work through the same Skia shell.

This page is about the code. What the app does for its users (features, platforms, models, privacy, MCP, questions) is in
[docs/voicetype.md](../../docs/voicetype.md).

## Status

| Feature | Status |
|---|---|
| XAML UI (start/stop/mute/copy/inject/translate toggles, live transcript) | ✅ Ported |
| Settings persistence (settings.json, atomic writes) | ✅ Ported |
| Recognition pipeline (model lifecycle → capture loop → partial/final results) | ✅ Ported |
| Microphone capture on Linux (PulseAudio-compatible server: ALSA `default` and Pulse sources, 16 kHz mono) | ✅ Implemented |
| Speech model inference on plain ONNX Runtime (CPU EP) | ✅ Via `SpeechLib.Providers` (Nemotron, Parakeet TDT, Qwen3-ASR, VibeVoice) |
| Global hotkeys on Linux (Wayland + X11) | ✅ `VoiceType.Hotkeys` library — XDG GlobalShortcuts portal (xdg-desktop-portal ≥ 1.18, GNOME 44+/KDE Plasma 5.27+); Null fallback on older compositors |
| Text injection on Linux | ✅ `LinuxTextInjector` — types straight into the focused window, clipboard untouched: XTest on X11 (any layout, Unicode via scratch keycodes), ydotool on Wayland (ASCII only), xdotool fallback. Only text the backend cannot type (non-ASCII on ydotool) goes through clipboard (wl-copy / xclip / xsel) + paste chord |
| Text injection on Windows (WinUI 3 head) | ✅ `WindowsTextInjector` — SendInput Unicode key events typed into the focused window, clipboard untouched; user32 clipboard only for the Copy action |
| Loopback ("WhatYouHear") capture on Linux | ✅ `PulseAudioSourceFactory` — `@DEFAULT_MONITOR@`; Mic / Loopback / Mix modes |
| Live translation (LiteRT-LM, Gemma 4) | ✅ In-process native backend via SpeechLib.LiteRT.Native (LiteRtLmSharp natives ship for win-x64 **and linux-x64** — no sidecar/server needed); HTTP backend (SpeechLib.LiteRT) as fallback when the model is not downloaded |
| Model downloader (auto-download on first run + button in Settings) | ✅ Ported |
| Settings dialog (engine, audio, translation, behavior) | ✅ Ported |
| Help dialog (hotkeys, injection tools, audio sources, data paths) | ✅ Added |
| Taskbar/tray recording indicator | ✅ Linux: StatusNotifierItem (AppIndicator) via `VoiceType.Hotkeys` D-Bus; icon click toggles recording |
| Linux CI smoke test | ✅ `.github/workflows/voicetype-uno-linux-smoke.yml` (xvfb + PulseAudio null source) |
| Audio mixer window | ⬜ Not ported (the former WinUI app had one, NAudio/WASAPI-based) |

## Architecture

The port deliberately fixed the main tech-debt findings of the former WinUI app:

- **Platform code behind abstractions** — `IPlatformHotkeyService`, `IPlatformTextInjector`,
  `IAudioSourceFactory` (SpeechLib contract). No `user32.dll` P/Invoke in services.
- **No duplicated services** — `SettingsService`, `AppPaths`, `RecognitionService` exist once,
  platform-neutral (`Environment.SpecialFolder.LocalApplicationData` → `~/.local/share/VoiceType` on Linux).
- **Null Object pattern** for unimplemented platform backends (`NullPlatformServices`)
  instead of null checks / `OperatingSystem.IsWindows()` scattered through ViewModels.

```
SpeechLib (contracts) ─┬─ SpeechLib.Providers (recognizers on plain ONNX Runtime, CPU EP on Linux)
                       ├─ VoiceType.Hotkeys      (IGlobalHotkeyService; XDG GlobalShortcuts
                       │                          portal backend on Linux, Null fallback)
                       └─ VoiceType.Uno
                            ├─ Services/          (platform-neutral: AppPaths, Settings, Recognition)
                            ├─ Services/Audio/    (AlsaAudioSourceFactory — Linux capture)
                            ├─ Services/Platform/ (IPlatformTextInjector + Null)
                            └─ Presentation/      (MainViewModel, MVVM via CommunityToolkit.Mvvm)
```

### Global hotkeys on Linux

Implemented in the standalone [VoiceType.Hotkeys](../../libraries/VoiceType.Hotkeys/README.md)
library via the **XDG GlobalShortcuts portal** (D-Bus):

- Works on **Wayland and X11** sessions with xdg-desktop-portal ≥ 1.18
  (Ubuntu 24.04+ GNOME, KDE Plasma 5.27+).
- First `RegisterAsync` triggers the compositor consent dialog once; the binding
  persists in the portal afterwards.
- On older/minimal compositors `TryCreateAsync` returns null and the app falls back
  to `NullGlobalHotkeyService` — hotkeys show as unavailable instead of failing silently.
- Chord format: `"Ctrl+Shift+Space"` (modifiers `Ctrl/Shift/Alt/Super` + key token).

Set the chord in Settings (`ToggleHotkey`); presses toggle recording via
`IGlobalHotkeyService.HotkeyPressed`.

## Build & run

The single project has two target frameworks:

| TFM | Head | Purpose |
|---|---|---|
| `net11.0-desktop` | Skia | **Primary** — Linux (X11); also runs on Windows/macOS for quick UI checks |
| `net11.0-windows10.0.26100` | WinAppSDK (WinUI 3) | Native WinUI look; unpackaged by default, the Microsoft Store MSIX (identity `DimQ1.VoiceType`) with `-p:VoiceTypeMsix=true` / `build-store-msix.ps1` |

```powershell
# Build both heads
dotnet build apps/VoiceType.Uno/src/VoiceType.Uno/VoiceType.Uno.csproj -p:GpuArch=CPU

# Run Skia desktop head on Windows (closest to the Linux build)
dotnet run --project apps/VoiceType.Uno/src/VoiceType.Uno/VoiceType.Uno.csproj -f net11.0-desktop -p:GpuArch=CPU

# Run WinUI 3 head on Windows (native controls)
dotnet run --project apps/VoiceType.Uno/src/VoiceType.Uno/VoiceType.Uno.csproj -f net11.0-windows10.0.26100 -p:GpuArch=CPU

# Ubuntu (X11 session)
sudo apt install libasound2 libfontconfig1
dotnet publish apps/VoiceType.Uno/src/VoiceType.Uno/VoiceType.Uno.csproj -c Release -r linux-x64 -f net11.0-desktop -p:GpuArch=CPU
```

Wayland sessions: hotkeys and text injection require the XDG GlobalShortcuts / RemoteDesktop portals — not implemented yet; run under X11 (XWayland) for now.

## Debian package

Build the self-contained `linux-x64` package from Windows using the Ubuntu WSL distribution:

```powershell
./apps/VoiceType.Uno/src/VoiceType.Uno/build-deb.ps1 -Version 1.0.0 -Clean
```

The installer is written to `build/linux-packages/voicetype-uno_<version>_amd64.deb`.
Install or update it on Ubuntu with:

```bash
sudo apt install ./voicetype-uno_1.0.0_amd64.deb
voicetype-uno
```

The package installs application files under `/opt/voicetype-uno` and desktop integration under
`/usr/share`. User settings and downloaded models remain under `~/.local/share/VoiceType` and are
preserved across package updates and removal. Remove the application with `sudo apt remove voicetype-uno`.

## Manual testing of the Linux build from a Windows machine

Linux-only functionality (ALSA capture, X11 hotkeys/injection, XDG paths) cannot run on Windows at all — it needs a real Linux userspace. Options, ordered by fidelity:

| # | Approach | Fidelity | Effort | Notes |
|---|---|---|---|---|
| 1 | **WSL2 + WSLg** (Windows 11) | High | Low | GUI Linux apps render via built-in Wayland/RDP. Mic via PulseAudio server or USBIPD. X11-specific code (XGrabKey/XTest) needs an X session — WSLg provides XWayland |
| 2 | **Hyper-V VM + Ubuntu (X11 session)** | Highest | Medium | Full GNOME/X11, real ALSA via Hyper-V audio or USB passthrough. Best for hotkeys/injection testing |
| 3 | **Docker + X11 socket mount** | Medium | Low | `docker run -e DISPLAY -v /tmp/.X11-unix:/tmp/.X11-unix` — works only on a Linux/WSL2 host with an X server (VcXsrv on Windows possible but flaky for input hooks) |
| 4 | **CI smoke test (GitHub Actions `ubuntu-latest`)** | Build/runtime smoke | Low | `xvfb-run` for a virtual X display; mic can be faked with ALSA `null`/`file` plugin. No real audio, no real hotkeys — build + startup validation only |

Recommended loop:

1. **WSL2 (WSLg)** for daily iteration — `dotnet publish -r linux-x64` on Windows, run the binary inside WSL.
2. **Hyper-V Ubuntu VM with X11** (`sudo apt install xserver-xorg`, log into "Ubuntu on Xorg" session) for hotkey/text-injection acceptance testing.
3. **CI** (`xvfb-run` + ALSA null device) to keep the Linux build green.

Quick WSL2 setup:

```powershell
# On Windows: attach a USB microphone to WSL (one-time, admin)
usbipd list
usbipd bind --busid <BUSID>
usbipd attach --wsl --busid <BUSID>
```

```bash
# In WSL2 Ubuntu
sudo apt install libasound2 libfontconfig1 pulseaudio
arecord -l                       # verify the mic is visible
./VoiceType.Uno                  # run the published binary; WSLg opens the window
```
