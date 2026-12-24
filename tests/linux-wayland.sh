#!/bin/bash
# Tests mouse and keyboard sharing with GNOME on Wayland: tests/linux-wayland.sh FOLDER, where FOLDER has the published tests.
# Needs gnome-shell, xdg-desktop-portal, xdg-desktop-portal-gnome and libei1. GNOME runs without a screen, on a message bus
# and with settings of its own, so your desktop is never touched. The test clicks through the permission questions itself.
set -u
export FLY_TESTS=$(realpath "$1") H=$(mktemp -d)
trap 'rm -rf "$H"' EXIT
mkdir -m 700 "$H/run" "$H/home"
export HOME=$H/home XDG_RUNTIME_DIR=$H/run LIBGL_ALWAYS_SOFTWARE=1 XDG_CURRENT_DESKTOP=GNOME XDG_SESSION_TYPE=wayland GSETTINGS_BACKEND=memory GIO_USE_VFS=local
unset DISPLAY WAYLAND_DISPLAY DBUS_SESSION_BUS_ADDRESS XDG_CONFIG_HOME XDG_DATA_HOME XDG_CACHE_HOME
dbus-run-session -- bash -c '
own() { busctl --user call org.freedesktop.DBus / org.freedesktop.DBus NameHasOwner s $1 2>/dev/null | grep -q true; }
gnome-shell --unsafe-mode --headless --wayland-display=wayland-9 --virtual-monitor 1280x800 >"$H/shell" 2>&1 & pids=$!
for i in $(seq 60); do own org.gnome.Mutter.InputCapture && own org.gnome.Shell && break; sleep .3; done
export WAYLAND_DISPLAY=wayland-9
/usr/libexec/xdg-desktop-portal-gnome >"$H/portal-gnome" 2>&1 & pids="$pids $!"; sleep .7
/usr/libexec/xdg-desktop-portal >"$H/portal" 2>&1 & pids="$pids $!"; sleep 1.2
export DISPLAY=$(ls /tmp/.X11-unix 2>/dev/null | sed "s/X/:/" | tail -1) XAUTHORITY=$(ls $XDG_RUNTIME_DIR/.mutter-Xwaylandauth* 2>/dev/null | head -1) # for the ring
FLY_TEST_WAYLAND=$H "$FLY_TESTS/Fly.Linux.Tests" DesktopInputTests.Wayland; r=$?
[ $r = 0 ] || tail -n 5 "$H/shell" "$H/portal"
kill $pids; exit $r' 2> >(grep -v "^dbus-daemon" >&2)
