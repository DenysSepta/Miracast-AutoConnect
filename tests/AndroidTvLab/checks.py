"""Headless end-to-end checks for the dedicated TV lab, never a hardware test."""
import hmac
from pathlib import Path
from contextlib import contextmanager
from datetime import datetime, timezone
from hashlib import sha256
import json
import re
import subprocess as sp
from threading import Thread, Timer
import time
import xml.etree.ElementTree as ET

from lab import ADB_CMD, APK, ENV, HERE, HIDDEN, OUT, PKG, ROOT, adb, shell, ensure_tv, require
from fixture import FIXTURE

RESULTS = []
TARGET = "dev.miracast.lab"
RIGHT, LEFT, F5 = 106, 105, 63  # Linux input codes, not Android key codes
ACTION = f"am broadcast --include-stopped-packages -n {PKG}/.CompanionConfigReceiver -a {PKG}."


def check(ok, description):
    require(ok, description)
    print("PASS", description, flush=True)
    RESULTS.append(description)


def press(*codes):
    """Emulate an actual input device. 'input keyevent' bypasses the key filter on this image."""
    commands = [
        {"id": 1, "command": "register", "name": "Miracast Lab D-pad", "vid": 1993, "pid": 702, "bus": "usb",
         "configuration": [{"type": 100, "data": [1]}, {"type": 101, "data": [103, 105, 106, 108, 28, 63, 64]}]},
        {"id": 1, "command": "delay", "duration": 650}
    ]
    for code in codes:
        for down in (1, 0):
            commands.append({"id": 1, "command": "inject", "events": [1, code, down, 0, 0, 0]})
            commands.append({"id": 1, "command": "delay", "duration": 100})
    data = ("\n".join(map(json.dumps, commands)) + "\n").encode()
    adb("shell", "-T", "uinput", "-", input=data)
    time.sleep(.5)


def capture(enabled):
    result = shell(ACTION + "CAPTURE_KEY --ez enabled " + str(enabled).lower())
    require(result.endswith("result=42"), result)


def configure(keys, port=48761):
    return shell(ACTION + f"CONFIGURE_V2 --es receiver_package {TARGET} --es pc_ip 127.0.0.1 "
                 f"--ei udp_port {port} --es trigger_key_codes {keys} --es trigger_secret {bytes(range(32)).hex()}").endswith("result=43")


def focus():
    return shell("dumpsys window | grep mCurrentFocus")


def home():
    shell("input keyevent 3")
    time.sleep(.7)
    require(TARGET not in focus(), "Expected the receiver to be in the background")


def screenshot(name):
    data = sp.check_output([*ADB_CMD, "exec-out", "screencap", "-p"], timeout=20,
                           creationflags=HIDDEN, env=ENV)
    require(data.startswith(b"\x89PNG"), "Invalid guest screenshot")
    (OUT / (name + ".png")).write_bytes(data)


@contextmanager
def observe(filename="packets.txt"):
    path = shell("pm path " + TARGET).removeprefix("package:").strip()
    require(re.fullmatch(r"/data/app/[A-Za-z0-9._~=/+-]+/base.apk", path) and TARGET in path,
            "Unexpected lab receiver path")
    args = [*ADB_CMD, "shell", "-T", "CLASSPATH=" + path, "app_process", "/system/bin", TARGET + ".UdpProbe"]
    p = sp.Popen(args, env=ENV, creationflags=HIDDEN, stdin=sp.PIPE, stdout=sp.PIPE, stderr=sp.STDOUT)
    lines = []

    def collect():
        for raw in p.stdout:
            lines.append(raw.decode(errors="replace").strip())

    reader = Thread(target=collect, daemon=True)
    reader.start()
    try:
        for _ in range(120):
            if lines or p.poll() is not None:
                break
            time.sleep(.1)
        require(lines == ["READY"], f"UDP probe unavailable: {lines[:4]}")
        lines.clear()
        yield lines
        require(p.poll() is None, "UDP probe exited prematurely")
    finally:
        if p.poll() is None:
            try:
                p.stdin.write(b"\n")
                p.stdin.flush()
                p.wait(8)
            except (sp.TimeoutExpired, BrokenPipeError):
                p.kill()
                p.wait()
        reader.join(2)
        (OUT / filename).write_text("\n".join(lines) + "\n", encoding="utf-8")


def burst(lines, label, offset=0):
    for _ in range(40):
        if len(lines) >= offset + 3 and TARGET in focus():
            break
        time.sleep(.1)
    time.sleep(.4)
    packets = lines[offset:]
    check(len(packets) == 3 and len(set(packets)) == 1, label + " / one burst on guest loopback")
    match = re.fullmatch(r"48761 (MAC1\|[0-9]{10}\|[0-9a-f]{32})\|([0-9a-f]{64})", packets[0])
    check(match and hmac.digest(bytes(range(32)), match[1].encode(), "sha256").hex() == match[2],
          label + " / authenticated trigger on configured port only")
    check(TARGET + "/" in focus(), label + " / test receiver is in the foreground")


