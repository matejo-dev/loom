#!/bin/bash
# Checks loom's Linux package as a new user would meet it. Runs INSIDE a clean container with no .NET and no network:
#
#   docker run --rm --init --network none -v "$PWD/out:/packages:ro" -v "$PWD/scripts:/scripts:ro" ubuntu:24.04 \
#       bash /scripts/verify-linux.sh <version>
#
# Installs it with loom setup, as docs/install.md says, starts it from another folder, and asks it for the panel and for a
# reading.
set -euo pipefail

version=${1:?usage: verify-linux.sh <version>}
package=loom-$version-linux-x64.tar.gz
port=47821

fail() {
    echo "FAILED: $1" >&2
    [ -f /tmp/loom.out ] && cat /tmp/loom.out >&2
    exit 1
}

# status <path> [header]: the status of a GET, with no program the image does not have.
status() {
    exec 3<> "/dev/tcp/127.0.0.1/$port"
    printf 'GET %s HTTP/1.1\r\nHost: 127.0.0.1:%s\r\nConnection: close\r\n%s\r\n' "$1" "$port" "${2:+$2$'\r\n'}" >&3
    head -n 1 <&3 | cut -d ' ' -f 2
    exec 3>&-
}

[ -z "$(command -v dotnet)" ] || fail "this machine has .NET: the check needs one without"

(cd /packages && grep -F "  $package" SHA256SUMS | sha256sum -c -) || fail "the checksum does not match"

HOME=$(mktemp -d)
export HOME
export PATH=$HOME/.local/bin:$PATH
mkdir -p "$HOME/.local/lib"
tar -xzf "/packages/$package" -C "$HOME/.local/lib"

# Set up as docs/install.md says. The image has no systemd, no Claude Code and no browser: those steps say so and are
# skipped, which is not a failure.
setup=$("$HOME/.local/lib/loom/Loom.Host" setup --name "Dario Conti" --provider ClaudeSubscription < /dev/null 2>&1) ||
    fail "loom setup failed: $setup"
echo "$setup"
[ "$(readlink "$HOME/.local/bin/loom")" = "$HOME/.local/lib/loom/Loom.Host" ] || fail "setup did not link ~/.local/bin/loom to the program"
[ -s "$HOME/.config/systemd/user/loom.service" ] || fail "setup did not install the service's unit"
[ -s "$HOME/.local/share/applications/loom.desktop" ] || fail "setup did not put loom among the applications"
grep -qF 'Settings: saved your name (Dario Conti)' <<< "$setup" || fail "setup did not say it saved the name"
grep -qF 'Claude Code: skipped' <<< "$setup" || fail "setup did not say it skipped Claude Code"
grep -qF 'Start: skipped' <<< "$setup" || fail "setup did not say it skipped the start"
again=$(loom setup < /dev/null 2>&1) || fail "loom setup run again failed: $again"
grep -qF 'Settings: set already' <<< "$again" || fail "setup run again did not leave the settings: $again"
# Run again, setup keeps the start at login as it finds it: it only gives the installed unit this package's program.
grep -qF "the service's unit is updated" <<< "$again" || fail "setup run again did not keep the start at login: $again"
echo "ok: loom setup installs, and run again changes nothing"

# The daemon with a provider that calls nothing and no source read: LOOM_ variables, which win over the settings.
export LOOM_Extraction__Provider=File LOOM_Sources__ClaudeCode__Enabled=false LOOM_Sources__Codex__Enabled=false \
    LOOM_Calendar__ReadEveryMinutes=0 LOOM_Chats__ReadEveryMinutes=0

elsewhere=$(mktemp -d)
cd "$elsewhere"
loom > /tmp/loom.out 2>&1 &
daemon=$!
for _ in $(seq 60); do
    grep -q 'loom started' /tmp/loom.out && break
    kill -0 "$daemon" 2> /dev/null || fail "the daemon stopped as it started"
    sleep 1
done
grep -qF "loom started: version $version," /tmp/loom.out || fail "the daemon did not say it started as version $version"
echo "ok: started from another folder as version $version"

token=$(sed -nE 's/.*"LocalApiToken": *"([^"]+)".*/\1/p' "$HOME/.config/loom/secrets.json")
[ -n "$token" ] || fail "no local API token was written"
[ "$(stat -c %a "$HOME/.config/loom/secrets.json")" = 600 ] || fail "secrets.json can be read by others"
[ "$(status /)" = 200 ] || fail "the panel's page answered $(status /), not 200"
[ "$(status /tray/panel)" = 401 ] || fail "loom answered $(status /tray/panel) without the token, not 401"
[ "$(status /tray/panel "Authorization: Bearer $token")" = 200 ] || fail "loom did not answer with the token"
echo "ok: the panel's page is served, and loom answers with the token only"

reading=$(loom add --preview "buy milk tomorrow at 10") || fail "loom add --preview failed"
[ -n "$reading" ] || fail "loom add --preview printed nothing"
echo "ok: loom add --preview reads: $reading"

kill "$daemon"
wait "$daemon" || fail "the daemon did not stop cleanly"
[ -s "$HOME/.local/share/loom/loom.db" ] || fail "the database is not in ~/.local/share/loom"
[ -z "$(ls -A "$elsewhere")" ] || fail "the daemon wrote in the folder it was started from"
echo "ok: data in the home folder only, and a clean stop"
echo "VERIFIED: $package"
