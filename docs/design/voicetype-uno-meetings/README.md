# Design: offer to record when a meeting starts

Status: proposal, 2026-12-24. Nothing in the repository was changed.

## 1. Answer in short

Yes, it can be built on all three desktop systems. It is not a plugin per program: one built-in watcher asks the audio system
"which program is using the microphone", and a short catalog says which programs are meeting programs. A browser extension is
an optional later addition that names the site. By default VoiceType **offers** to record; starting by itself is a per-program opt-in.

| System | Verdict | Signal | Main obstacle |
|---|---|---|---|
| Windows | **Feasible, mechanism tested** | Core Audio sessions, events | Tray, hide-to-tray and autostart do not exist yet; notification buttons only on the Store head |
| Linux | **Feasible, listing and events tested in WSL (no real app)** | PulseAudio protocol (also pipewire-pulse) | GNOME hides tray icons without an extension; sandboxed browsers |
| macOS 14+ | **Feasible on paper, nothing tested** | Core Audio process objects | Needs a Mac; ad-hoc signing may limit notifications and login item |

Links: the key ones (session notification, StartupTask, app notifications, native messaging for Chrome, Edge and Firefox,
MSIX virtualization, service worker lifetime, notification spec, Background portal, SMAppService, Core Audio symbols, Media
Capture) were read or searched for this document; the other reference links (API pages by name, Run keys, autostart spec,
Safari, Firefox portal design, legal texts) were given from knowledge and should be clicked once.

## 2. What is missing in the app today

Checked in the sources:

- Tray: `Services/Platform/TrayIndicator.cs` has a Linux implementation only (`Activated` and a status; no menu, so no "Quit").
- No close-to-tray, no background start, no autostart, no single-instance guard, no notifications. (`AutoStartRecognition` means
  "start recording when the app opens", which is a different thing.)
