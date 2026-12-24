#!/bin/bash
# Pictures of one page of the Linux head on a virtual X screen (Xvfb): nothing appears on a real screen.
#   ui-snapshots.sh <folder of a Debug build> <output folder>
# PAGE   VOICETYPE_START_PAGE, for example settings:meetings
# SHOTS  language:width:height ...   one start of the app each, with its own throw-away data root; two pictures: as opened, scrolled down
# CLICKS x,y key:Tab ...             clicked or pressed one after the other in the first of them, a picture after each
# The settings file is copied next to the pictures afterwards.
set -uo pipefail
app=$(realpath "$1"); out=$2; mkdir -p "$out"; out=$(realpath "$out")
pulseaudio --start --exit-idle-time=-1 --log-target=syslog || true
display=90; failed=0

for shot in ${SHOTS:-en:1100:900}; do
  IFS=: read -r language width height <<< "$shot"
  display=$((display + 1)); name="$language-$width"; root=$(mktemp -d)
  printf '{"UiLanguage":"%s","SpokenLanguages":["en"],"FirstRunCompleted":true,"CheckUpdatesOnStart":false}' "$language" > "$root/settings.json"
  Xvfb ":$display" -screen 0 "${width}x${height}x24" > /dev/null 2>&1 & screen=$!
  sleep 1
  export DISPLAY=":$display"
  VOICETYPE_DATA_ROOT=$root VOICETYPE_START_PAGE=${PAGE:-} "$app/VoiceType.Uno" > "$out/$name.log" 2>&1 & pid=$!
  sleep 20
  if ! kill -0 "$pid" 2> /dev/null; then echo "::error::$name: the app has ended"; tail -n 40 "$out/$name.log"; failed=1; kill "$screen"; continue; fi
  window=$(xdotool search --onlyvisible --name VoiceType | tail -n 1)
  xdotool windowmove "$window" 0 0 windowsize "$window" "$width" "$height" windowfocus "$window" || true
  sleep 3
  import -window root "$out/$name-1.png"
  n=1
  if [[ -n "${CLICKS:-}" && $display -eq 91 ]]; then
    for at in $CLICKS; do
      n=$((n + 1))
      if [[ $at == key:* ]]; then xdotool key "${at#key:}"; else xdotool mousemove "${at%,*}" "${at#*,}" click 1; fi
      sleep 2; import -window root "$out/$name-$n.png"
    done
  fi
  xdotool mousemove $((width * 2 / 3)) $((height / 2)); xdotool click --repeat 40 --delay 30 5; sleep 2
  import -window root "$out/$name-end.png"
  kill "$pid" 2> /dev/null; wait "$pid" 2> /dev/null; kill "$screen" 2> /dev/null
  cp "$root/settings.json" "$out/$name-settings.json"; find "$root" -maxdepth 1 -name '*.log' -exec cp {} "$out/" \;
  echo "$name: $(python3 -c 'import json,sys; print(json.dumps(json.load(open(sys.argv[1])).get("Meetings")))' "$root/settings.json")"
done
exit $failed
