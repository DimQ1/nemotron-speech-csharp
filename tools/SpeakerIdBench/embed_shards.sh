#!/bin/bash
# embed_big.py in N shards (1 ORT thread each); stops its children on SIGTERM; writes <emb-dir>/DONE when every shard finished.
#   embed_shards.sh <model> <emb-dir> [shards=4]
MODEL="$1"; OUT="$2"; N="${3:-4}"; HERE="$(cd "$(dirname "$0")" && pwd)"; pids=()
trap 'kill "${pids[@]}" 2>/dev/null; exit 143' TERM
for s in $(seq 0 $((N-1))); do
  OMP_NUM_THREADS=1 PYTHONIOENCODING=utf8 python -I "$HERE/embed_big.py" --model "$MODEL" --shards "$N" --shard "$s" --emb-dir "$OUT" >> "$OUT/../../logs/emb_${MODEL}_$s.log" 2>&1 &
  pids+=($!)
done
ok=1; for p in "${pids[@]}"; do wait "$p" || ok=0; done
[ $ok = 1 ] && touch "$OUT/DONE"
