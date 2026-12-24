"""The whole path of the automatic meeting recording on Linux, with real audio streams and real models, without a person:

  a "zoom" that uses the (virtual) microphone and plays -> the notification -> its button is pressed 15 s later -> the
  recording has the beginning -> the call ends -> the recording stops by itself -> speakers -> names;
  a microphone that is on for 3 s only -> nothing is kept;
  a second call in a program that is recorded without asking -> the same people are recognised by their voices.

    dbus-run-session -- /usr/bin/python3 run.py <Debug build folder> <models root> <call audio folder> <output folder>

Needs pulseaudio, pulseaudio-utils, xvfb, imagemagick, python3-dbus, python3-gi. Only for a machine without a user: it changes
the default devices of the PulseAudio it runs in.
"""
import collections
import json
import os
import pathlib
import re
import shutil
import subprocess
import sys
import threading
import time
import urllib.request

import dbus
import dbus.mainloop.glib
import dbus.service
from gi.repository import GLib

app, models, audio, out = (pathlib.Path(a).resolve() for a in sys.argv[1:5])
out.mkdir(parents=True, exist_ok=True)
root = out / "data"
PORT = 47321
T0 = time.time()
results = []


def say(text):
    print(f"[{time.time() - T0:6.1f}] {text}", flush=True)


def check(name, ok, detail=""):
    results.append((name, bool(ok), str(detail)))
    say(f"{'ok  ' if ok else 'FAIL'} {name}: {detail}")


# -- the desktop's notification service, and its user ---------------------------------------------------------------------
class Notifications(dbus.service.Object):
    def __init__(self, bus):
        self.name = dbus.service.BusName("org.freedesktop.Notifications", bus)
        super().__init__(self.name, "/org/freedesktop/Notifications")
        self.shown, self.closed, self.next = [], [], 0

    @dbus.service.method("org.freedesktop.Notifications", in_signature="susssasa{sv}i", out_signature="u")
    def Notify(self, app_name, replaces, icon, summary, body, actions, hints, timeout):
        self.next = int(replaces) or self.next + 1
        self.shown.append((time.time(), self.next, str(summary), str(body), [str(a) for a in actions]))
        say(f"notification {self.next}: {summary} | {body} | {[str(a) for a in actions]}")
        return dbus.UInt32(self.next)

    @dbus.service.method("org.freedesktop.Notifications", in_signature="u")
    def CloseNotification(self, id):
        self.closed.append((time.time(), int(id)))

    @dbus.service.method("org.freedesktop.Notifications", out_signature="as")
    def GetCapabilities(self):
        return ["actions", "body"]

    @dbus.service.method("org.freedesktop.Notifications", out_signature="ssss")
    def GetServerInformation(self):
        return "meeting-e2e", "VoiceType", "1", "1.2"

    @dbus.service.signal("org.freedesktop.Notifications", signature="us")
    def ActionInvoked(self, id, action):
        pass

    def press(self, id, action):
        GLib.idle_add(lambda: self.ActionInvoked(dbus.UInt32(id), action) and False)


# -- the app --------------------------------------------------------------------------------------------------------------
def settings():
    root.mkdir(parents=True, exist_ok=True)
    (root / "settings.json").write_text(json.dumps({
        "UiLanguage": "en", "SpokenLanguages": ["en"], "Language": "en", "FirstRunCompleted": True, "CheckUpdatesOnStart": False,
        "ModelsRootPath": str(models), "SelectedModel": "parakeet-ultra-onnx-int4-v2",
        "ModelPath": str(models / "asr/parakeet-ultra-onnx-int4-v2"), "IsTextInjectionEnabled": False, "TranslationEnabled": False,
        "Meetings": {"Enabled": True, "Mode": "Offer", "Programs": {"teams": "Auto"}},
        "Mcp": {"Enabled": True, "Port": PORT},
        "History": {"AutoTitles": False, "Speakers": {"LiveLabels": True, "AutoAfterStop": "Best", "Voices": {"Enabled": True}}},
    }, indent=1), encoding="utf-8")


