"""Produce a portable x64 release, with optional Windows integration tests."""
import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from zipfile import ZipFile, ZIP_DEFLATED

ROOT = Path(__file__).resolve().parent
DIST = ROOT / "dist"
ENGINE_HASH = "aa5c209fe2eb088dc13532fa81b0c8e5d3837343a67688c9e5ff00b640e130d2"
BUNDLE = DIST / "MoaZip-1.0.0-win-x64.zip"


def build(project):
    sdk = shutil.which("dotnet") or ROOT / ".build" / "dotnet" / ("dotnet.exe" if os.name == "nt" else "dotnet")
    if not Path(sdk).is_file():
        raise SystemExit("Install the .NET 10 SDK or put it in .build/dotnet.")
    subprocess.run([sdk, "build", project, "-c", "Release", "--nologo", "-warnaserror"], cwd=ROOT, check=True)
    return ROOT / project / "bin" / "Release" / "net48"


def test(project, executable):
    output = build(project)
    if os.name == "nt":
        subprocess.run([output / executable], cwd=output, check=True)
    else:
        # WSL interop. Run the same executable on the host Windows filesystem.
        win_temp = subprocess.check_output(["powershell.exe", "-NoProfile", "-Command", "[IO.Path]::GetTempPath()"],
                                           text=True).strip()
        root = subprocess.check_output(["wslpath", "-u", win_temp], text=True).strip()
        with tempfile.TemporaryDirectory(prefix="MoaZip-tests-", dir=root) as temp:
            folder = Path(temp) / "run"
            shutil.copytree(output, folder)
            subprocess.run([folder / executable], cwd=folder, check=True, timeout=180)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--test", action="store_true", help="Run Windows core and UI tests (Windows or WSL)")
    args = parser.parse_args()
    engine = ROOT / "vendor" / "7zip" / "7z.dll"
    if hashlib.sha256(engine.read_bytes()).hexdigest() != ENGINE_HASH:
        raise SystemExit("Unexpected vendor/7zip/7z.dll. Check the bundled engine version.")
    output = build("src")
    if args.test:
        test("tests", "MoaZip.Tests.exe")
        test("ui-tests", "MoaZip.UI.exe")
    target = DIST / "MoaZip"
    target.mkdir(parents=True, exist_ok=True)
    files = ["MoaZip.exe", "MoaZip.exe.config", "7z.dll", "7-Zip-License.txt"]
    for name in files:
        shutil.copyfile(output / name, target / name)
    guide = (ROOT / "docs" / "Start.txt").read_text(encoding="utf-8")
    (target / "Start.txt").write_bytes(guide.replace("\n", "\r\n").encode("utf-8-sig"))
    with ZipFile(BUNDLE, "w", ZIP_DEFLATED, compresslevel=9) as archive:
        for name in files + ["Start.txt"]:
            archive.write(target / name, "MoaZip/" + name)
    with ZipFile(BUNDLE) as archive:
        if archive.testzip() is not None:
            raise SystemExit("Release ZIP check failed")
    print(BUNDLE, hashlib.sha256(BUNDLE.read_bytes()).hexdigest())


if __name__ == "__main__":
    main()
