# Design: offer to record when a meeting starts

Status (2026-12-24): **in the app since 2.3.0, off by default, not tried in a real call.** All heads build on GitHub (Windows, Linux,
macOS with the helper's `watch` mode, Android without the feature); Windows and Linux were checked with fakes or silent streams, the
settings page by pictures from the virtual screen of the Linux smoke workflow (`tools/scripts/ui-snapshots.sh`). The browser extension
(section 11) is not built. Section 12.1 lists what was checked and where the build differs from the design.

## 1. Answer in short

It is not a plugin per program: one built-in watcher asks the audio system "which program is using the microphone", and a short
catalog says which programs are meeting programs. A browser extension is an optional later addition that names the site. By
default VoiceType **offers** to record; recording by itself is an opt-in, for all programs or per program.

| System | Signal | State |
|---|---|---|
| Windows | Core Audio sessions, read every second | built; not tried in a real call |
| Linux | PulseAudio protocol (also pipewire-pulse), events | built; detection seen with silent streams in WSL |
| macOS 14.2+ | Core Audio process objects, read by the Swift helper every second | built on GitHub; not tried |

## 2. What was missing in the app before this

No tray menu (only a Linux status icon), no close-to-tray, background start, autostart, single-instance guard or
notifications; the model was loaded at every start; recording started only after the model was ready, so words spoken while it
loaded were lost; a recording took its options from the persisted settings. All of this is what sections 6 to 10 add.

Uno 7.0.65 does not implement hiding a window on desktop (no `HideCore` in the Win32, X11 and macOS wrappers, read from the
assembly metadata), so the window is hidden natively (`ShowWindow(SW_HIDE)`, `XUnmapWindow`).

## 3. Detection

The source reports snapshots ("these processes record or play now"), not edges: a lost change corrects itself at the next one.
No audio client is created for watching, so the watcher itself never opens the microphone.

### 3.1 Windows

- Every second: all active capture and render endpoints, their audio sessions, state and process id (NAudio's Core Audio
  wrappers). Polling replaces the session and endpoint events of the proposal.
- **The session often belongs to a child process.** Observed here: the audio session of new Teams is `msedgewebview2.exe`, whose
  grandparent is `ms-teams.exe`. The detector walks the parent chain to the first catalog program and checks that the parent is
  older than the child, because process ids are reused. `msedgewebview2` itself is never in the catalog.

### 3.2 Linux

- libpulse: subscribe to source-output and sink-input, then list both. PipeWire systems serve the same protocol
  (pipewire-pulse). Only `libpulse.so.0` is needed.
- The program is named by the stream's process binary, then its application ids; the parent chain comes from `/proc`.
  Which properties each program sets is **unverified**. A corked stream counts as inactive.
- A pure ALSA client that bypasses the sound server is invisible.

### 3.3 macOS 14.2+

- The Swift helper's `watch` mode reads the Core Audio process object list every second (PID, bundle id, running input and
  output) and prints a JSON line when it changes; it exits on stdin EOF. Programs are matched by bundle id and prefix.
- Whether reading these needs a permission, and which processes hold the audio of browsers, Safari and FaceTime, is
  **unverified** (assumed helpers: `com.google.Chrome.helper`, `com.apple.WebKit.GPU`, `avconferenced`).

## 4. Programs

Confidence: **T** tested, **D** documented (the mechanism is, the name usually is not), **A** assumed. Only one cell was
observed on a real installation. None was tested during a call.

