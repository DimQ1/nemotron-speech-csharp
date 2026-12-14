#!/bin/bash
# Runs a timing command only on a quiet machine: the other agent's CPU lock file absent and total CPU load below 20 % (two 3 s samples
# before AND after). If the machine got busy or the lock appeared during the run the output is discarded and the command is retried.
#   quiet_run.sh <lockfile> <output-file> <command ...>
LOCK="$1"; OUT="$2"; shift 2
load() { powershell -NoProfile -c "(Get-Counter '\Processor(_Total)\% Processor Time' -SampleInterval 3 -MaxSamples 2 | % { [math]::Round(\$_.CounterSamples.CookedValue,1) } ) -join ' '"; }
quiet() { [ ! -e "$LOCK" ] && l=$(load) && awk -v a="${l% *}" -v b="${l#* }" 'BEGIN{exit !(a<20 && b<20)}'; }
for attempt in $(seq 1 200); do
  until quiet; do sleep 20; done
  before=$(load); "$@" > "$OUT.tmp" 2>&1
  after=$(load)
  if [ ! -e "$LOCK" ] && awk -v a="${after% *}" 'BEGIN{exit !(a<25)}'; then
    { cat "$OUT.tmp"; echo "[quiet_run] attempt $attempt, CPU load before: $before %, after: $after %, lock absent at the end"; } > "$OUT"; rm -f "$OUT.tmp"; exit 0
  fi
  echo "attempt $attempt discarded (lock or load changed: before $before, after $after)" >> "$OUT.log"
done
exit 1
