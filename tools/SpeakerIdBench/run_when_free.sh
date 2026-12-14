#!/bin/bash
# Runs a command line (a heavy job) only while the other agent's CPU lock file is absent: starts it when the lock is gone,
# kills it (by PID, only its own) when the lock appears, and restarts it when the lock is gone again. The jobs must be resumable.
#   run_when_free.sh <lockfile> <done-marker-file> -- <command ...>      (the command must create the done marker when finished)
LOCK="$1"; DONE="$2"; shift 3
pid=""
while [ ! -e "$DONE" ]; do
  if [ -e "$LOCK" ]; then
    if [ -n "$pid" ] && kill -0 "$pid" 2>/dev/null; then kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null; pid=""; echo "$(date +%T) lock present: stopped"; fi
  else
    if [ -z "$pid" ] || ! kill -0 "$pid" 2>/dev/null; then "$@" & pid=$!; echo "$(date +%T) lock absent: started pid $pid"; fi
  fi
  sleep 10
done
