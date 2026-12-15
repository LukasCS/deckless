"""Checks Deckless on Windows against a real OBS: the parts Docker cannot run.

    python tools/windows_check.py --obs C:/path/to/obs-studio-portable [--dotnet C:/path/to/dotnet.exe]

--obs is an OBS Studio 28+ folder in portable mode (the Windows .zip from github.com/obsproject/obs-studio with an
empty portable_mode.txt next to bin/). The script writes that copy's config (three test scenes, a cut transition,
the WebSocket server on 127.0.0.1:4466 with a random password), so do not point it at an OBS you use.

1. Builds the solution on Windows in Release (warnings are errors) and runs the 40 xUnit tests.
2. Starts OBS minimised to the tray, then runs deckless-cli against it: list, current, switch, press, a scene OBS
   does not have (exit 1) and a wrong password (exit 3). Each result is read back from OBS by a separate
   obs-websocket client written here with the Python standard library.
3. Starts the tray app (Deckless.exe) with a config whose bindings are F22 (scene "Starting Soon"), F23 (previous)
   and F24 (next), presses those keys with SendInput, and reads the program scene back from OBS. F22 to F24 are on
   almost no keyboard, so a key that is not caught goes nowhere visible.
4. Stops OBS while the tray app runs, starts it again, and checks a hotkey works again without touching Deckless.

Puts a Deckless tray icon and an OBS tray icon on the screen while it runs; both are stopped at the end.
Exit code 1 when a check fails.
"""
import argparse
import base64
import ctypes
import hashlib
import json
import os
import pathlib
import re
import secrets
import socket
import statistics
import struct
import subprocess
import sys
import tempfile
import time

ROOT = pathlib.Path(__file__).resolve().parent.parent
sys.stdout.reconfigure(encoding="utf-8", errors="replace")
PORT = 4466
SCENES = ["Starting Soon", "Gameplay", "Be Right Back"]
VK = {"F22": 0x85, "F23": 0x86, "F24": 0x87}
results = []
RECORD = os.environ.get("RECORD_SHOTS")   # set by tools/record_run.py: pictures of OBS's program output for the replay page


def check(name, good, detail=""):
    results.append(bool(good))
    print(("ok   " if good else "FAIL ") + name, detail, flush=True)


# ---------- a small obs-websocket 5.x client (standard library only), independent of Deckless ----------
class Obs:
    def __init__(self, password, port=PORT, timeout=5.0):
        self.sock = socket.create_connection(("127.0.0.1", port), timeout=timeout)
        key = base64.b64encode(secrets.token_bytes(16)).decode()
        self.sock.sendall((f"GET / HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                           f"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n"
                           "Sec-WebSocket-Protocol: obswebsocket.json\r\n\r\n").encode())
        head = b""
        while b"\r\n\r\n" not in head:
            head += self.sock.recv(1)
        if b" 101 " not in head.split(b"\r\n")[0]:
            raise ConnectionError(head.decode(errors="replace"))
        hello = self.recv()["d"]
        identify = {"rpcVersion": 1, "eventSubscriptions": 4}  # 4 = Scenes events
        if "authentication" in hello:
            a = hello["authentication"]
            secret = base64.b64encode(hashlib.sha256((password + a["salt"]).encode()).digest()).decode()
            identify["authentication"] = base64.b64encode(hashlib.sha256((secret + a["challenge"]).encode()).digest()).decode()
        self.send({"op": 1, "d": identify})
        if self.recv()["op"] != 2:
            raise ConnectionError("not identified")
        self.n = 0

    def send(self, obj):
        data = json.dumps(obj).encode()
        mask = secrets.token_bytes(4)
        n = len(data)
        head = bytes([0x81]) + (bytes([0x80 | n]) if n < 126 else bytes([0x80 | 126]) + struct.pack(">H", n))
        self.sock.sendall(head + mask + bytes(b ^ mask[i % 4] for i, b in enumerate(data)))

    def _exact(self, n):
        buf = b""
        while len(buf) < n:
            part = self.sock.recv(n - len(buf))
            if not part:
                raise ConnectionError("closed")
            buf += part
        return buf

    def recv(self):
        while True:
            b0, b1 = self._exact(2)
            n = b1 & 0x7F
            if n == 126:
                n = struct.unpack(">H", self._exact(2))[0]
            elif n == 127:
                n = struct.unpack(">Q", self._exact(8))[0]
            data = self._exact(n)
            if b0 & 0x0F == 0x8:
                raise ConnectionError("closed by OBS")
            if b0 & 0x0F == 0x1:
                return json.loads(data)

    def request(self, kind, data=None):
        self.n += 1
        rid = str(self.n)
        self.send({"op": 6, "d": {"requestType": kind, "requestId": rid, "requestData": data or {}}})
        while True:
            msg = self.recv()
            if msg["op"] == 7 and msg["d"]["requestId"] == rid:
                return msg["d"]

    def scene(self):
        return self.request("GetCurrentProgramScene")["responseData"]["currentProgramSceneName"]

    def wait_scene_event(self, timeout):
        self.sock.settimeout(timeout)
        try:
            while True:
                msg = self.recv()
                if msg["op"] == 5 and msg["d"]["eventType"] == "CurrentProgramSceneChanged":
                    return msg["d"]["eventData"]["sceneName"]
        except socket.timeout:
            return None
        finally:
            self.sock.settimeout(5.0)

    def close(self):
        self.sock.close()