def mcp(tool, **arguments):
    token = (root / "mcp-token.txt").read_text().strip()
    body = json.dumps({"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": tool, "arguments": arguments}}).encode()
    request = urllib.request.Request(f"http://127.0.0.1:{PORT}/mcp", body, {
        "Authorization": f"Bearer {token}", "Content-Type": "application/json", "Accept": "application/json, text/event-stream"})
    text = urllib.request.urlopen(request, timeout=60).read().decode()
    line = re.search(r"^data: (.+)$", text, re.M)
    reply = json.loads(line.group(1) if line else text)
    if "error" in reply:
        raise RuntimeError(f"{tool}: {reply['error']}")
    answer = "\n".join(c.get("text", "") for c in reply["result"]["content"])
    if reply["result"].get("isError"):
        raise RuntimeError(f"{tool}: {answer}")
    return answer


def mcp_json(tool, **arguments):
    return json.loads(mcp(tool, **arguments))


def wait(what, condition, seconds, every=0.5):
    end = time.time() + seconds
    while time.time() < end:
        if process.poll() is not None:
            raise RuntimeError(f"the app ended with {process.returncode} while waiting for {what}")
        try:
            value = condition()
        except (OSError, ValueError):
            value = None
        if value:
            return value
        time.sleep(every)
    return None


def picture(name):
    subprocess.run(["import", "-window", "root", str(out / f"{name}.png")], check=False)


def meetings_log():
    file = root / "meetings.log"
    return file.read_text(encoding="utf-8") if file.exists() else ""


def is_recording():
    return mcp_json("recording_status").get("isRecording")


def sessions():
    folder = root / "sessions"
    return sorted(str(p.relative_to(folder)) for p in folder.rglob("*") if p.is_file()) if folder.exists() else []


# -- a call: one program that holds the microphone and plays the others; the room speaks through another one ---------------
class Call:
    def __init__(self, program, key):
        binary = out / "bin" / program
        binary.parent.mkdir(exist_ok=True)
        if not binary.exists():
            shutil.copy(shutil.which("pacat"), binary)
        raw = ["--format=s16le", "--rate=16000", "--channels=1", "--latency-msec=100"]
        self.started = time.time()
        self.parts = [subprocess.Popen([binary, "--record", "--device=room.monitor", *raw], stdout=subprocess.DEVNULL)]
        if key:
            self.parts.append(subprocess.Popen([binary, "--playback", "--device=remote", *raw, str(audio / f"{key}-call.raw")]))
            self.parts.append(subprocess.Popen(["pacat", "--playback", "--device=room", *raw, str(audio / f"{key}-room.raw")]))
        say(f"{program} is in a call ({key or 'the microphone only'})")

    def talk_over(self):
        return self.parts[1].poll() is not None and self.parts[2].poll() is not None

    def end(self):
        for part in self.parts:
            part.terminate()
            part.wait()
        self.ended = time.time()
        say("the call is over")


# -- the result against the script ----------------------------------------------------------------------------------------
def words(text):
    return re.findall(r"[a-z0-9']+", text.lower())


def compare(reference, heard):
    """Word errors and, for every matching word, (who said it, who the transcript names)."""
    a, b = [w for w, _ in reference], [w for w, _ in heard]
    d = [[0] * (len(b) + 1) for _ in range(len(a) + 1)]
    for i in range(len(a) + 1):
        for j in range(len(b) + 1):
            d[i][j] = (i + j if not i or not j else
                       min(d[i - 1][j] + 1, d[i][j - 1] + 1, d[i - 1][j - 1] + (a[i - 1] != b[j - 1])))
    i, j, pairs = len(a), len(b), []
    while i and j:
        if d[i][j] == d[i - 1][j - 1] + (a[i - 1] != b[j - 1]):
            if a[i - 1] == b[j - 1]:
                pairs.append((i - 1, reference[i - 1][1], heard[j - 1][1]))
            i, j = i - 1, j - 1
        elif d[i][j] == d[i - 1][j] + 1:
            i -= 1
        else:
            j -= 1
    return d[-1][-1], pairs[::-1]