def grant_access():
    # Only this disposable image, with no other accessibility services installed.
    def screen(name, expected):
        time.sleep(.8)
        screenshot(name)
        xml = shell("uiautomator dump /data/local/tmp/lab.xml >/dev/null && cat /data/local/tmp/lab.xml")
        root = ET.fromstring(xml)
        labels = [node.get("text", "") for node in root.iter("node") if node.get("text")]
        check(all(value in labels for value in expected), f"{name} shows {expected}")
        return [s.get("text") for n in root.iter("node") if n.get("focused") == "true"
                for s in n.iter("node") if s.get("text")]
    screen("tv-access", ["Accessibility"])
    shell("input keyevent " + "20 " * 14)
    check("Miracast AutoConnect" in screen("tv-off", ["Miracast AutoConnect", "Off"]),
          "D-pad focused the AutoConnect service")
    shell("input keyevent 23")
    screen("tv-service", ["Miracast AutoConnect"])
    shell("input keyevent 23")
    check("OK" in screen("tv-check", ["Use Miracast AutoConnect?", "OK", "Cancel"]),
          "Confirmed the AutoConnect permission dialog before pressing OK")
    shell("input keyevent 23; sleep 1; input keyevent 4")
    screen("tv-enabled", ["Miracast AutoConnect", "On"])
    check("Miracast AutoConnect" in shell("dumpsys accessibility | grep 'Bound services:'"),
          "Service bound through TV Settings")
    (OUT / "granted").touch()


def wizard():
    dll = HERE / "bin/Release/net8.0-windows/Lab.dll"
    child = sp.Popen([ENV["TV_LAB_DOTNET"], str(dll)], env=ENV, creationflags=HIDDEN,
                     stdout=sp.PIPE, stderr=sp.STDOUT)
    timer = Timer(210, child.kill)
    timer.start()
    try:
        for raw in child.stdout:
            line = raw.decode(errors="replace").strip()
            print(line, flush=True)
            if line.startswith("PASS "):
                RESULTS.append(line[5:])
            if line == "INPUT grant" and ENV.get("TV_LAB_FRESH"):
                grant_access()
            elif line.startswith("INPUT "):
                keys = {"none": (), "mixed": (RIGHT, LEFT), "right-twice": (RIGHT, RIGHT), "f5": (F5,)}[line[6:]]
                if keys:
                    press(*keys)
        require(child.wait() == 0, "Headless Windows wizard failed")
    finally:
        timer.cancel()
        if child.poll() is None:
            child.kill()
            child.wait()


def wait_bound():
    for _ in range(60):
        if "Miracast AutoConnect" in shell("dumpsys accessibility | grep 'Bound services:'"):
            return True
        time.sleep(.5)
    return False


def upgrade():
    previous = Path(ENV["TV_LAB_UPGRADE"])
    check(sha256(previous.read_bytes()).hexdigest() ==
          "12c3afea264a02bb0d27b1b8279662139bd0a229214778db8389f6a14de7d82b",
          "Official 1.2.0 APK hash")
    check(not shell("pm path " + PKG, check=False) and
          shell("settings get secure enabled_accessibility_services") in ("", "null"),
          "Disposable TV has no companion or previous permissions")
    home()
    check("Success" in adb("install", str(FIXTURE), timeout=80), "Install receiver fixture")
    check("Success" in adb("install", str(previous), timeout=80), "Install public 1.2.0")
    args = f"--es receiver_package {TARGET} --es pc_ip 127.0.0.1 --ei udp_port 48761 --es trigger_key_codes 135"
    check(shell(ACTION + "CONFIGURE " + args).endswith("result=41"), "Old APK accepted F5 on guest loopback")
    check(not configure("135"), "Old APK cannot acknowledge authenticated pairing")
    shell("am start -W -a android.settings.ACCESSIBILITY_SETTINGS")
    grant_access()
    home()
    check("Success" in adb("install", "-r", str(APK), timeout=80), "In-place upgrade with matching certificate")
    check(wait_bound(), "Accessibility retained after upgrade")
    check(not shell(ACTION + "CONFIGURE " + args).endswith("result=41"), "Legacy configuration rejected")
    for suffix in ("", " --es trigger_secret abc"):
        check(not shell(ACTION + "CONFIGURE_V2 " + args + suffix).endswith("result=43"),
              "Missing key rejected" if not suffix else "Malformed key rejected")
    with observe("before-sync.txt") as packets:
        press(F5)
        check(not packets and TARGET not in focus(), "No trigger or receiver launch before pairing")
        check(configure("135"), "Sync F5 with the new key")
        press(F5)
        burst(packets, "F5 after pairing")
    home()


