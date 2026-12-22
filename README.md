# Deckless

Deckless is a Windows tray app that switches OBS scenes with global hotkeys, so a streamer can change
scenes from inside a game without a Stream Deck. It talks to OBS through OBS's built-in WebSocket
server (obs-websocket 5.x, included in OBS 28 and later).

- **Hotkeys work everywhere:** they are registered with Windows' `RegisterHotKey`, so they fire while a game has focus.
- **Three kinds of binding:** go to a named scene, go back to the previous scene, or go to the next scene in OBS's list.
- **Password support:** the obs-websocket authentication handshake is implemented and tested.
- **Stays connected:** when OBS closes or restarts, Deckless reconnects on its own (1 s, then doubling up to 30 s). A wrong password stops the retries and says so.
- **Tray menu:** connection status, a scene list to click, the active hotkeys, open or reload the config.
- **`deckless-cli`:** the same OBS and config code as a terminal tool that runs on Windows, macOS and Linux.

**See it: https://lukascs.github.io/deckless/** (a recording of a real run on 2026-12-15 on Windows 11 with a real OBS 33:
the build, the tests, deckless-cli and the tray app's hotkeys, played back step by step with OBS's own pictures of
the live scene. A tray app and OBS cannot run in a browser tab; run it yourself with "Build and run" below.)

## Config

The tray app makes `%APPDATA%\Deckless\deckless.json` on first start. Edit it and choose **Reload config**.

```json
{
  "obs": { "url": "ws://127.0.0.1:4455", "password": "" },
  "bindings": [
    { "hotkey": "Ctrl+Alt+1", "action": "scene", "scene": "Starting Soon" },
    { "hotkey": "Ctrl+Alt+2", "action": "scene", "scene": "Gameplay" },
    { "hotkey": "Ctrl+Alt+Left", "action": "previous" },
    { "hotkey": "Ctrl+Alt+Right", "action": "next" }
  ]
}
```

- **Hotkeys:** Ctrl, Alt, Shift and Win plus a letter, digit, F1 to F24, NumPad0 to NumPad9, arrows, Home, End, PageUp, PageDown, Insert, Delete, Space. F13 to F24 and Pause may be used without a modifier.
- **Password:** the `DECKLESS_OBS_PASSWORD` environment variable is used instead of the file when it is set.
- **Checks:** duplicate hotkeys, unknown keys, a scene binding without a scene, and a non-`ws://` address are reported. Bindings that point at scenes OBS does not have are reported once Deckless connects. A hotkey that another program already registered is reported instead of being silently ignored.

In OBS: **Tools > WebSocket Server Settings**, tick **Enable WebSocket server**, and copy the port and password.

## Build and run

Needs the .NET 8 SDK.

```
dotnet build Deckless.sln -c Release
src\Deckless.App\bin\Release\net8.0-windows\Deckless.exe
```

```
deckless-cli list                  # scenes, * marks the live one
deckless-cli switch "Gameplay"
deckless-cli press "Ctrl+Alt+2"    # runs a binding from the config, as if the hotkey was pressed
deckless-cli check-config
```

## How it is tested

The checks that run anywhere use no real OBS. `tools/FakeObs` is a stand-in OBS server written from the obs-websocket 5.x
protocol document. It sends Hello with a salt and challenge, checks the Identify password hash, closes
with code 4009 on a wrong password, answers GetSceneList, GetCurrentProgramScene and
SetCurrentProgramScene (with error 600 for an unknown scene), and sends CurrentProgramSceneChanged
events. It can also drop all clients, delay answers, or stop answering.

`scripts/check.sh` runs without a screen:

1. Builds the whole solution in Release with warnings as errors. On Linux the tray app is compiled against the Windows Forms reference pack; it cannot run there.
2. Checks formatting with `dotnet format --verify-no-changes`.
3. Runs 40 xUnit tests: hotkey parsing, config checks, the password hash, the client against the fake server (right and wrong password, scene switch, events from OBS, error 600, timeouts, 100 requests in flight at once, a dropped connection), reconnecting, and the three binding types.
4. Recomputes the password hash with Python's `hashlib` and compares it with the value in the tests.
5. Starts the fake OBS as its own process and runs 12 `deckless-cli` checks against it, including exit code 3 for a wrong password and exit code 1 for a missing scene.

The tray app, `RegisterHotKey` and a real OBS were tested later on a Windows laptop, see "On Windows with a
real OBS" below.

### On Windows with a real OBS