| Program | Windows (process) | macOS (bundle id) | Linux (binary) | Offer rule |
|---|---|---|---|---|
| Teams | `ms-teams.exe` owning `msedgewebview2.exe` (**T**, render session, idle) | `com.microsoft.teams2` (A) | browser or PWA only (A) | capture |
| Zoom | `Zoom.exe` (A; audio may be a child) | `us.zoom.xos` (A) | `zoom` (A) | capture |
| Webex | `CiscoCollabHost.exe`, `Webex.exe` (A) | `Cisco-Systems.Spark` (A) | `CiscoCollabHost` (A) | capture |
| Slack huddle | `slack.exe` (A) | `com.tinyspeck.slackmacgap` (A) | `slack` (A) | capture + playback |
| Discord | `Discord.exe` (A) | `com.hnc.Discord` (A) | `Discord` (A) | capture + playback; default **Off** |
| Telegram call | `Telegram.exe` (A) | `ru.keepcoder.Telegram`, `com.tdesktop.Telegram` (A) | `telegram-desktop`, `Telegram` (A) | capture + playback |
| WhatsApp call | `WhatsApp*.exe` (A) | `net.whatsapp.WhatsApp` (A) | browser (A) | capture + playback |
| FaceTime | - | `com.apple.FaceTime` / `avconferenced` (A) | - | capture |
| Yandex Telemost app | unknown (A) | unknown (A) | unknown (A) | capture |
| Google Meet, Telemost, Teams/Zoom/Webex web | browser process | browser helper | browser binary | capture + playback; extension gives the site |

"capture + playback" = the same program also plays audio. It removes voice messages and web dictation, which only record.

Every **A** cell is closed by running the feature during a real call and reading the names it saw: with the environment
variable `VOICETYPE_MEETING_LOG=1` it appends every program that records or plays, and every state change, to
`meetings.log` in the data folder. The catalog is `Core/Services/Meetings/MeetingCatalog.cs`. Users cannot add programs yet.

## 5. State machine

```
Idle -> Candidate --(held for T_on)--> Offered -- Record --> Recording -> Idle
            |       \-(mode Auto)----------------------------^
            +-> Idle (released early)   Offered -> Idle (declined, or the call ended)
```

| Timing | Value (start values, to be tuned on real calls) |
|---|---|
| T_on, meeting programs | microphone on for 5 s |
| T_on, Slack, Discord, Telegram, WhatsApp, browsers | microphone **and** playback for 15 s |
| Gap tolerated | 3 s |
| Candidate that never qualifies | given up after 2 min |
| Offer | stays for the whole call (tray item and a line in the window; the notification lives as long as the system shows it) |
| Meeting ended | neither capture nor playback from that program for 60 s |
| Capture gone for 10 min, or both VoiceType inputs silent for 10 min | ask "Still in the meeting?" (never stops by this) |
| Declined or ended | not offered again until the program has released all audio for 60 s |

Rules:

- Already recording (manual, hotkey or MCP): nothing is offered.
- Only a recording this feature started is stopped automatically. After the user pauses, types into the field or changes the
  source, it is the user's and is never stopped from here.
- A second call that starts meanwhile is part of the same recording.
- A candidate that is not becoming a call (web dictation) passes at once to another allowed program that holds the microphone
  and qualifies (meeting programs first). An unanswered offer passes too, after the newcomer has qualified for its own T_on,
  when it is a meeting program and the offered one is not, or the offered one released the microphone; the replaced program is
  not asked about again while it goes on. The early buffer goes on to the newcomer. Only when the earlier program has released
  all audio is the sound older than the newcomer's first microphone use erased.
- VoiceType's own process and helpers are excluded.
- A muted call stays "on": the end needs **both** directions silent. How each program treats the microphone when muted is
  **not tested**; on the web a browser may release the device when muted.

## 6. What a meeting recording does

Per-session overrides, never written back to the settings:

- **Text typing OFF.** It is on by default; without this the meeting would be typed into whatever window has focus.
- Audio source **Mix** (microphone and system audio), also shown in the window while it records.
- Title "Zoom, 24 Dec 14:00"; the manifest keeps the program (`meetingProgram`).
- Start time, elapsed time and word times count from the first kept sample.

After confirmation it is an ordinary recording in the main window: transcript, translation if it is on, live speaker labels if
they are on, level meters, Stop, Pause, History. The window is not opened or focused by itself; opening it at any time shows
everything so far.

