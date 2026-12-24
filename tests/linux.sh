#!/bin/bash
# Runs the published Linux tests: tests/linux.sh FOLDER. Needs Xvfb and xclip.
# The clipboard tests get two X servers of their own, so your screen and clipboard are never touched.
set -u
out=$(mktemp -d); pids=()
trap 'kill "${pids[@]}" 2>/dev/null; rm -rf "$out"' EXIT
for n in 91 92; do Xvfb :$n -listen tcp -nolisten unix -ac -screen 0 800x600x24 -extension GLX >"$out/x$n" 2>&1 & pids+=($!); done
export FLY_TEST_DISPLAYS="127.0.0.1:91 127.0.0.1:92"
for i in $(seq 50); do xclip -display 127.0.0.1:92 -o -selection clipboard 2>&1 | grep -q "Can't open" || break; sleep .1; done
t="$1/Fly.Linux.Tests"; n=0; jobs=()
for group in "TransferTests.SendsA TransferTests.N TransferTests.SendsF TransferTests.C TransferTests.Rep" "TransferTests.Res TransferTests.Rec TransferTests.L" "InputTests GuardTests" "SecurityTests DiscoveryTests PolicyTests SystemTests" "UpdateTests" "ClipboardTests"; do
  "$t" $group >"$out/r$n" 2>&1 & jobs+=($!); n=$((n+1))
done
failed=0; for j in "${jobs[@]}"; do wait $j || failed=1; done
"$t" Speed1GB >"$out/r$n" 2>&1 || failed=1 # alone, or it would measure the others too
cat "$out"/r*; cat /tmp/FlyTests/speed.txt; echo
[ $failed = 0 ] || { head -5 "$out"/x9*; exit 1; }