- Uno 7.0.65: the Win32, X11 and macOS window wrappers have `ShowCore` but no `HideCore` override (checked in the assembly
  metadata, not at run time), so `AppWindow.Hide()` cannot be relied on. Hide the window natively (`ShowWindow(SW_HIDE)`,
  `XUnmapWindow`, `orderOut:`). `AppWindow.Closing` can be cancelled on all three (`SupportsClosingCancellation`;
  [docs](https://platform.uno/docs/articles/features/app-close-handler.html)).
- The speech model is loaded at start (`MainViewModel.InitializeModelAsync`), so a waiting app would hold the model.
- Recording starts only after the model is ready (`ToggleAsync` awaits `EnsureModelReadyAsync`): words spoken while it loads are lost.
- Recording takes its options from persisted settings. A meeting recording needs per-session overrides (section 6).

## 3. Detection

### 3.1 Windows

- Per active endpoint (capture and render): `IAudioSessionManager2` -> session enumerator, `RegisterSessionNotification`
  ([docs](https://learn.microsoft.com/en-us/windows/win32/api/audiopolicy/nf-audiopolicy-iaudiosessionmanager2-registersessionnotification):
  needs an MTA thread, and `GetCount` must be called before notifications arrive), then
  [`IAudioSessionEvents`](https://learn.microsoft.com/en-us/windows/win32/api/audiopolicy/nn-audiopolicy-iaudiosessionevents) per session
  and [`IAudioSessionControl2::GetProcessId`](https://learn.microsoft.com/en-us/windows/win32/api/audiopolicy/nf-audiopolicy-iaudiosessioncontrol2-getprocessid).
  [`AudioSessionState`](https://learn.microsoft.com/en-us/windows/win32/api/audiosessiontypes/ne-audiosessiontypes-audiosessionstate):
  Active = a stream is running. No audio client is created, so the watcher never opens the microphone.
- Endpoints come and go: also register `IMMNotificationClient` and rebuild on change (not in the proof).
- **The session often belongs to a child process.** Tested here: the audio session of new Teams is `msedgewebview2.exe`, whose
  grandparent is `ms-teams.exe`. The detector must walk the parent chain to the first catalog program (and check that the parent
  is older than the child, because process ids are reused). Never catalog `msedgewebview2` itself.
- `CapabilityAccessManager\ConsentStore\microphone` in the registry (`LastUsedTimeStop = 0` while in use) is **undocumented**.
  The proof reads it in about 1 ms. Use it at most as a diagnostic, not as the signal: it has no render side and no process id.

### 3.2 Linux

- libpulse: `pa_context_subscribe` for source-output and sink-input, then list both
  ([subscribe API](https://freedesktop.org/software/pulseaudio/doxygen/subscribe.html),
  [introspection](https://freedesktop.org/software/pulseaudio/doxygen/introspect.html)). PipeWire systems serve the same
  protocol through [pipewire-pulse](https://docs.pipewire.org/page_man_pipewire-pulse_1.html). No `pactl` needed (WSL Ubuntu
  did not have it); `libpulse.so.0` is enough. No stream is created.
- Identify by `application.process.binary`, then `pipewire.access.portal.app_id`
  ([PipeWire portal](https://docs.pipewire.org/page_portal.html)) for Flatpak, then `application.id` / `application.name`.
  Process ids reported from a sandbox may not be host ids, so do not depend on them there. A corked stream counts as inactive.
  The exact properties each program sets are **unverified**.
- A pure ALSA client that bypasses the sound server is invisible. Accept that.

### 3.3 macOS 14+

- [`kAudioHardwarePropertyProcessObjectList`](https://developer.apple.com/documentation/coreaudio/kaudiohardwarepropertyprocessobjectlist),
  [`kAudioProcessPropertyIsRunningInput`](https://developer.apple.com/documentation/coreaudio/kaudioprocesspropertyisrunninginput)
  / `...IsRunningOutput`, `...PID`, `...BundleID`. `Info.plist` already requires macOS 14.0, so no older fallback is needed
  (`kAudioDevicePropertyDeviceIsRunningSomewhere` says only that somebody uses a device).
- **Poll every 2 s.** Developers report that listeners for the IsRunningInput/Output properties do not fire
  ([forum 770348](https://developer.apple.com/forums/thread/770348); seen through a search summary, the page itself answered 429).
- Permission: reading these properties is believed to need no TCC prompt. **Unverified**; check first on a Mac.
- Helper processes: browsers and Electron apps hold audio in helpers (`com.google.Chrome.helper...`), so match by bundle-id
  prefix. Safari's audio is likely `com.apple.WebKit.GPU` and FaceTime's likely `avconferenced` (both **assumed**).
- Put it in the Swift helper as a new `watch` mode that prints one JSON line per change and exits on stdin EOF, the same
  contract as `mic` / `system`.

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

Every **A** cell is closed by running the watcher during a real call and reading the names (phase 0). The catalog is data:
one file with system, match, display name, class (Meeting, Messenger, Browser), and users can add a program from the list of
programs seen using the microphone.

## 5. State machine

```
Off -> Watching -> Candidate --(held for T_on)--> Offered ---- Record ----> Recording -> Ending -> Watching
                      |                           |    \-(mode Auto)------> Recording     ^  |
                      +--(released)--> Watching   +--ignored/declined--> Suppressed        +--+ (audio returns)
```

| Timing | Value (start values, to be tuned in phase 0) |
|---|---|
| T_on, Meeting programs | capture active 5 s |
| T_on, Slack, Discord, Telegram, WhatsApp, browsers | capture **and** playback active 15 s |
| Gap tolerated inside T_on | 3 s |
| Offer stays | 60 s, then only the tray item remains |
| Meeting ended | neither capture nor playback from that program for 60 s |
| Capture gone, playback goes on | keep recording; after 10 min ask "Still in the meeting?" (never stop by this alone) |
| Both VoiceType inputs silent for 10 min | ask the same |
| Suppressed until | the program has released all audio for 60 s |

Rules:

- Already recording (manual, hotkey or MCP): do nothing.
- Stop automatically only a recording this feature started. If the user pauses, types into the field or changes the source,
  the recording becomes the user's and is never stopped automatically.
- The user stops it during the meeting -> Suppressed; do not offer again for the same call.
- Two programs at once: one recording (the system audio is mixed anyway); it ends when both are gone.
- Sleep or session lock: end the meeting recording.
- Exclude VoiceType's own process id and its helper children.

### Mute

Muting must not stop a recording. How each program treats the microphone stream when muted is **not tested**. Native clients
commonly keep it open (Teams needs it for "you are muted"; only third-party sources found). On the web the
[Media Capture spec](https://www.w3.org/TR/mediacapture-streams/) says a browser SHOULD release the device within 3 s when every
track is muted or disabled, so a muted web call may look like "no capture". Hence the end rule needs **both** directions to be
silent. A listener who is muted while others speak keeps playback active. The reverse risk: the same browser starts a video
right after the call, and the recording goes on; the silence and 10-minute questions and the extension cover that.

## 6. What a meeting recording does

Per-session overrides, never written back to the settings:

- **Text injection OFF.** `IsTextInjectionEnabled` is true by default; without this the meeting would be typed into whatever
  window has focus, for instance the meeting chat. This is the most important rule in this document.
- Audio source **Mix** (microphone + system audio). With Mic only, the other participants are missing with headphones.
- History on (if History is disabled, say so in the offer and do not record silently into nothing).
- Title: "Teams, 24 Dec 14:00". Manifest: add `origin: "meeting"` and the program name.
- **Capture starts the moment the program turns the microphone on** (maintainer's requirement, 2026-12-24), see 6.1.

### 6.1 Nothing is lost: the early buffer

Requirement in the maintainer's words: record at once when the microphone is activated; a false start is erased; when it is confirmed, nothing is missing.

- Entering **Candidate** (not Offered, not Recording) opens our own capture (Mix) and fills `MeetingPreRoll`. The call programs open the microphone on their
  "join" screen, so the buffer normally begins before the first word of the meeting.
- The buffer lives **in memory only**. Nothing is written to disk and nothing is recognized before the confirmation, so erasing a false start means dropping
  (and overwriting) a buffer; there is no file to delete and nothing to recover after a crash.
- Size: 16 kHz mono 16-bit = 1.9 MB per minute. Kept whole for the first 15 minutes (29 MB); an offer that is still unanswered after that keeps the newest 15 minutes and the offer says so.
- **Confirmed** (Record, or Auto after T_on): a normal recording is created with the start time of the buffer, the buffered audio goes in front of the live audio
  through the same queue, and the recognizer catches up (it is several times faster than real time). The model may load meanwhile: capture does not wait for it.
- **False start** (released before T_on), **Not now**, **Never**, or the call ended without an answer: the buffer is overwritten with zeros and dropped, the capture is closed.
- The offer stays answerable for the whole call (notification for 60 s, then the tray item and a line in the window), and a late "Record" still has the beginning.
- Detection must not cost the first seconds: Windows and Linux deliver events; on macOS a listener on `kAudioDevicePropertyDeviceIsRunningSomewhere` of the input device
  wakes the process poll at once instead of waiting for the 2 s tick (**to be verified on a Mac**).
- Our own capture must never look like a meeting (own process id and helper excluded) and must not keep a finished one alive.
- The system shows VoiceType as a microphone user from the first second. That is honest and stays so; the settings text says it before the feature is switched on.
- Settings: `KeepBeginning` (on). Off = the microphone is opened only after the confirmation, for people who want that.

## 7. Architecture

```
VoiceType.Uno.Core/Services/Meetings/          pure, tested with fakes and a fake TimeProvider
  AudioUse.cs              record AudioUse(string ProgramKey, int ProcessId, bool Capturing, bool Playing)
  IAudioActivitySource.cs  event Action<IReadOnlyList<AudioUse>>? Changed; StartAsync; IAsyncDisposable
  MeetingCatalog.cs        match rules and program classes
  ProcessOwnerResolver.cs  parent-chain / bundle-prefix logic over an injected process lookup
  MeetingDetector.cs       the state machine of section 5; emits Offer, Start, AskStillThere, Stop
  MeetingSettings.cs       AppSettings.Meetings
  MeetingPreRoll.cs        the early buffer of 6.1: bounded, in memory, erased on a false start, handed over on a confirmation
  IMeetingPrompter.cs      show and withdraw an offer; answers Record / Not now / Never for this program
  IMeetingRecorder.cs      StartAsync(MeetingRecordingOptions), StopAsync, "user took over" event
  ExtensionMessages.cs     parsing and merging extension events into the detector
  HelperActivityReader.cs  JSON lines from the macOS helper (like HelperAudioSource)
VoiceType.Uno (app head)
  Services/Meetings/WindowsAudioActivitySource.cs    COM as in the proof ([GeneratedComInterface] for trimming)
  Services/Meetings/LinuxAudioActivitySource.cs      libpulse
  Services/Meetings/*Prompter.cs, *Autostart.cs
  Services/Platform/WindowsTrayIndicator.cs          Shell_NotifyIcon; Linux tray gets a menu
  Presentation/MainViewModel.Meetings.cs             IMeetingRecorder over the same start/stop as the button
  Presentation/Settings/MeetingsSection.cs
Packaging/macOS/voicetype-audio.swift                `watch` mode (and later status item + notifications)
```

The source reports snapshots, not edges: a lost event then corrects itself at the next one, and the fake is trivial. Add a slow
re-scan (30 s) on Windows and Linux as a safety net.

Tests (no audio): the early buffer (every way out erases it or hands it over whole, order of buffered and live audio, the 15-minute bound, start time), debounce and suppression timings, muted-web-call sequence, manual recording in the way, user takeover,
two programs, owner resolution with a fake process tree, catalog matching per system, extension message parsing.

## 8. Settings and texts

`AppSettings.Meetings`: `Enabled` (false), `Programs[key] = Off | Offer | Auto` (Offer; Discord Off), `AudioSource` ("Mix"),
`StopWhenEnded` (true), `KeepBeginning` (true), `StayInTray` (false), `StartWithSystem` (false). Phone heads compile none of it.

English source strings (to `Localization/Strings/<code>/Meetings.json`, 16 languages):

| Key | Text |
|---|---|
| Section | Meetings |
| Enable | Offer to record when a meeting starts |
| Enable.Detail | VoiceType watches which programs use the microphone. When a meeting program turns it on, VoiceType keeps the sound in memory, so the beginning is not lost. If you do not choose Record, the sound is erased and never reaches the disk. |
| Offer.Title | {program} is using the microphone |
| Offer.Body | Record and transcribe this call? The recording will start from the beginning of the call. |
| Offer.Record / NotNow / Never | Record / Not now / Never for {program} |
| Auto.Confirm | VoiceType will record {program} calls without asking. Tell the other participants: in many places recording without consent is illegal. |
| Recording.Status | Recording a {program} call |
| StillThere | Still in the meeting? |
| Background / Autostart | Keep running in the tray when the window is closed / Start with the system |

Also update `docs/voicetype.md` and `llms.txt` in the same change (repository rule).

## 9. Privacy and consent

- Default is Offer. Auto is set per program, after the confirmation text above. Recording laws differ; some require all
  parties to agree (for example [California PC 632](https://leginfo.legislature.ca.gov/faces/codes_displaySection.xhtml?lawCode=PEN&sectionNum=632),
  [German StGB 201](https://www.gesetze-im-internet.de/englisch_stgb/englisch_stgb.html); not re-read for this document, not legal advice).
- The early buffer (6.1) is sound of other people too: memory only, erased without a confirmation, described in the settings text and in `docs/privacy.html`.
- A visible indicator for the whole recording (tray state plus the window's own state). Never hidden recording.
- The watcher keeps the list of microphone users in memory only. Nothing is logged by default; a debug log records catalog
  programs only. The History entry stores the program's name, no window title or URL.
- Windows titles are not needed. macOS would require Screen Recording permission to read other windows' titles
  ([forum](https://developer.apple.com/forums/thread/126860)); do not ask for it.
- An offer can appear while the user shares the screen, and others then see it. Systems often suppress notifications then
  (Windows: [`SHQueryUserNotificationState`](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shqueryusernotificationstate));
  keep the text free of meeting names.

## 10. Waiting in the background

**One process, not a separate watcher** (recommended). `--background` start: no window shown, no speech model, no Gemma.
The model loads when an offer appears or recording starts, and is unloaded again afterwards in this mode (new: unloading).
The watcher itself is cheap: the Windows proof used 16 ms CPU to set up, none measurable while waiting, 8 MB private /
29 MB working set as a whole .NET process. The idle cost of the Uno app without a model was **not measured**; measure it in
phase 2 and consider a small separate watcher only if it is large (a second binary means more signing, updating and packaging).

| | Autostart | Tray | Single instance |
|---|---|---|---|
| Windows zip | `HKCU\...\Run` ([docs](https://learn.microsoft.com/en-us/windows/win32/setupapi/run-and-runonce-registry-keys)) | `Shell_NotifyIcon` ([docs](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/nf-shellapi-shell_notifyiconw)) | named mutex + named pipe |
| Windows Store | [`StartupTask`](https://learn.microsoft.com/en-us/uwp/api/windows.applicationmodel.startuptask) in the manifest; the user controls it in Settings | same | same (names per package) |
| macOS | [`SMAppService.mainApp`](https://developer.apple.com/documentation/servicemanagement/smappservice) (13+); with ad-hoc signing **unverified**, fallback a LaunchAgent plist | `NSStatusItem` from the Swift helper | LaunchServices + lock file |
| Linux | [XDG autostart](https://specifications.freedesktop.org/autostart-spec/latest/); Flatpak would use the [Background portal](https://flatpak.github.io/xdg-desktop-portal/docs/doc-org.freedesktop.portal.Background.html) | existing StatusNotifierItem plus a menu | lock file + unix socket |

The zip and Store editions can both be installed; use one machine-wide-per-user mutex name so only one of them watches.
The in-app updater restarts the app: it must restart into background mode.

### Notifications with a button

- Store head (`net11.0-windows...`): Windows App SDK
  [`AppNotificationManager`](https://learn.microsoft.com/en-us/windows/apps/develop/notifications/app-notifications/app-notifications-quickstart),
  buttons Record / Not now; the manifest needs the toast activator and COM server entries; not supported when elevated.
- Zip head: it is `net11.0-desktop`, without Windows Runtime projections. First version: a `Shell_NotifyIcon` notification
  ([`NIF_INFO`](https://learn.microsoft.com/en-us/windows/win32/api/shellapi/ns-shellapi-notifyicondataw), no buttons) where a
  click means Record (`NIN_BALLOONUSERCLICK`), plus tray menu items. Buttons would need hand-written WinRT interop or an
  own small window.
- macOS: `UNUserNotificationCenter` with actions from a process inside the bundle. Whether an ad-hoc signed app gets
  authorisation is **unverified**; fallback: the status item menu.
- Linux: [`org.freedesktop.Notifications`](http://specifications.freedesktop.org/notification/latest/protocol.html)
  `Notify` with actions and the `ActionInvoked` signal; check the `actions` capability, fall back to the tray menu.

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

Sizes: S = a few files, M = a subsystem with tests, L = several platform pieces.

| Phase | Content | Size | Main risk |
|---|---|---|---|
| 0 | Run the proof (with a log) during real calls in each program: names, owner chain, mute, leave, idle. Fill the table | S, needs a person in calls | none; without it the catalog is guesswork |
| **1 (first useful release)** | Windows, both heads, while the app is open (minimized is enough): detector in Core, **the early buffer (6.1)**, Windows source, offer (toast on Store, clickable tray notification on zip), meeting recording with Mix and injection off, end rule, settings | M | wrong owner or end detection; meeting typed into a window if the override is missed |
| 2 | Background: tray + menu, close-to-tray, autostart, single instance, `--background` without model, unload | L | Uno window hiding, updater restart, idle memory |
| 3a | Linux source, D-Bus notification, autostart, tray menu | S-M | app properties differ per distribution and sandbox |
| 3b | macOS `watch` mode, status item, notification, login item | M | needs a Mac; ad-hoc signing |
| 4 | Extension for Chrome, Edge, Firefox + native host | M + store reviews | site changes, Store-edition registration |

## 13. Proofs and what they showed

`winproof\` (`dotnet build -c Release`, then `winproof.exe 20 [--all]`): lists sessions on every active capture and render
endpoint, subscribes to new sessions and state changes, reads the ConsentStore. On this Windows 11 machine: 1 capture and 3
render endpoints; setup 16 ms CPU; 0 ms measurable CPU in 20 s of waiting; 29 MB working set, 8 MB private; new-session and
state-change (Active, Inactive, Expired; the Active one from the system sounds session) events arrived
during a 590 s run, which used 16 ms CPU while listening (7 MB private at the end); ConsentStore read in about 1 ms. No capture session was active, so
**Active capture, and therefore a real detection, was not observed**.

`linuxproof\pa_watch.py` (Python + libpulse, run in WSL Ubuntu 24.04 against the WSLg PulseAudio 17 server): connected,
listed source outputs and sink inputs (none), received subscribe events (a second client of its own, to prove delivery),
1.9 ms CPU in 10 s, 16 MB. No recording application, no PipeWire, no Flatpak or Snap.

Nothing was run on macOS.

## 14. Open questions

1. Is "offer by default, Auto per program" the wanted behaviour, and should Auto exist at all in the Store edition?
2. Should Discord be off by default (game voice chat)?
3. Phase 1 without tray and autostart: acceptable as a first release?
4. Keep the audio of meeting recordings by default (current History setting) or ask per meeting?
5. Who has a Mac for 3b, and is an Apple Developer ID planned (notifications, login item, Safari)?
6. Is a Store submission with `unvirtualizedResources` worth trying for the extension?
