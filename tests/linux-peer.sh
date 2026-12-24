#!/bin/bash
# The Linux half of the Windows-with-Linux test: tests/linux-peer.sh PROGRAM. Start it, then on Windows run
#   FLY_LINUX_PEER=<address of the Linux computer>:41603 dotnet test --filter Category=Linux
# It runs the real program on a virtual screen with a home folder of its own and plays the user: confirms the code,
# pastes what arrived, and copies a folder and a text back. Needs Xvfb, openbox, xdotool, xclip and dbus.
set -u
W=$(mktemp -d); pids=(); mkdir -p $W/.config/Fly $W/run; chmod 700 $W/run
trap 'kill "${pids[@]}" 2>/dev/null; sleep .3; rm -rf "$W"' EXIT
export HOME=$W XDG_RUNTIME_DIR=$W/run DISPLAY=127.0.0.1:95; unset WAYLAND_DISPLAY
echo "{\"receive_folder\":\"$W/Fly\",\"transfer_port\":41603,\"discovery_port\":41526,\"auto_update\":false,\"share_input\":true}" > $W/.config/Fly/config.json
Xvfb :95 -listen tcp -nolisten unix -ac -screen 0 900x700x24 -extension GLX >/dev/null 2>&1 & pids+=($!)
until xdotool getmouselocation >/dev/null 2>&1; do sleep .1; done
openbox --sm-disable >/dev/null 2>&1 & pids+=($!)
dbus-run-session -- bash -c "dbus-monitor --session \"interface='org.freedesktop.Notifications'\" >$W/bus 2>&1 & exec $1" >$W/log 2>&1 & pids+=($!)
fail() { echo "FAILED: $* (panel height now: $(height))"; grep -E "member=|string" $W/bus | tail -5; grep -v dbus-daemon $W/log | head -20; exit 1; }
wait_for() { for i in $(seq 1500); do eval "$2" >/dev/null 2>&1 && return; sleep .02; done; fail "$1"; }
height() { xdotool search --onlyvisible --name '^Fly$' getwindowgeometry | sed -n 's/.*Geometry: [0-9]*x//p'; }
click() { xdotool mousemove $((552 + $1)) $((8 + $2)) click 1; }

wait_for "panel" '[ -n "$(height)" ]'; echo "waiting for Windows on port 41603"
wait_for "pairing code" '[ "$(height)" = 160 ]'; click 90 125
wait_for "paired" 'grep -q machine_name $W/.config/Fly/peers.json'; wait_for "home page" '[ "$(height)" != 160 ]'; sleep .3; click 315 26
wait_for "closed panel" '[ -z "$(height)" ]'
wait_for "files" 'ls "$W/Fly/ünï 文件 100% #1.txt"'
[ $(stat -c %s $W/Fly/big.bin) = 50000000 ] || fail "size"
wait_for "notification" 'grep -q "Received from A" $W/bus'
wait_for "clipboard" 'xclip -selection clipboard -o -t text/uri-list | grep -q "%231.txt"'
f=$(xclip -selection clipboard -o -t text/uri-list | tr -d '\r'); f=$(python3 -c 'import sys,urllib.parse as u; print(u.unquote(sys.argv[1][7:]))' "$f")
cmp "$f" "$W/Fly/ünï 文件 100% #1.txt" || fail "pasted content"
echo "files, notification and paste are right on Linux"

mkdir -p "$W/my docs"; cd "$W/my docs"; echo x > "12:30 notes.txt"; echo x > NUL; echo x > A.txt; printf lower > a.txt
printf 'copy\nfile://%s/my%%20docs' "$W" | xclip -selection clipboard -i -t x-special/gnome-copied-files
wait_for "Fly took the copy over" 'xclip -selection clipboard -o -t Fly.Origin'
wait_for "text from Windows" '[ "$(xclip -selection clipboard -o -t UTF8_STRING)" = "$(printf "ünï 文件\nfrom Windows")" ]'
[ "$(xclip -selection clipboard -o -t text/html)" = "<b>ünï</b>" ] || fail "HTML"
printf 'from Linux\n文件' | xclip -selection clipboard -i -t UTF8_STRING; echo "text is right on Linux"
wait_for "mouse from Windows" 'xdotool getmouselocation | grep -q "x:246 "'; echo "the mouse from Windows is right on Linux"
sleep 3
cpu() { awk '{print $14+$15}' /proc/$(pgrep -fx "$1")/stat; }
c=$(cpu "$1"); sleep 10; echo "idle: $(( ($(cpu "$1") - c) * 10 )) ms of CPU in 10 s, $(( $(ps -o rss= -p $(pgrep -fx "$1")) / 1024 )) MB"