def exercise():
    ensure_tv()
    check(shell("getprop ro.build.version.sdk") == "36", "Android TV API 36")
    if ENV.get("TV_LAB_UPGRADE"):
        if not ENV.get("TV_LAB_SECOND_BOOT"):
            upgrade()
            return
        check(wait_bound(), "Accessibility restarted after a cold boot")
        home()
        with observe("after-boot.txt") as packets:
            press(F5)
            burst(packets, "Saved F5 and key after reboot without ADB reconfiguration")
        home()
    if ENV.get("TV_LAB_FRESH"):
        (OUT / "granted").unlink(missing_ok=True)
        check(not shell("pm path " + PKG, check=False) and
              shell("settings get secure enabled_accessibility_services") in ("", "null"),
              "Clean TV without companion or prior accessibility grants")
        home()
        screenshot("home")
        check("Success" in adb("install", str(FIXTURE), timeout=80), "Install only the mock Miracast receiver")
        with observe() as packets:
            wizard()
            check(TARGET + "/" in focus() and not packets, "Open receiver did not trigger a projection")
            home()
            press(F5)
            burst(packets, "F5 after first setup")
            screenshot("receiver")
        return
    check("Success" in adb("install", "-r", str(FIXTURE), timeout=80), "Install receiver fixture")
    check("Success" in adb("install", "-r", str(APK), timeout=80), "In-place AutoConnect APK installation")
    check(configure("135"), "Configuration ACK 43, guest-only address")
    capture(False)
    for _ in range(45):
        if "Miracast AutoConnect" in shell("dumpsys accessibility | grep 'Bound services:'"):
            break
        time.sleep(.5)
    check(PKG + ".RemoteButtonService" in shell("settings get secure enabled_accessibility_services")
          and "Miracast AutoConnect" in shell("dumpsys accessibility | grep 'Bound services:'"),
          "AutoConnect accessibility bound after cold boot and in-place update")
    home()
    shell("log -p i -t MiracastAutoConnect TVLAB_BEGIN_" + str(time.time_ns()))
    with observe() as packets:
        capture(True)
        try:
            press(F5)
            check(not packets and TARGET not in focus(), "Bound key is observation-only during capture")
        finally:
            capture(False)
        wizard()
        check(not packets, "Quick setup and capture sent no UDP")
        check(TARGET + "/" in focus(), "Wizard launched the selected Android package")
        home()
        stamp = shell("dumpsys package " + PKG + " | grep lastUpdateTime")
        press(RIGHT, RIGHT)
        burst(packets, "Two rapid right presses")
        screenshot("receiver")
        home()
        check(configure("135"), "Rebind to F5 without installing an APK")
        check(not configure("22", 65536), "Invalid UDP port rejected by Android")
        press(RIGHT)
        check(len(packets) == 3 and TARGET not in focus(), "Old key is unbound")
        press(F5)
        burst(packets, "New binding after rejected configuration", offset=3)
        check(stamp and stamp == shell("dumpsys package " + PKG + " | grep lastUpdateTime"),
              "APK installation timestamp unchanged across binding edits")
        check(len(packets) == 6, "Two accepted triggers, no extra packets")
    home()
    log = adb("logcat", "-d", "-v", "brief", "-s", "MiracastAutoConnect:I", "LabReceiver:I")
    require("TVLAB_BEGIN_" in log, "Missing run marker")
    recent = log.rsplit("TVLAB_BEGIN_", 1)[1]
    (OUT / "companion.log").write_text(recent, encoding="utf-8")
    check("keyCode=22 keyName=KEYCODE_DPAD_RIGHT" in recent and "keyCode=21 keyName=KEYCODE_DPAD_LEFT" in recent,
          "Both D-pad directions in real Android logcat")
    check(recent.count("UDP trigger burst sent; target=127.0.0.1; port=48761") == 2,
          "Both bursts addressed exclusively to guest loopback")


def report(error=None):
    info = {"timestamp_utc": datetime.now(timezone.utc).isoformat(),
            "companion_sha256": sha256(APK.read_bytes()).hexdigest() if APK.exists() else None,
            "passed": len(RESULTS), "error": error, "checks": RESULTS,
            "simulated": ["Windows wireless display", "Windows listener", "sign-in", "receiver UI",
                          "Windows confirmation dialogs", "network adapters"]}
    (OUT / "results.json").write_text(json.dumps(info, indent=2), encoding="utf-8")
    print(f"{len(RESULTS)} checks passed. Report: {OUT / 'results.json'}", flush=True)
