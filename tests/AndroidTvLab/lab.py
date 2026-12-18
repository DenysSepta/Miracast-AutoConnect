"""Isolated Windows Android TV AVD. No default ADB target, production profiles or receiver."""
import argparse
import os
from pathlib import Path
import shutil
import socket
import subprocess as sp
import sys
import tempfile
import time

HERE = Path(__file__).resolve().parent
ROOT = HERE.parents[1]
LAB = ROOT / ".local" / "tv-lab"
SDK = Path(os.environ.get("TV_LAB_SDK") or Path(shutil.which("adb.exe") or "").resolve().parent.parent)
IMAGE = Path(os.environ.get("TV_LAB_IMAGE") or LAB / "sdk/system-images/android-36/android-tv/x86_64")
ADB = SDK / "platform-tools/adb.exe"
EMU = SDK / "emulator/emulator.exe"
NAME = "Miracast_DEV_TV36"
SERVER, CONSOLE = 15041, 5672
SERIAL = f"emulator-{CONSOLE}"
SOCKET = f"tcp:127.0.0.1:{SERVER}"
PKG = "io.github.denyssepta.miracastautoconnect"
SERVICE = PKG + "/.RemoteButtonService"
APK = ROOT / "src/MiracastAutoConnect.Desktop/companion/MiracastAutoConnect.apk"
OUT = ROOT / "artifacts/tv-lab"
HOME = LAB / "home"
AVDS = LAB / "avd"
AVD = AVDS / (NAME + ".avd")
LOG = LAB / "emulator.log"
ENV = dict(os.environ)
ENV["PATH"] = str(ADB.parent) + os.pathsep + ENV["PATH"]
ENV.pop("TV_LAB_FRESH", None)
ENV.pop("TV_LAB_UPGRADE", None)
ENV.pop("TV_LAB_SECOND_BOOT", None)
for k in ("ANDROID_SERIAL", "ADB_VENDOR_KEYS", "ANDROID_ADB_SERVER_ADDRESS", "ADB_SERVER_SOCKET"):
    ENV.pop(k, None)
ENV.update(ANDROID_HOME=str(SDK), ANDROID_SDK_ROOT=str(SDK), ANDROID_USER_HOME=str(HOME),
           ANDROID_EMULATOR_HOME=str(HOME), ANDROID_AVD_HOME=str(AVDS),
           ANDROID_SDK_HOME=str(LAB), USERPROFILE=str(LAB), HOME=str(LAB),
           ANDROID_ADB_SERVER_PORT=str(SERVER), ADB_MDNS_AUTO_CONNECT="0",
           ADB_LOCAL_TRANSPORT_MAX_PORT=str(CONSOLE + 1), ADB_SERVER_SOCKET=SOCKET,
           ANDROID_SERIAL=SERIAL, ANDROID_EMULATOR_USE_SYSTEM_LIBS="1")
HIDDEN = sp.CREATE_NO_WINDOW if os.name == "nt" else 0
ADB_CMD = [str(ADB), "-P", str(SERVER), "-s", SERIAL]


def run(args, timeout=30, check=True, **opts):
    p = sp.run(args, env=ENV, creationflags=HIDDEN, timeout=timeout, capture_output=True, **opts)
    out = p.stdout.decode("utf-8", "replace").strip()
    if check and p.returncode:
        raise RuntimeError(f"{Path(args[0]).name} exit {p.returncode}: {out[-500:]} {p.stderr.decode(errors='replace')[-500:]}")
    return out


def adb(*args, **opts):
    return run([*ADB_CMD, *args], **opts)


def shell(*args, **opts):
    return adb("shell", *args, **opts)


def require(ok, message):
    if not ok:
        raise RuntimeError(message)


def ensure_tv():
    name = adb("emu", "avd", "name", timeout=8).splitlines()
    require(name and name[0].strip() == NAME, "Refusing unknown emulator")
    require(shell("getprop", "ro.boot.qemu.avd_name") == NAME, "Wrong Android guest")
    require(shell("getprop", "ro.kernel.qemu") == "1" or shell("getprop", "ro.boot.qemu") == "1",
            "Android does not report a virtual device")
    require("feature:android.software.leanback" in shell("pm", "list", "features"), "Missing TV features")