def wait_for_obs(password, seconds):
    end = time.time() + seconds
    while time.time() < end:
        try:
            return Obs(password)
        except (OSError, ConnectionError):
            time.sleep(0.5)
    return None


def picture(probe, name, note):
    """Only when recording: OBS's own picture of the scene on program (GetSourceScreenshot); nothing on the screen."""
    if not RECORD or probe is None:
        return
    scene = probe.scene()
    shot = probe.request("GetSourceScreenshot", {"sourceName": scene, "imageFormat": "png", "imageWidth": 960})
    data = (shot.get("responseData") or {}).get("imageData", "")
    if data:
        (pathlib.Path(RECORD) / f"{name}.png").write_bytes(base64.b64decode(data.split(",", 1)[1]))
        print(f"     picture: {note}; OBS's program scene is \"{scene}\"", flush=True)


def label_scenes(probe):
    """Only when recording: a text source with its name in each test scene, so OBS's pictures show which scene is live."""
    if not RECORD:
        return
    kinds = probe.request("GetInputKindList")["responseData"]["inputKinds"]
    text = sorted(k for k in kinds if k.startswith("text_gdiplus"))
    if not text:
        return
    background = {"Starting Soon": 0xFF5A3A1E, "Gameplay": 0xFF2E5A1E, "Be Right Back": 0xFF1E1E6E}  # OBS colours are ABGR
    color = sorted(k for k in kinds if k.startswith("color_source"))
    for s in SCENES:
        if color:
            probe.request("CreateInput", {"sceneName": s, "inputName": f"background {s}", "inputKind": color[-1], "sceneItemEnabled": True,
                                          "inputSettings": {"color": background[s], "width": 1280, "height": 720}})
        probe.request("CreateInput", {"sceneName": s, "inputName": f"label {s}", "inputKind": text[-1], "sceneItemEnabled": True,
                                      "inputSettings": {"text": f"Scene: {s}", "font": {"face": "Arial", "size": 96, "style": "Bold", "flags": 1}}})


# ---------- OBS portable config ----------
def write_obs_config(obs_dir, password):
    cfg = obs_dir / "config" / "obs-studio"
    (cfg / "basic" / "profiles" / "Deckless").mkdir(parents=True, exist_ok=True)
    (cfg / "basic" / "scenes").mkdir(parents=True, exist_ok=True)
    (cfg / "plugin_config" / "obs-websocket").mkdir(parents=True, exist_ok=True)
    general = ("[General]\nFirstRun=true\nEnableAutoUpdates=false\nWarnBeforeStartingStream=false\n"
               "WarnBeforeStoppingStream=false\nInfoIncrement=-1\n\n[BasicWindow]\nSysTrayEnabled=true\nSysTrayWhenStarted=true\n"
               "SysTrayMinimizeToTray=true\n\n[Basic]\nProfile=Deckless\nProfileDir=Deckless\n"
               "SceneCollection=Deckless Test\nSceneCollectionFile=Deckless_Test\n")
    for name in ("global.ini", "user.ini"):
        (cfg / name).write_text(general, encoding="utf-8")
    (cfg / "basic" / "profiles" / "Deckless" / "basic.ini").write_text(
        "[General]\nName=Deckless\n\n[Video]\nBaseCX=1280\nBaseCY=720\nOutputCX=1280\nOutputCY=720\nFPSCommon=30\n",
        encoding="utf-8")
    scene = {"id": "scene", "versioned_id": "scene", "settings": {"id_counter": 0, "custom_size": False, "items": []},
             "mixers": 0, "sync": 0, "flags": 0, "volume": 1.0, "balance": 0.5, "enabled": True, "muted": False,
             "hotkeys": {}, "private_settings": {}}
    collection = {"name": "Deckless Test", "current_scene": "Gameplay", "current_program_scene": "Gameplay",
                  "scene_order": [{"name": s} for s in SCENES], "sources": [dict(scene, name=s) for s in SCENES],
                  "groups": [], "transitions": [], "current_transition": "Cut", "transition_duration": 0,
                  "quick_transitions": [], "saved_projectors": [], "modules": {}}
    (cfg / "basic" / "scenes" / "Deckless_Test.json").write_text(json.dumps(collection, indent=1), encoding="utf-8")
    (cfg / "plugin_config" / "obs-websocket" / "config.json").write_text(json.dumps(
        {"alerts_enabled": False, "auth_required": True, "first_load": False, "server_enabled": True,
         "server_password": password, "server_port": PORT}), encoding="utf-8")