def transcript(id):
    text = mcp("get_transcript", recordingId=id)
    heard = []
    for line in text.splitlines():
        found = re.match(r"\[\d+:\d+(?::\d+)?\] (?:([^:]{1,40}): )?(.*)", line)
        if found:
            heard += [(w, found.group(1)) for w in words(found.group(2))]
    return text, heard


def judge(key, label):
    script = json.loads((audio / f"{key}.json").read_text(encoding="utf-8"))
    reference = [(w, t["who"]) for t in script for w in words(t["text"])]
    recording = mcp_json("list_recordings")["recordings"][0]
    id = recording["id"]
    speakers = wait("the speakers", lambda: (s := mcp_json("list_speakers", recordingId=id)).get("speakers") and s, 240, 5)
    time.sleep(15)  # the voices are identified after the speakers are saved
    speakers = mcp_json("list_speakers", recordingId=id)
    text, heard = transcript(id)
    (out / f"{label}.txt").write_text(text + "\n\n" + json.dumps([recording, speakers], indent=1, ensure_ascii=False), encoding="utf-8")
    print(text, flush=True)
    talk = script[-1]["end"]
    last = max((p for p in re.findall(r"^\[(\d+):(\d+):(\d+)\]", text, re.M)), default=("0", "0", "0"))
    last = int(last[0]) * 3600 + int(last[1]) * 60 + int(last[2])
    check(f"{label}: the times are right", abs(last - script[-1]["start"]) <= 3, f"the last reply at {last} s, said at {script[-1]['start']:.0f} s of {talk:.0f} s")
    errors, pairs = compare(reference, heard)
    check(f"{label}: words", errors <= 0.08 * len(reference), f"{errors} errors in {len(reference)} words")
    first = len(words(script[0]["text"]))
    kept = sum(1 for i, _, _ in pairs if i < first)
    check(f"{label}: the first sentence, said before anybody answered", kept >= 0.85 * first, f"{kept} of {first} words")
    return id, speakers, pairs


def follow(call, label):
    """Live text while the call goes on, then the end."""
    live, seen = "", 0
    while not call.talk_over():
        time.sleep(5)
        live = mcp("get_live_text")
        if seen < 3 and time.time() - call.started > 20 * (seen + 1):
            seen += 1
            picture(f"{label}-live-{seen}")
    picture(f"{label}-live-end")
    call.end()
    stopped = wait("the end of the recording", lambda: not is_recording(), 120, 1)
    check(f"{label}: stopped by itself", stopped, f"{time.time() - call.ended:.0f} s after the call")
    (out / f"{label}-live.txt").write_text(live, encoding="utf-8")
    say("live: " + live[-600:].replace("\n", " / "))


