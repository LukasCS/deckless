#!/usr/bin/env bash
# Builds and checks Deckless without a screen and without OBS.
# Steps: build (warnings are errors), format check, unit and integration tests, an independent
# check of the password hash, then the command-line tool against a separately started fake OBS.
# Usage: scripts/check.sh            (set BENCH=1 to also run the timing run)
set -euo pipefail
cd "$(dirname "$0")/.."
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
PORT="${PORT:-4466}"
step() { printf '\n== %s\n' "$*"; }

step "build (Release, warnings are errors; the tray app is compiled for Windows)"
dotnet build Deckless.sln -c Release -nologo -v quiet

step "format"
dotnet format Deckless.sln --verify-no-changes --no-restore
echo "format ok"

step "tests"
dotnet test tests/Deckless.Tests -c Release --no-build -nologo -v quiet

step "password hash, recomputed with Python's hashlib"
expected=$(python3 -I -c '
import base64, hashlib
pw, salt, ch = "supersecretpassword", "lM1GncleQOaCu9lT1yeUZhFYnqhsLLP1G5lAGo3ixaI=", "+IxH4CnCiqpX1rM9scsNynZzbOe4KhDeYcTNS3PDaeY="
s = base64.b64encode(hashlib.sha256((pw + salt).encode()).digest()).decode()
print(base64.b64encode(hashlib.sha256((s + ch).encode()).digest()).decode())')
grep -qF "\"$expected\"" tests/Deckless.Tests/ObsAuthTests.cs
echo "hash ok: $expected"

step "command-line tool against a fake OBS process on port $PORT"
tmp=$(mktemp -d)
log="$tmp/fakeobs.log"
dotnet tools/FakeObs/bin/Release/net8.0/FakeObs.dll --port "$PORT" --password "s3cret pw" \
  --scenes "Starting Soon,Gameplay,Be Right Back,Ending" >"$log" 2>&1 &
fake=$!
trap 'kill $fake 2>/dev/null || true; rm -rf "$tmp"' EXIT
for _ in $(seq 1 100); do grep -q listening "$log" && break; sleep 0.1; done
grep -q listening "$log"

cfg="$tmp/deckless.json"
cat >"$cfg" <<JSON
{
  "obs": { "url": "ws://127.0.0.1:$PORT", "password": "s3cret pw" },
  "bindings": [
    { "hotkey": "Ctrl+Alt+1", "action": "scene", "scene": "Starting Soon" },
    { "hotkey": "Ctrl+Alt+2", "action": "scene", "scene": "Gameplay" },
    { "hotkey": "Ctrl+Alt+9", "action": "scene", "scene": "Intermission" },
    { "hotkey": "Ctrl+Alt+Right", "action": "next" }
  ]
}
JSON
cli() { dotnet src/Deckless.Cli/bin/Release/net8.0/deckless-cli.dll --config "$cfg" "$@"; }
pass=0
expect() { # expect <exit code> <text the output must contain> -- <cli args...>
  local want="$1" text="$2"; shift 3
  set +e; out=$(cli "$@" 2>&1); code=$?; set -e
  if [[ "$code" != "$want" || "$out" != *"$text"* ]]; then
    echo "FAIL: cli $* -> exit $code, output: $out"; exit 1
  fi
  pass=$((pass + 1)); echo "ok   cli $* -> exit $code"
}
expect 0 "Ctrl+Alt+Right" -- check-config
expect 0 "* Starting Soon" -- list
expect 0 'points at "Intermission"' -- list
expect 0 "program scene: Gameplay" -- switch Gameplay
expect 0 "Gameplay" -- current
expect 0 "-> program scene: Starting Soon" -- press "alt+ctrl+1"
expect 0 "-> program scene: Gameplay" -- press "Ctrl+Alt+Right"
expect 1 "code 600" -- press "Ctrl+Alt+9"
expect 2 "no binding uses Ctrl+Alt+5" -- press "Ctrl+Alt+5"
DECKLESS_OBS_PASSWORD=wrong expect 3 "refused the password" -- current
expect 1 "code 600" -- switch "Not A Scene"
grep -q "program scene: Gameplay" "$log"

bad="$tmp/bad.json"
printf '{ "obs": { "url": "http://x" }, "bindings": [ { "hotkey": "Q", "action": "scene", "scene": "A" } ] }' >"$bad"
set +e; out=$(dotnet src/Deckless.Cli/bin/Release/net8.0/deckless-cli.dll --config "$bad" check-config 2>&1); code=$?; set -e
[[ $code == 2 && "$out" == *"ws://"* && "$out" == *"needs at least one modifier"* ]] || { echo "FAIL: bad config -> $code $out"; exit 1; }
pass=$((pass + 1)); echo "ok   cli check-config on a broken file -> exit 2"
echo "command-line checks: $pass ok"

if [[ "${BENCH:-0}" == 1 ]]; then
  step "timing run"
  dotnet run -c Release --project bench/Deckless.Bench --no-build -- 2000
fi

echo
echo "CHECK PASSED"
