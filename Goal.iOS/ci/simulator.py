"""Bounded native iPhone Simulator checks and retained failure diagnostics for CI."""

import json
import os
from pathlib import Path
import plistlib
import re
import shutil
import subprocess
import sys
import time


BUNDLE_ID = "com.vajetaitau.goal"
ARTIFACTS = Path("artifacts").resolve()
ARTIFACTS.mkdir(parents=True, exist_ok=True)


def text(value):
    return value.decode("utf-8", errors="replace") if isinstance(value, bytes) else (value or "")


def command(args, *, timeout=60, name=None, check=True, stdout_only=False):
    print("Running:", " ".join(str(arg) for arg in args), flush=True)
    try:
        result = subprocess.run(args, capture_output=True, text=True, timeout=timeout)
        code = result.returncode
        stdout = result.stdout
        output = stdout + result.stderr
    except subprocess.TimeoutExpired as error:
        code = 124
        stdout = text(error.stdout)
        output = stdout + text(error.stderr) + f"\nCommand exceeded {timeout} seconds.\n"
    if name:
        (ARTIFACTS / name).write_text(output[:5_000_000], encoding="utf-8")
    if output:
        print(output[-8000:], flush=True)
    if check and code:
        raise RuntimeError(f"Command failed with exit code {code}; see retained diagnostics.")
    return code, stdout if stdout_only else output


def app_path():
    choices = sorted(path for path in Path("Goal.iOS/bin/Debug").rglob("Goal.iOS.app") if path.is_dir())
    if not choices:
        raise RuntimeError("The compiled Goal.iOS.app bundle was not found.")
    return choices[0].resolve()


def require_device():
    device = os.environ.get("GOAL_SIMULATOR_DEVICE", "")
    if not re.fullmatch(r"[0-9A-Fa-f-]{36}", device):
        raise RuntimeError("The selected iPhone Simulator identifier is missing or invalid.")
    return device


def prepare():
    app = app_path()
    with (app / "Info.plist").open("rb") as stream:
        bundle_info = plistlib.load(stream)
    with (ARTIFACTS / "built-Info.plist").open("wb") as stream:
        plistlib.dump(bundle_info, stream)
    command(["codesign", "--verify", "--deep", "--strict", str(app)],
            name="bundle-signature-verification.txt", check=False)
    command(["codesign", "--display", "--verbose=4", str(app)],
            name="bundle-signature-details.txt", check=False)
    command(["xcrun", "vtool", "-show-build", str(app / bundle_info["CFBundleExecutable"])],
            name="bundle-platform.txt", check=False)
    _, listing = command(["xcrun", "simctl", "list", "devices", "available", "--json"],
                         name="devices.json", stdout_only=True)
    data = json.loads(listing)
    choices = [device for runtime, devices in data["devices"].items()
               if "iOS-27-2" in runtime for device in devices
               if device.get("isAvailable") and "iPhone" in device["name"]]
    if not choices:
        raise RuntimeError("No available iOS 27.2 iPhone simulator exists on this runner.")
    device = choices[0]["udid"]
    with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
        output.write(f"device={device}\napp={app}\n")
    # -b boots if needed and observes the complete cold-boot sequence.
    command(["xcrun", "simctl", "bootstatus", device, "-b"], timeout=300, name="boot.txt")
    command(["xcrun", "simctl", "io", device, "screenshot", str(ARTIFACTS / "Simulator-Home.png")],
            timeout=30, name="home-screen.txt")


def install():
    device = require_device()
    app = Path(os.environ.get("GOAL_SIMULATOR_APP", str(app_path())))
    command(["xcrun", "simctl", "install", device, str(app)], timeout=150, name="install.txt")