### 6.1 Nothing is lost: the early buffer, then catching up

Requirement: record at once when the microphone is switched on; a false start is erased; a confirmed one misses nothing.
Recognition starts only when the start is known to be real.

- **Candidate** opens our own capture (Mix) and keeps the sound **in memory only** (16 kHz mono 16-bit, 1.9 MB a minute, the
  newest 15 minutes). Nothing is written to disk, nothing is recognized and no model is loaded.
- **False start**, **Not now**, **Never**, or a call that ends unanswered: the buffer is overwritten with zeros and the capture
  is closed. There is no file to delete and nothing to recover after a crash.
- **Confirmed** (Record, or Auto after T_on): the same capture goes on (no stop and reopen). The model loads now; a meeting
  never starts a download. The kept audio and then the live audio go through one queue: each batch is written to History's audio
  file first and then recognized, in order, with no gap and no repeat. Capture does not wait for the model or the recognizer.
- **Catching up** is shown as "Catching up: 1:20 behind" and ends by itself. While it lasts: live speaker labels wait instead of
  pausing for good, the translation skips drafts and translates finished sentences in order. Utterance timers run on the
  stream's clock.
- **A computer that cannot catch up**: after Stop, if the rest would take more than 60 s (or more than 20 minutes of audio wait),
  live recognition gives up. The audio file is complete and History recognizes the recording again. Without a kept audio file
  the rest is recognized however long it takes.
- **No model, or it does not load**: the sound is recorded to History without text ("AudioOnly" status). With History also off
  the call is not recorded, and the status says so.
- The system shows VoiceType as a microphone user from the first second; the settings text says so.
- `KeepBeginning` off: the microphone is opened only after the confirmation.

## 7. Architecture

```
VoiceType.Uno.Core/Services/Meetings/   pure, tested with fakes
  MeetingCatalog, ProcessOwnerResolver, AudioActivity       programs and their processes
  MeetingDetector, MeetingSettings, MeetingController       the state machine and its effects
  MeetingPreRoll, EarlyCapture, MeetingFeed, CatchUpLoop    buffer, hand-over, catching up
  MeetingShell                                              tray menu, prompter, autostart, launch switches
  HelperActivity, ProcStat, SocketInstance                  macOS lines, /proc, Linux single instance
VoiceType.Uno (app head, not on phones)
  Services/Meetings/                     MeetingHost, the three audio sources, Windows and Linux tray and windows
  Presentation/MainViewModel.Meetings.cs the recording over the same services as the button
  Presentation/Settings/MeetingsSection.cs
Packaging/macOS/voicetype-audio.swift    `watch` mode
```

## 8. Settings and texts

`AppSettings.Meetings`: `Enabled` (false), `Mode` (`Offer`, or `Auto` = "Record without asking", confirmed with the consent
text), `Programs[key]` = `Off | Offer | Auto` overriding the mode (Discord is off unless chosen), `KeepBeginning` (true),
`StopWhenEnded` (true), `StayInTray` (false), `StartWithSystem` (false). Settings > Meetings (desktop only). Strings are in
`Localization/Strings/<code>/Meetings.json` (16 languages).

## 9. Privacy and consent

- The default is to ask. Recording without asking is confirmed with a text that says to tell the other participants; recording
  laws differ, and some require everyone to agree.
- The early buffer is sound of other people too: memory only, erased without a confirmation, described in the settings text and
  in `docs/privacy.html`.
- A recording is visible (status in the window, tray). Never hidden recording.
- Nothing about the watched programs is stored, except the meeting program's name on the History entry. The debug log (off
  unless `VOICETYPE_MEETING_LOG=1`) lists the names of all programs that record or play.
- No window titles are read.

## 10. Waiting in the background

One process. `--background` starts without a window and without the speech model; the model loads when a recording is
confirmed and is unloaded after it while no window has been opened. Measured on Windows with the Debug desktop build in a
data-folder sandbox: 182 MB private memory, about 26 ms of CPU per second while watching.