def start_obs(obs_dir):
    # OBS 33 leaves a file in .sentinel while it runs. If it finds one at start (the copy before was stopped hard),
    # it waits on a "start in Safe Mode?" question, also with --disable-shutdown-check. Only this copy's config is cleared.
    sentinel = obs_dir / "config" / "obs-studio" / ".sentinel"
    for leftover in sentinel.glob("*") if sentinel.is_dir() else []:
        leftover.unlink()
    exe = obs_dir / "bin" / "64bit" / "obs64.exe"
    return subprocess.Popen([str(exe), "--portable", "--minimize-to-tray", "--disable-updater", "--disable-shutdown-check",
                             "--disable-missing-files-check", "--profile", "Deckless", "--collection", "Deckless Test"],
                            cwd=exe.parent, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def stop(proc):
    """Stops a process this script started, with its child processes (OBS starts helper processes): first asks it to
    close, then ends it after 15 s."""
    if proc and proc.poll() is None:
        subprocess.run(["taskkill", "/T", "/PID", str(proc.pid)], capture_output=True, timeout=30)
        try:
            proc.wait(timeout=15)
        except subprocess.TimeoutExpired:
            subprocess.run(["taskkill", "/T", "/F", "/PID", str(proc.pid)], capture_output=True, timeout=30)
            proc.wait(timeout=20)


def press(key):
    user32 = ctypes.windll.user32
    user32.keybd_event(VK[key], 0, 0, 0)
    user32.keybd_event(VK[key], 0, 2, 0)  # KEYEVENTF_KEYUP


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--obs", required=True, type=pathlib.Path)
    ap.add_argument("--dotnet", default="dotnet")
    args = ap.parse_args()
    if not (args.obs / "portable_mode.txt").exists():
        sys.exit(f"{args.obs} is not an OBS folder in portable mode (portable_mode.txt is missing)")
    if any(f":{PORT} " in line and "LISTENING" in line for line in
           subprocess.run(["netstat", "-ano", "-p", "TCP"], capture_output=True, text=True).stdout.splitlines()):
        sys.exit(f"port {PORT} is taken")
    env = dict(os.environ, DOTNET_NOLOGO="1", DOTNET_CLI_TELEMETRY_OPTOUT="1")
    if args.dotnet != "dotnet":  # a per-user .NET (dotnet-install.ps1): the built .exe files find the runtime through DOTNET_ROOT
        env["DOTNET_ROOT"] = str(pathlib.Path(args.dotnet).resolve().parent)

    # 1. build and tests on Windows
    t = time.time()
    build = subprocess.run([args.dotnet, "build", str(ROOT / "Deckless.sln"), "-c", "Release", "-warnaserror", "-nologo", "-v", "q"],
                           capture_output=True, text=True, env=env, timeout=900)
    check("dotnet build -c Release, warnings as errors, on Windows", build.returncode == 0,
          f"{time.time() - t:.1f} s" if build.returncode == 0 else build.stdout[-800:])
    test = subprocess.run([args.dotnet, "test", str(ROOT / "Deckless.sln"), "-c", "Release", "--no-build", "-nologo"],
                          capture_output=True, text=True, env=env, timeout=900)
    summary = next((line.strip() for line in test.stdout.splitlines() if "Passed!" in line or "Failed!" in line), test.stdout[-300:])
    check("the 40 xUnit tests pass on Windows", test.returncode == 0 and re.search(r"Failed:\s*0,\s*Passed:\s*40\b", summary), summary)
    if build.returncode != 0:
        return 1
    cli = ROOT / "src" / "Deckless.Cli" / "bin" / "Release" / "net8.0" / "deckless-cli.exe"
    app = ROOT / "src" / "Deckless.App" / "bin" / "Release" / "net8.0-windows" / "Deckless.exe"

    password = secrets.token_urlsafe(18)
    write_obs_config(args.obs, password)
    work = pathlib.Path(tempfile.mkdtemp(prefix="deckless-win-"))
    config = work / "deckless.json"
    config.write_text(json.dumps({"obs": {"url": f"ws://127.0.0.1:{PORT}", "password": ""}, "bindings": [
        {"hotkey": "F22", "action": "scene", "scene": "Starting Soon"},
        {"hotkey": "F23", "action": "previous"},
        {"hotkey": "F24", "action": "next"}]}), encoding="utf-8")
    run_env = dict(env, DECKLESS_OBS_PASSWORD=password)
    obs_proc = tray = probe = None
    try:
        # 2. real OBS and deckless-cli
        t = time.time()
        obs_proc = start_obs(args.obs)
        probe = wait_for_obs(password, 60)
        check("OBS starts minimised to the tray and its WebSocket server accepts the password", probe is not None,
              f"OBS ready after {time.time() - t:.1f} s")
        if probe is None:
            return 1
        version = probe.request("GetVersion")["responseData"]
        print(f"     OBS {version['obsVersion']}, obs-websocket {version['obsWebSocketVersion']}")
        names = [s["sceneName"] for s in probe.request("GetSceneList")["responseData"]["scenes"]]
        check("OBS loaded the three test scenes", sorted(names) == sorted(SCENES), names)
        label_scenes(probe)
        picture(probe, "1-obs-start", "OBS started with the test scenes")

        def deckless(*cmd, password_env=run_env):
            return subprocess.run([str(cli), "--config", str(config), *cmd], capture_output=True, text=True,
                                  env=password_env, timeout=30)

        listed = deckless("list")
        lines = [line.rstrip() for line in listed.stdout.splitlines()]
        check("deckless-cli list shows OBS's scenes with * on the live one", listed.returncode == 0
              and sorted(line[2:] for line in lines) == sorted(SCENES) and "* Gameplay" in lines, " | ".join(lines))
        cur = deckless("current")
        check("deckless-cli current", cur.stdout.strip() == probe.scene() == "Gameplay", cur.stdout.strip())
        sw = deckless("switch", "Be Right Back")
        check("deckless-cli switch: OBS's program scene changes", sw.returncode == 0 and probe.scene() == "Be Right Back", probe.scene())
        picture(probe, "2-cli-switch", "after deckless-cli switch \"Be Right Back\"")
        pr = deckless("press", "F22")
        check("deckless-cli press F22 runs the scene binding", pr.returncode == 0 and probe.scene() == "Starting Soon", pr.stdout.strip())
        missing = deckless("switch", "No Such Scene")
        check("a scene OBS does not have: exit code 1 and OBS's message", missing.returncode == 1, missing.stderr.strip()[:120])
        wrong = deckless("list", password_env=dict(env, DECKLESS_OBS_PASSWORD="wrong-" + password))
        check("a wrong password: exit code 3", wrong.returncode == 3, wrong.stderr.strip()[:120])

        # 3. the tray app and real global hotkeys
        probe.request("SetCurrentProgramScene", {"sceneName": "Gameplay"})
        probe.wait_scene_event(1)
        tray = subprocess.Popen([str(app), "--config", str(config)], env=run_env)
        t = time.time()
        first = None
        while time.time() - t < 20 and first != "Starting Soon":
            press("F22")
            first = probe.wait_scene_event(0.5) or first
        check("tray app: F22, pressed while another program has focus, switches OBS to \"Starting Soon\"",
              first == "Starting Soon" and tray.poll() is None, f"worked {time.time() - t:.1f} s after the tray app started")
        picture(probe, "3-tray-f22", "after F22 was pressed with the tray app running")
        lat, seen = [], []
        for i in range(40):
            key, want = ("F24", "Gameplay") if i % 2 == 0 else ("F23", "Starting Soon")
            t0 = time.perf_counter()
            press(key)
            got = probe.wait_scene_event(3)
            lat.append((time.perf_counter() - t0) * 1000)
            seen.append(got == want)
        lat.sort()
        check("tray app: 40 presses of F24 (next) and F23 (previous) each land on the right scene",
              all(seen), f"{sum(seen)} of 40; key press to OBS's scene event p50 {statistics.median(lat):.1f} ms, "
              f"p95 {lat[int(len(lat) * 0.95) - 1]:.1f} ms, max {lat[-1]:.1f} ms")

        # 4. OBS goes away and comes back
        probe.close()
        probe = None
        stop(obs_proc)
        time.sleep(3)
        obs_proc = start_obs(args.obs)
        probe = wait_for_obs(password, 60)
        back = time.time()
        got = None
        if probe:
            if probe.scene() != "Gameplay":
                probe.request("SetCurrentProgramScene", {"sceneName": "Gameplay"})
                probe.wait_scene_event(1)
            while time.time() - back < 40 and got != "Starting Soon":
                press("F22")
                got = probe.wait_scene_event(0.5) or got
        check("OBS stopped and started again: the tray app reconnects by itself and F22 works again",
              got == "Starting Soon" and tray.poll() is None, f"{time.time() - back:.1f} s after OBS was back")
        picture(probe, "4-after-restart", "after OBS was stopped and started again, and F22 was pressed")
    finally:
        if probe:
            probe.close()
        stop(tray)
        stop(obs_proc)
    print(sum(results), "of", len(results))
    return 0 if all(results) else 1


if __name__ == "__main__":
    sys.exit(main())