def diagnostics(device=None, tag="final"):
    device = device or os.environ.get("GOAL_SIMULATOR_DEVICE", "")
    if device:
        predicate = ('process == "Goal.iOS" OR process == "SpringBoard" OR '
                     'process == "runningboardd" OR eventMessage CONTAINS[c] "com.vajetaitau.goal"')
        command(["xcrun", "simctl", "spawn", device, "log", "show", "--style", "compact",
                 "--last", "10m", "--predicate", predicate],
                timeout=30, name=f"{tag}-simulator.log", check=False)
        command(["xcrun", "simctl", "io", device, "screenshot",
                 str(ARTIFACTS / f"Simulator-{tag}.png")],
                timeout=20, name=f"{tag}-screen.txt", check=False)
    crash_folder = ARTIFACTS / "crash-reports"
    crash_folder.mkdir(exist_ok=True)
    roots = [Path.home() / "Library/Logs/DiagnosticReports"]
    if device:
        roots.append(Path.home() / "Library/Developer/CoreSimulator/Devices" / device / "data/Library/Logs/CrashReporter")
    for index, root in enumerate(roots):
        if not root.exists():
            continue
        for path in root.rglob("*"):
            try:
                if (path.is_file() and path.stat().st_mtime >= time.time() - 3600
                        and path.stat().st_size <= 10_000_000
                        and path.name.startswith(("Goal", "SpringBoard", "runningboardd", "tccd"))):
                    shutil.copy2(path, crash_folder / f"{tag}-{index}-{path.name}")
            except OSError as error:
                print("Could not copy a simulator diagnostic:", type(error).__name__, flush=True)


def launch():
    device = require_device()
    for attempt in (1, 2):
        code, output = command([
            "xcrun", "simctl", "launch", "--terminate-running-process",
            f"--stdout={ARTIFACTS / f'app-stdout-{attempt}.log'}",
            f"--stderr={ARTIFACTS / f'app-stderr-{attempt}.log'}",
            device, BUNDLE_ID], timeout=140, name=f"launch-{attempt}.txt", check=False)
        match = re.search(re.escape(BUNDLE_ID) + r":\s*(\d+)", output)
        if code == 0 and match:
            pid = int(match.group(1))
            time.sleep(5)
            try:
                os.kill(pid, 0)
            except ProcessLookupError as error:
                raise RuntimeError("Goal exited after launch; inspect the retained app console/crash reports.") from error
            command(["xcrun", "simctl", "io", device, "screenshot", str(ARTIFACTS / "Goal-iPhone.png")],
                    timeout=30, name="app-screenshot.txt")
            (ARTIFACTS / "launch-verification.json").write_text(json.dumps({
                "bundleId": BUNDLE_ID, "pid": pid, "aliveAfterSeconds": 5,
                "attempt": attempt, "commit": os.environ.get("GITHUB_SHA"),
                "screenshot": "Goal-iPhone.png"
            }, indent=2), encoding="utf-8")
            print(f"Verified Goal process {pid} is alive; iPhone screenshot captured.", flush=True)
            return
        diagnostics(device, f"attempt-{attempt}")
        # dotnet/macios#26516 documents this exact transient CoreSimulator failure.
        transient = code == 124 or "did not return a process handle" in output
        if attempt == 2 or not transient:
            raise RuntimeError("Goal did not launch successfully; inspect the retained simulator and app diagnostics.")
        print("Retrying the documented simulator launch failure once after a simulator restart.", flush=True)
        command(["xcrun", "simctl", "shutdown", device], timeout=30, name="retry-shutdown.txt", check=False)
        command(["xcrun", "simctl", "bootstatus", device, "-b"], timeout=180, name="retry-boot.txt")


def package():
    command(["ditto", "-c", "-k", "--sequesterRsrc", "--keepParent", str(app_path()),
             str(ARTIFACTS / "Goal-iPhone-Simulator.zip")], timeout=210, name="package.txt")


if __name__ == "__main__":
    operations = {"prepare": prepare, "install": install, "launch": launch, "diagnostics": diagnostics, "package": package}
    if len(sys.argv) != 2 or sys.argv[1] not in operations:
        raise SystemExit("Usage: simulator.py prepare|install|launch|diagnostics|package")
    try:
        operations[sys.argv[1]]()
    except Exception as error:
        print(f"iPhone verification failed: {error}", file=sys.stderr, flush=True)
        raise SystemExit(1)