| | Autostart | Tray | Single instance |
|---|---|---|---|
| Windows zip | `HKCU\...\Run` | `Shell_NotifyIcon` | named mutex and event per data folder |
| Windows Store | [`StartupTask`](https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.startuptask) | same | same |
| Linux | XDG autostart | StatusNotifierItem with a menu | Unix socket in the data folder |
| macOS | none yet | none yet | none yet |

Notifications: on both Windows heads a tray notification where a click means Record (no buttons); on Linux
[`org.freedesktop.Notifications`](http://specifications.freedesktop.org/notification/latest/protocol.html); on macOS only the
line in the window. "Not now" and "Never for X" are in the tray menu and on the window's banner ("Not now").

## 11. Browser extension (optional, last)

**What it adds** over the microphone signal: the site ("Google Meet", not "Chrome"), the exact start and end of the call,
independence from mute, optionally the meeting title. **Not in v1:** participants' names (breaks with every redesign, and it
is other people's data). **Cost:** Chrome, Edge and Firefox store listings with review and privacy declarations
([Chrome policies](https://developer.chrome.com/docs/webstore/program-policies/)), a host registration per browser and system,
and maintenance. Window titles are no substitute: they show only the active tab, Wayland offers none, macOS needs a permission.

**Manifest V3, minimal permissions:** `nativeMessaging`, and content scripts for a fixed list only: `meet.google.com`,
`teams.microsoft.com`, `teams.live.com`, `app.zoom.us`, `*.zoom.us/wc/*`, `*.webex.com`, `telemost.yandex.*` (list each
domain; verify the hosts). No `tabs`, no `<all_urls>`.

**Detection that survives redesigns:** a small script in the page's main world wraps `getUserMedia` and `RTCPeerConnection`:
in a call = a connected peer connection and an audio track obtained; ended = all connections closed and tracks stopped.
Whether every listed site uses these (Zoom's web client may not for all media) is **unverified**.

**Transport: native messaging**, not the local HTTP server.
([Chrome](https://developer.chrome.com/docs/extensions/develop/concepts/native-messaging),
[Edge](https://learn.microsoft.com/en-us/microsoft-edge/extensions/developer-guide/native-messaging),
[Firefox](https://developer.mozilla.org/en-US/docs/Mozilla/Add-ons/WebExtensions/Native_messaging).)
The browser starts the host, so it can start VoiceType; an open `connectNative` port keeps the service worker alive
([Chrome 105+](https://developer.chrome.com/docs/extensions/develop/concepts/service-workers/lifecycle)). HTTP on 127.0.0.1
cannot start the app, needs the token copied into the extension, and runs into
[Local Network Access](https://developer.chrome.com/blog/local-network-access) rules.

**Host:** the VoiceType executable with a `--native-host` switch (before any UI), relaying to the running instance over the
pipe or socket. If none runs it starts one only when the feature is enabled, detached: on Windows with
`CREATE_BREAKAWAY_FROM_JOB`, else Firefox kills it with the host; on Unix in a new process group.

**Messages** (UTF-8 JSON with the 4-byte length prefix):

```json
{ "v": 1, "type": "call-started", "site": "meet", "tab": 123, "browser": "chrome", "title": "Weekly sync" }
{ "v": 1, "type": "call-ended",   "site": "meet", "tab": 123 }
{ "v": 1, "type": "ping" }
{ "v": 1, "type": "state", "recording": true }        // host -> extension
```

`title` is optional and off by default. Never send URLs or meeting codes. The host accepts only these types, only from the
listed extension ids, and the only effect of a message is an offer (or Auto, as configured).

**Installation:** a button in Settings > Meetings writes the host manifest and opens the store page.

| Browser | Windows | macOS | Linux |
|---|---|---|---|
| Chrome | `HKCU\Software\Google\Chrome\NativeMessagingHosts\<name>` | `~/Library/Application Support/Google/Chrome/NativeMessagingHosts/` | `~/.config/google-chrome/NativeMessagingHosts/` |
| Edge | `HKCU\Software\Microsoft\Edge\NativeMessagingHosts\<name>` | `~/Library/Application Support/Microsoft Edge/NativeMessagingHosts/` | `~/.config/microsoft-edge/NativeMessagingHosts/` |
| Firefox ([paths](https://developer.mozilla.org/en-US/docs/Mozilla/Add-ons/WebExtensions/Native_manifests)) | `HKCU\Software\Mozilla\NativeMessagingHosts\<name>` | `~/Library/Application Support/Mozilla/NativeMessagingHosts/` | `~/.mozilla/native-messaging-hosts/` |

- **Store edition:** registry writes of a packaged app are private to the package
  ([MSIX](https://learn.microsoft.com/en-us/windows/msix/desktop/desktop-to-uwp-behind-the-scenes#registry)), so browsers would
  not see the key. It needs [flexible virtualization](https://learn.microsoft.com/en-us/windows/msix/desktop/flexible-virtualization)
  with the restricted `unvirtualizedResources` capability (Store approval), or a separate installer step; and an app execution
  alias as the host path. Ship the extension for the zip edition first.
- **Safari:** needs a Safari web extension inside the app, built with Xcode and signed
  ([distribution](https://developer.apple.com/documentation/safariservices/distributing-your-safari-web-extension)). Without
  an Apple Developer ID, leave Safari to the microphone signal.
- **Snap / Flatpak browsers:** Firefox snap has native messaging through a portal
  ([design](https://firefox-source-docs.mozilla.org/toolkit/components/extensions/webextensions/native-messaging-portal-design.html));
  Flatpak browsers and Chromium snap are **unverified, likely not working**. The microphone signal still works there.

## 12. Phases

Built: detector, early buffer, Windows, background and tray, Linux, the macOS watcher, settings. Not built: the browser
extension, macOS tray, notification and login item.

### 12.1 Checked, not checked, and differences

Checked: unit tests with fakes, including a 5-minute backlog with a fake recognizer and translator (complete text, order and
times, translation and speaker labels on and off). In the app on Windows, with a pretended call and a test recording as input:
offer rules, automatic start, model load, catching up, stop after the call, the History entry. A `--background` start showed
no window. On Linux (WSL): silent record and playback streams were detected, and the tray menu answered over a private D-Bus.

Not checked: **any real call**; the Windows tray icon, its menu and notification, hiding and showing the window; translation and
speaker labels during a catch-up in the app; a Linux desktop (tray host, notifications, window hiding, autostart); anything on
macOS; the Store package and its StartupTask.

Differences from the design:

- Windows reads the sessions every second instead of subscribing to events; macOS has no listener that wakes the poll.
- No notification buttons. The offer does not say when the buffer passed 15 minutes, nor that History is off.
- Sleep and session lock do not end a meeting recording by themselves.
- The Store and zip editions have separate data folders, so both can watch at the same time.
- After an in-app update the app restarts with its window, not in the background.
- macOS has no tray, close-to-tray, notification or autostart.
- Linux's earlier status icon (`libraries/VoiceType.Hotkeys`) uses a D-Bus connection that cannot publish objects, so it
  probably never appeared; this feature has its own and leaves the library unchanged.

## 13. Proofs before the build

A Windows console proof listed sessions on every active endpoint (1 capture, 3 render) at 8 MB private; no capture session was
active, so a real detection was not observed. A Python libpulse proof in WSL Ubuntu 24.04 connected and received subscribe
events. Nothing was run on macOS.

## 14. Open questions

1. Should Discord stay off unless chosen (game voice chat)?
2. Should recording without asking exist in the Store edition?
3. Is an Apple Developer ID planned (notifications, login item, Safari)?
4. Is a Store submission with `unvirtualizedResources` worth trying for the extension?