def main():
    check("model loaded", wait("the model", lambda: mcp_json("recording_status").get("modelReady"), 90, 1))
    time.sleep(3)
    subprocess.run(["xdotool", "mousemove", "322", "492", "click", "1"], check=False)  # "Not now" of the Uno developer window (Debug only)
    time.sleep(1)
    picture("start")

    call = Call("zoom", "kickoff")
    offer = wait("the offer", lambda: desktop.shown, 40)
    check("offer: shown", offer, f"{offer[0][0] - call.started:.1f} s after the microphone went on" if offer else meetings_log())
    if not offer:
        call.end()
        return
    time.sleep(1)
    picture("offer")
    check("offer: nothing is recorded or written yet", not is_recording() and not sessions(), sessions()[:5])
    time.sleep(14)
    desktop.press(offer[0][1], "record")
    answered = time.time()
    started = wait("the recording", is_recording, 40)
    check("offer: recording after the button", started, f"{time.time() - answered:.1f} s")
    caught = wait("the beginning in the live text", lambda: "morning" in mcp("get_live_text").lower(), 60, 0.5)
    check("live: the beginning is there", caught, f"{time.time() - answered:.1f} s after the answer")
    follow(call, "offered")
    id, speakers, pairs = judge("kickoff", "offered")
    votes = collections.defaultdict(collections.Counter)
    for _, who, named in pairs:
        votes[named][who] += 1
    right = sum(v.most_common(1)[0][1] for v in votes.values())
    check("offered: words with the right speaker", right >= 0.9 * len(pairs), f"{right} of {len(pairs)}, {len(speakers['speakers'])} speakers for 4 people")
    for speaker in speakers["speakers"]:
        if votes[speaker["name"]]:
            mcp("rename_speaker", recordingId=id, speaker=speaker["id"], newName=votes[speaker["name"]].most_common(1)[0][0])

    before, notified = sessions(), len(desktop.shown)
    short = Call("zoom", None)
    time.sleep(3)
    short.end()
    time.sleep(12)
    check("false start: nothing kept, nobody asked", sessions() == before and len(desktop.shown) == notified and not is_recording(),
          f"{len(sessions()) - len(before)} new files")

    notified = len(desktop.shown)
    call = Call("teams-for-linux", "weekly")
    started = wait("the recording", is_recording, 40)
    check("automatic: recording without a question", started, f"{time.time() - call.started:.1f} s after the microphone went on")
    follow(call, "automatic")
    id, speakers, pairs = judge("weekly", "automatic")
    right = sum(1 for _, who, named in pairs if who == named)
    check("automatic: words with the right name", right >= 0.8 * len(pairs), f"{right} of {len(pairs)}, names: {[s['name'] for s in speakers['speakers']]}")
    say(f"notifications of the second call: {[n[2:4] for n in desktop.shown[notified:]]}")


dbus.mainloop.glib.DBusGMainLoop(set_as_default=True)
desktop = Notifications(dbus.SessionBus())
loop = GLib.MainLoop()
threading.Thread(target=loop.run, daemon=True).start()

subprocess.run(["pulseaudio", "--start", "--exit-idle-time=-1"], check=False)
for sink in ("remote", "room"):
    subprocess.run(["pactl", "load-module", "module-null-sink", f"sink_name={sink}", "rate=48000"], check=True, stdout=subprocess.DEVNULL)
subprocess.run(["pactl", "set-default-sink", "remote"], check=True)
subprocess.run(["pactl", "set-default-source", "room.monitor"], check=True)

settings()
screen = subprocess.Popen(["Xvfb", ":95", "-screen", "0", "1280x900x24"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
time.sleep(1)
os.environ.update(DISPLAY=":95", VOICETYPE_DATA_ROOT=str(root), VOICETYPE_MEETING_LOG="1")
log = open(out / "app.log", "w")
process = subprocess.Popen([app / "VoiceType.Uno"], stdout=log, stderr=subprocess.STDOUT, cwd=app)
try:
    if not wait("the app", lambda: (root / "mcp-token.txt").exists() and mcp("recording_status"), 90, 1):
        raise RuntimeError("the app does not answer")
    main()
except Exception as error:  # the report below is written in any case
    check("run", False, repr(error))
    picture("failure")
finally:
    process.terminate()
    try:
        process.wait(20)
    except subprocess.TimeoutExpired:
        process.kill()
    screen.terminate()
    for file in ("meetings.log", "settings.json"):
        if (root / file).exists():
            shutil.copy(root / file, out / file)
    lines = ["| Check | Result | |", "|---|---|---|"] + [f"| {n} | {'ok' if ok else '**failed**'} | {d} |" for n, ok, d in results]
    (out / "report.md").write_text("\n".join(lines) + "\n", encoding="utf-8")
    print("\n".join(lines), flush=True)
sys.exit(0 if results and all(ok for _, ok, _ in results) else 1)
