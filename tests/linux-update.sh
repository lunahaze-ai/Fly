#!/bin/bash
# A published Fly updates itself from a local list of releases: tests/linux-update.sh PROGRAM NEWER_PROGRAM
# Needs Xvfb, xclip and python3. Uses a home folder of its own.
set -u
W=$(mktemp -d); pids=(); mkdir -p $W/run $W/app $W/web $W/.config/Fly-upd; chmod 700 $W/run
trap 'kill "${pids[@]}" 2>/dev/null; pkill -f "^$W/app/Fly" ; sleep .3; rm -rf "$W"' EXIT
export HOME=$W XDG_RUNTIME_DIR=$W/run DISPLAY=127.0.0.1:96; unset WAYLAND_DISPLAY DBUS_SESSION_BUS_ADDRESS
fail() { echo "FAILED: $*"; cat $W/log; exit 1; }
cp "$1" $W/app/Fly; cp "$2" $W/web/Fly-linux-x64; chmod +x $W/app/Fly
port=$((RANDOM % 20000 + 30000))
chmod +x $W/web/Fly-linux-x64; new=$($W/web/Fly-linux-x64 --version)
echo "[{\"tag_name\":\"v${new#Fly }\",\"draft\":false,\"assets\":[{\"name\":\"Fly-linux-x64\",\"size\":$(stat -c %s "$2"),\"digest\":\"sha256:$(sha256sum "$2" | cut -d' ' -f1)\",\"browser_download_url\":\"http://127.0.0.1:$port/Fly-linux-x64\"}]}]" > $W/web/releases
echo "{\"receive_folder\":\"$W/Fly\",\"transfer_port\":$((port+1)),\"discovery_port\":$((port+2)),\"clipboard_auto_limit_mb\":250}" > $W/.config/Fly-upd/config.json
(cd $W/web && exec python3 -m http.server $port --bind 127.0.0.1 >/dev/null 2>&1) & pids+=($!)
Xvfb :96 -listen tcp -nolisten unix -ac -screen 0 800x600x24 -extension GLX >/dev/null 2>&1 & pids+=($!)
sleep 1
echo hi > $W/doc.txt; printf 'file://%s\r\n' $W/doc.txt | xclip -selection clipboard -i -t text/uri-list
s=$(date +%s%N); $W/app/Fly --profile upd --background --update-from http://127.0.0.1:$port/releases >$W/log 2>&1 & old=$!
echo "from $($W/app/Fly --version)"
for i in $(seq 60); do [ -e $W/run/fly-upd.sock ] && break; sleep .05; done; echo "started in $(( ($(date +%s%N)-s)/1000000 )) ms"
sleep .5; printf 'copy\nfile://%s' $W/doc.txt | xclip -selection clipboard -i -t x-special/gnome-copied-files; sleep .5
pkill -f "xclip -selection clipboard -i" # the program that copied closes: Fly keeps the files available
s=$(date +%s%N); for i in $(seq 60); do xclip -selection clipboard -o -t text/uri-list 2>/dev/null | grep -q doc.txt && break; sleep .05; done
[ $i -lt 60 ] || fail "the copy was lost when its program closed"
echo "copy kept after its program closed: $(( ($(date +%s%N)-s)/1000000 )) ms, still the old version: $(kill -0 $old 2>/dev/null && echo yes || echo no)"
for i in $(seq 300); do kill -0 $old 2>/dev/null || break; sleep .1; done; kill -0 $old 2>/dev/null && fail "no update after 30 s"
for i in $(seq 100); do pgrep -f "^$W/app/Fly.*--profile upd" >/dev/null && [ -e $W/run/fly-upd.sock ] && break; sleep .05; done
echo "now $($W/app/Fly --version), same file: $(cmp -s "$2" $W/app/Fly && echo yes || echo no), running: $(pgrep -cf "^$W/app/Fly.*--profile upd")"
for i in $(seq 50); do xclip -selection clipboard -o -t text/uri-list 2>/dev/null | grep -q doc.txt && break; sleep .1; done
xclip -selection clipboard -o -t text/uri-list | grep -q doc.txt && echo "copied file can still be pasted" || fail "the copy was lost in the update"
grep -q '"clipboard_auto_limit_mb": 250' $W/.config/Fly-upd/config.json && echo "settings kept" || fail "settings"
sleep 3; echo "files: $(ls $W/app | tr '\n' ' '), unpacked versions: $(ls $W/.net/Fly | wc -l)"
$W/app/Fly --profile upd --background; echo "a second copy leaves by itself: $?"