def prepare():
    for path in (AVD, HOME, OUT):
        path.mkdir(parents=True, exist_ok=True)
    for path in (ADB, EMU, IMAGE / "system.img", IMAGE / "vendor.img", IMAGE / "data/empty_data_disk"):
        require(path.is_file(), f"Missing {path}")
    (AVDS / (NAME + ".ini")).write_text(f"avd.ini.encoding=UTF-8\npath={AVD}\ntarget=android-36\n", encoding="utf-8")
    (AVD / "config.ini").write_text(f"""avd.ini.encoding=UTF-8
AvdId={NAME}
avd.ini.displayname=Miracast DEV TV 36
abi.type=x86_64
hw.cpu.arch=x86_64
hw.cpu.ncore=2
hw.ramSize=2048
vm.heapSize=256
hw.device.name=tv_720p
hw.device.manufacturer=Google
hw.lcd.width=1280
hw.lcd.height=720
hw.lcd.density=213
hw.keyboard=yes
hw.dPad=yes
hw.mainKeys=yes
hw.touchScreen=no
hw.gps=no
hw.battery=no
hw.audioInput=no
hw.camera.back=none
hw.camera.front=none
hw.sdCard=no
hw.gpu.enabled=yes
hw.gpu.mode=swiftshader
disk.dataPartition.size=3G
image.sysdir.1={IMAGE}{os.sep}
tag.id=android-tv
tag.display=Android TV
PlayStore.enabled=false
showDeviceFrame=no
fastboot.forceColdBoot=yes
""", encoding="utf-8")


def active(port):
    with socket.socket() as test:
        test.settimeout(.3)
        return test.connect_ex(("127.0.0.1", port)) == 0


def booted(proc):
    start = time.monotonic()
    while time.monotonic() - start < 360:
        require(proc.poll() is None, f"Emulator exited. See {LOG}")
        try:
            if shell("getprop", "sys.boot_completed", check=False, timeout=5) == "1":
                ensure_tv()
                print(f"Android TV ready in {time.monotonic()-start:.1f}s", flush=True)
                return
        except sp.TimeoutExpired:
            pass
        time.sleep(2)
    raise RuntimeError("Timed out waiting for Android TV")


def check_ports():
    for port in (SERVER, CONSOLE, CONSOLE+1):
        require(not active(port), f"Port {port} is already in use, refusing to reuse it")


def launch(hold):
    check_ports()
    prepare()
    with (LAB/"adb.log").open("wb") as daemonlog, LOG.open("wb") as log:
        server = sp.Popen([str(ADB), "-P", str(SERVER), "nodaemon", "server"],
                          env=ENV, stdout=daemonlog, stderr=sp.STDOUT, creationflags=HIDDEN)
        proc = None
        try:
            for _ in range(50):
                if active(SERVER):
                    break
                time.sleep(.2)
            require(server.poll() is None and active(SERVER), "Private ADB failed. See .local/tv-lab/adb.log")
            args = [str(EMU), "-avd", NAME, "-port", str(CONSOLE), "-no-window", "-no-audio",
                    "-no-metrics", "-no-snapshot", "-no-boot-anim", "-no-sim", "-gpu", "swiftshader",
                    "-accel", "on", "-feature", "-Vulkan", "-adb-path", str(ADB)]
            proc = sp.Popen(args, env=ENV, stdout=log, stderr=sp.STDOUT, creationflags=HIDDEN)
            print(f"Starting headless {NAME}. Private ADB port {SERVER}", flush=True)
            booted(proc)
            if hold:
                signal = LAB / f"stop-{proc.pid}"
                signal.unlink(missing_ok=True)
                (LAB / "session").write_text(str(proc.pid))
                print("Maintenance session ready", flush=True)
                deadline = time.monotonic() + 1800
                try:
                    while time.monotonic() < deadline and not signal.exists() and proc.poll() is None:
                        time.sleep(1)
                finally:
                    signal.unlink(missing_ok=True)
                    (LAB / "session").unlink(missing_ok=True)
            else:
                from checks import exercise
                exercise()
        finally:
            if proc and proc.poll() is None:
                if server.poll() is None:
                    try:
                        if adb("emu", "avd", "name", timeout=5).splitlines()[0] == NAME:
                            adb("emu", "kill", timeout=8, check=False)
                    except (RuntimeError, IndexError, sp.TimeoutExpired):
                        pass
                try:
                    proc.wait(25)
                except sp.TimeoutExpired:
                    proc.terminate()
                    proc.wait(10)
            if server.poll() is None:
                server.terminate()
                server.wait(10)
            print("Closed lab processes", flush=True)


