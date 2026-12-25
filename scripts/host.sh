#!/usr/bin/env bash
# Starts a tereditor host from the nightly build on macOS or Linux, or uninstalls it:
#   curl -fsSL https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.sh | bash
#   curl -fsSL https://raw.githubusercontent.com/CommanderTvis/tereditor/main/scripts/host.sh | bash -s -- uninstall
# Everything goes into ~/.tereditor/host-install. manifest.txt there lists each path, and the uninstall removes only those.
# Bash reads this file from a pipe while it runs, so it only defines functions until the last line. It must work in the
# bash 3.2 of macOS. Each rm target uses ${name:?}, so an empty value stops the script instead of widening the path.

marker='tereditor-host-install v1'
base=https://github.com/CommanderTvis/tereditor/releases/download/nightly

fail() {
  echo "$1" >&2
  exit 1
}

# Sets the release file for this system, and the program inside the install folder that runs the host.
detect() {
  system=$(uname -s)
  machine=$(uname -m)
  # A shell under Rosetta reports an Intel processor on an Apple silicon Mac.
  if [ "$system" = Darwin ] && [ "$(sysctl -n hw.optional.arm64 2>/dev/null)" = 1 ]; then machine=arm64; fi
  case "$system $machine" in
    'Darwin arm64') name=tereditor-nightly.dmg unpacked=tereditor.app launcher=tereditor.app/Contents/MacOS/tereditor ;;
    'Linux x86_64') name=tereditor-nightly-linux-x64.AppImage unpacked=squashfs-root launcher=squashfs-root/AppRun ;;
    'Linux aarch64' | 'Linux arm64') name=tereditor-nightly-linux-arm64.AppImage unpacked=squashfs-root launcher=squashfs-root/AppRun ;;
    Darwin*) fail 'There is no build for Intel Macs. You need an Apple silicon Mac.' ;;
    *) fail "There is no build for $system on $machine. Builds exist for macOS on arm64, and Linux on x64 and arm64." ;;
  esac
}

# The folder is ours when it is a real folder whose manifest starts with the marker.
is_ours() {
  [ -d "$dir" ] && [ ! -L "$dir" ] && [ "$(head -n 1 "$dir/manifest.txt" 2>/dev/null)" = "$marker" ]
}