`python tools/windows_check.py --obs <portable OBS folder> [--dotnet <dotnet.exe>]` (2026-12-11, Windows 11,
.NET SDK 8.0.428, OBS Studio 33.0.3 with obs-websocket 5.7.6, portable mode so the test config stays in that
folder). The script writes a test scene collection (Starting Soon, Gameplay, Be Right Back, cut transition)
and a WebSocket password, starts OBS minimised to the tray, and reads every result back from OBS with its own
small obs-websocket client, which shares no code with Deckless. 13 of 13:

| What | Result |
| --- | --- |
| Release build with warnings as errors, and the 40 tests, on Windows | pass |
| `deckless-cli` against the real OBS: `list`, `current`, `switch`, `press F22` | OBS's program scene is the one asked for |
| A scene OBS does not have | exit code 1, OBS's own error 600 |
| A wrong password | exit code 3 |
| Tray app: F22 (bound to "Starting Soon"), sent with `SendInput` while another window has focus | OBS switches, 1.6 s after the tray app started (connect included) |
| Tray app: 40 presses alternating F24 (next) and F23 (previous) | 40 of 40 on the right scene; key press to OBS's scene event p50 33.3 ms, p95 34.0 ms |
| OBS closed and started again while the tray app runs | the tray app reconnects by itself; F22 works 0.3 s after OBS is back |

The 33 ms is OBS, not Deckless: the test profile renders at 30 frames per second, and OBS changes the
program scene on the next frame (one frame is 33.3 ms). Against the fake server the same path takes about
0.12 ms.

Two things in the test setup, not in Deckless, needed fixing on the way. With the .NET SDK installed for
one user only (`dotnet-install.ps1`), the built `.exe` files cannot find the runtime unless `DOTNET_ROOT`
points at it; the script now sets it. And OBS 33 asks "start in Safe Mode?" after it was stopped hard, even
with `--disable-shutdown-check`; the script now closes OBS normally and clears that copy's `.sentinel`
folder before starting it.

## Measured

`BENCH=1 scripts/check.sh` or `dotnet run -c Release --project bench/Deckless.Bench`. Three runs on a
4-vCPU Linux VM (Xeon 2.10 GHz), .NET 8.0.34, client and fake OBS in one process over 127.0.0.1, with a
password. Full output is in `bench-results/2026-12-11.txt`.

| What | Runs | p50 | p95 | p99 |
| --- | --- | --- | --- | --- |
| SetCurrentProgramScene, request to answer | 3 × 2,000 | 0.18 to 0.22 ms | 0.30 to 0.40 ms | 0.45 to 0.64 ms |
| Hotkey binding handled until OBS confirms | 3 × 2,000 | 0.20 to 0.21 ms | 0.33 to 0.35 ms | 0.44 to 0.51 ms |
| "Next scene" binding (2 reads and 1 switch) | 3 × 500 | 0.57 to 0.61 ms | 0.82 to 0.90 ms | 0.97 to 1.59 ms |
| Scene changed in OBS until the event arrives | 3 × 2,000 | 0.053 to 0.058 ms | 0.078 to 0.092 ms | 0.121 to 0.142 ms |
| Connect and identify | 3 × 50 | 0.99 to 1.13 ms | 1.68 to 2.01 ms | 82 to 94 ms (with 50 runs this is the single slowest connection) |
| OBS drops the connection until reconnected | 3 × 5 | 1,004 to 1,005 ms | | max 1,007 ms |

One run on a Windows laptop (Intel Core Ultra 9 275HX) on 2026-12-11, in Docker limited to 4 CPUs, .NET 8.0.34
(`python tools/see_it_run.py --bench`, `bench-results/2026-12-11-laptop.txt`): scene switch p50 0.124 ms, p99
0.337 ms; hotkey binding until OBS confirms p50 0.123 ms; "next scene" p50 0.323 ms; event p50 0.035 ms; connect
p50 0.494 ms; reconnect 1,005 to 1,009 ms. The same run passed the 40 tests and the 12 command-line checks.

The reconnect time is the 1 s first retry delay plus about 5 ms. These numbers are for the fake server; a
real OBS also has to render the scene change.

## Layout

```
src/Deckless.Core    OBS client, reconnecting connection, hotkey parser, config, dispatcher
src/Deckless.App     Windows tray app (WinForms, RegisterHotKey)
src/Deckless.Cli     deckless-cli
tools/FakeObs        fake obs-websocket 5.x server
tools/windows_check.py  the Windows check against a real OBS
tests/Deckless.Tests xUnit tests
bench/Deckless.Bench timing run
```

## License

MIT

## Screenshots

![The replay page](docs/replay.png)

![Recorded run, step 1](docs/recording/shot-01.png)

![Recorded run, step 2](docs/recording/shot-02.png)

![Recorded run, step 3](docs/recording/shot-03.png)