def build():
    from fixture import build as build_fixture
    for path in (LAB / "appdata/Roaming", LAB / "appdata/Local"):
        path.mkdir(parents=True, exist_ok=True)
    dotnet = ROOT / ".local/dotnet/dotnet.exe"
    if not dotnet.exists():
        dotnet = Path(shutil.which("dotnet.exe") or "dotnet.exe")
    require(dotnet.is_file(), "Need the .NET 8 SDK")
    ENV.update(DOTNET_ROOT=str(dotnet.parent), TV_LAB_DOTNET=str(dotnet),
               DOTNET_CLI_HOME=str(LAB), DOTNET_CLI_TELEMETRY_OPTOUT="1",
               NUGET_PACKAGES=os.environ.get("NUGET_PACKAGES", str(Path.home() / ".nuget/packages")))
    require(APK.is_file(), "Provide the signed APK in the desktop companion folder")
    build_fixture()
    run([dotnet, "build", HERE / "Lab.csproj", "-c", "Release", "-p:NuGetAudit=false"], cwd=LAB, timeout=180)
    print("Built headless Windows wizard", flush=True)


def automatic():
    from checks import report
    check_ports()
    OUT.mkdir(parents=True, exist_ok=True)
    try:
        build()
        launch(False)
        if "TV_LAB_UPGRADE" in ENV:
            ENV["TV_LAB_SECOND_BOOT"] = "1"
            for _ in range(50):
                if not any(active(port) for port in (SERVER, CONSOLE, CONSOLE + 1)):
                    break
                time.sleep(.2)
            launch(False)
    except Exception as ex:
        report(str(ex))
        raise
    report()


def fresh(hold=False, previous=None):
    """Use a new private AVD directory without wiping the persistent fixture."""
    global AVD, AVDS, OUT
    OUT = OUT / ("upgrade" if previous else "fresh")
    LAB.mkdir(parents=True, exist_ok=True)
    if previous:
        ENV["TV_LAB_UPGRADE"] = str(previous.resolve(strict=True))
    else:
        ENV["TV_LAB_FRESH"] = str(OUT)
    ENV["ADB_MDNS"] = "0"
    with tempfile.TemporaryDirectory(prefix="first-run-", dir=LAB) as directory:
        AVDS = Path(directory)
        AVD = AVDS / (NAME + ".avd")
        ENV["ANDROID_AVD_HOME"] = directory
        if hold:
            launch(True)
        else:
            automatic()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=["run", "hold", "stop", "fresh", "hold-fresh", "upgrade"])
    parser.add_argument("--previous-apk", type=Path, help="Official 1.2.0 APK for the upgrade test")
    args = parser.parse_args()
    mode = args.action
    if mode == "upgrade" and not args.previous_apk:
        parser.error("upgrade requires --previous-apk")
    if mode == "stop":
        (LAB / f"stop-{int((LAB/'session').read_text())}").touch()
    else:
        sys.modules["lab"] = sys.modules[__name__]
        if mode == "upgrade":
            fresh(previous=args.previous_apk)
        elif mode in ("fresh", "hold-fresh"):
            fresh(mode == "hold-fresh")
        elif mode == "hold":
            launch(True)
        else:
            automatic()