# Sets pid to the recorded host if it still runs from the install folder. Another process may have taken the number since.
find_host() {
  pid=$(head -n 1 "$dir/host.pid" 2>/dev/null || true)
  case "$pid" in '' | *[!0-9]*) pid=; return 0 ;; esac
  command=$(ps -ww -p "$pid" -o command= 2>/dev/null || true)
  real=$(cd "$dir" && pwd -P)
  case "$command" in *"$dir"/* | *"$real"/*) ;; *) pid= ;; esac
}

sha256() {
  if command -v sha256sum >/dev/null 2>&1; then sha256sum "$1"; else shasum -a 256 "$1"; fi | cut -d' ' -f1
}

detach() {
  if [ -d "$dir/mnt" ] && command -v hdiutil >/dev/null 2>&1; then hdiutil detach -quiet "$dir/mnt" 2>/dev/null || true; fi
}

report_failure() {
  code=$?
  [ "$code" -eq 0 ] || echo "The host did not start. This step failed: $step. Run the uninstall command before you try again." >&2
  detach
}

install_host() {
  echo "Downloading $name to $dir"
  mkdir -p "$HOME/.tereditor"
  mkdir "$dir"
  step='writing manifest.txt'
  trap report_failure EXIT
  printf '%s\n' "$marker" "source=$base/$name" release=nightly "date=$(date -u +%Y-%m-%dT%H:%M:%SZ)" "state=$HOME/.tereditor/host" \
    "path=$dir/$name" "path=$dir/SHA256SUMS" "path=$dir/mnt" "path=$dir/$unpacked" "path=$dir/host.pid" >"$dir/manifest.txt"
  step="download of $name"
  curl -fsSL -o "$dir/$name" "$base/$name"
  step='download of SHA256SUMS'
  curl -fsSL -o "$dir/SHA256SUMS" "$base/SHA256SUMS"
  step="checksum check of $name"
  want=$(awk -v name="$name" '$2 == name { print $1 }' "$dir/SHA256SUMS")
  [ -n "$want" ] && [ "$(sha256 "$dir/$name")" = "$want" ] || fail 'The download does not match SHA256SUMS.'
  echo "sha256=$want" >>"$dir/manifest.txt"
  step="unpacking of $name"
  if [ "$system" = Darwin ]; then
    hdiutil attach -nobrowse -readonly -quiet -mountpoint "$dir/mnt" "$dir/$name"
    ditto "$dir/mnt/tereditor.app" "$dir/tereditor.app"
    hdiutil detach -quiet "$dir/mnt"
  else
    chmod +x "$dir/$name"
    (cd "$dir" && "./$name" --appimage-extract >/dev/null)
  fi
  # The last step: a folder that still holds the download is an unfinished install.
  rm -f -- "${dir:?}/${name:?}"
  trap - EXIT
}

start() {
  [ "$(id -u)" -ne 0 ] || fail 'Run this as a normal user, not as root.'
  detect
  if [ -e "$dir" ] || [ -L "$dir" ]; then
    is_ours || fail "$dir exists, but this script did not make it. Move it away and try again."
    if ! grep -q '^sha256=' "$dir/manifest.txt" || [ -e "$dir/$name" ] || [ ! -x "$dir/$launcher" ]; then
      fail "The install in $dir is not complete. Run the uninstall command, then try again."
    fi
    find_host
    [ -z "$pid" ] || fail "The host already runs (process $pid). Press Enter in its terminal for a new pairing code."
    echo 'Starting the installed host. To get a newer nightly, uninstall it and run this again.'
  else
    install_host
  fi
  # Standard input may be this script, so the host reads the terminal, or nothing when there is none.
  input=/dev/null
  if (exec </dev/tty) 2>/dev/null; then input=/dev/tty; fi
  code=0
  TEREDITOR_ROOT="$PWD" sh -c 'echo $$ >"$0"; exec "$@"' "$dir/host.pid" "$dir/$launcher" --host-only <"$input" || code=$?
  [ "$code" -eq 0 ] || [ "$code" -eq 130 ] || echo "The host stopped with exit code $code." >&2
  exit "$code"
}

uninstall() {
  if [ ! -e "$dir" ] && [ ! -L "$dir" ]; then
    echo "Nothing to uninstall: $dir does not exist."
    exit 0
  fi
  is_ours || fail "Refusing: $dir has no tereditor manifest marker. Nothing was removed."
  find_host
  if [ -n "$pid" ]; then
    pkill -P "$pid" 2>/dev/null || true
    kill "$pid" 2>/dev/null || true
    echo "Stopped the host (process $pid)."
  fi
  detach
  state=$(sed -n 's/^state=//p' "$dir/manifest.txt" | head -n 1)
  while IFS= read -r line; do
    case "$line" in path=*) ;; *) continue ;; esac
    path=${line#path=}
    case "$path" in
      *..*) echo "Skipped $path (not a plain path)." ;;
      "$dir"/?*) if [ -e "$path" ] || [ -L "$path" ]; then rm -rf -- "${path:?}" && echo "Removed $path"; fi ;;
      *) echo "Skipped $path (outside the install folder)." ;;
    esac
  done <"$dir/manifest.txt"
  rm -f -- "${dir:?}/manifest.txt"
  if rmdir "$dir" 2>/dev/null; then echo "Removed $dir"; else echo "Left $dir: it holds files this install did not record."; fi
  case "$state" in
    *..*) echo "Kept '$state' (not a plain path)."; exit 0 ;;
    "$HOME"/.tereditor/?*) [ -e "$state" ] || exit 0 ;;
    *) echo "Kept '$state' (not under ~/.tereditor)."; exit 0 ;;
  esac
  if ! (exec </dev/tty) 2>/dev/null; then
    echo "Kept $state: there is no terminal to ask in."
    exit 0
  fi
  echo "$state holds the host's settings, projects list and workspaces, with any uncommitted work in them."
  printf 'Delete it too? [y/N] '
  answer=
  IFS= read -r answer </dev/tty || answer=
  case "$answer" in
    [yY] | [yY][eE][sS]) rm -rf -- "${state:?}" && echo "Deleted $state" ;;
    *) echo "Kept $state" ;;
  esac
}

main() {
  set -eu
  [ -n "${HOME:-}" ] && [ "$HOME" != / ] || fail 'HOME is not set.'
  dir="$HOME/.tereditor/host-install"
  case "${1:-start}" in
    start) start ;;
    uninstall) uninstall ;;
    *) fail "Unknown command: $1. Use no argument to start the host, or uninstall." ;;
  esac
}

# The braces keep a download that was cut inside this line from running anything.
{ main "$@" </dev/null; }
