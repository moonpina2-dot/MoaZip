"""Build a single Windows executable with desktop and command-line entry points."""
import argparse
from contextlib import contextmanager
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
from xml.etree import ElementTree
from zipfile import ZipFile, ZIP_DEFLATED

ROOT = Path(__file__).resolve().parent
DIST = ROOT / "dist"
VERSION = ElementTree.parse(ROOT / "src/MoaZip.csproj").findtext(".//Version")
BINARY = "MoaZip.exe"


def build(project):
    sdk = shutil.which("dotnet") or ROOT / ".build" / "dotnet" / ("dotnet.exe" if os.name == "nt" else "dotnet")
    if not Path(sdk).is_file():
        raise SystemExit("Install the .NET 10 SDK or put it in .build/dotnet.")
    subprocess.run([sdk, "build", project, "-c", "Release", "--nologo", "-warnaserror"], cwd=ROOT, check=True)
    return ROOT / project / "bin" / "Release" / "net48"


@contextmanager
def windows_folder():
    # WSL interop requires the native executable and its dependencies on a Windows drive.
    root = None
    if os.name != "nt":
        win_temp = subprocess.check_output(["powershell.exe", "-NoProfile", "-Command", "[IO.Path]::GetTempPath()"],
                                           text=True).strip()
        root = subprocess.check_output(["wslpath", "-u", win_temp], text=True).strip()
    with tempfile.TemporaryDirectory(prefix="MoaZip-tests-", dir=root) as temp:
        yield Path(temp)


def test(project, executable):
    output = build(project)
    with windows_folder() as temp:
        folder = temp / "run"
        folder.mkdir()
        for filename in [executable, BINARY]:
            shutil.copyfile(output / filename, folder / filename)
        subprocess.run([folder / executable], cwd=folder, check=True, timeout=180)


def test_single(output):
    with windows_folder() as work:
        app = work / "program"
        app.mkdir()
        exe = app / BINARY
        shutil.copyfile(output / BINARY, exe)

        def run(*args):
            return subprocess.run([exe, *args], cwd=work, check=True, timeout=120,
                                  stdout=subprocess.PIPE, stdin=subprocess.DEVNULL).stdout

        if VERSION.encode() not in run("--version"):
            raise SystemExit("Version mismatch")
        source = work / "input"
        source.mkdir()
        data = b"abc" * 1200000 + os.urandom(1024 * 1024)
        (source / "test.bin").write_bytes(data)
        for kind, options in [("7z", []), ("moa", []), ("zip", []), ("7z", ["-mx=1"]), ("moa", ["-mx=5"])]:
            tag = kind + ("-standard" if options else "-default")
            name = "test." + kind
            run("a", *options, name, "input")
            if b"test.bin" not in run("l", name):
                raise SystemExit("Missing entry in file listing")
            run("t", name)
            run("x", name, "-o" + tag)
            if (work / tag / "test/input/test.bin").read_bytes() != data:
                raise SystemExit("Single-file data mismatch for " + tag)
            (work / name).unlink()
            print("PASS  Standalone a/l/t/x - " + tag)
        if list(app.iterdir()) != [exe]:
            raise SystemExit("Unexpected companion file in application folder")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--test", action="store_true", help="Run Windows core, UI and CLI tests (Windows or WSL)")
    args = parser.parse_args()
    output = build("src")
    if args.test:
        test("tests", "MoaZip.Tests.exe")
        test("ui-tests", "MoaZip.UI.exe")
        test_single(output)
    DIST.mkdir(exist_ok=True)
    exe = DIST / BINARY
    shutil.copyfile(output / BINARY, exe)
    package = DIST / f"MoaZip-{VERSION}-win-x64.zip"
    with ZipFile(package, "w", ZIP_DEFLATED, compresslevel=9) as archive:
        archive.write(exe, BINARY)
    with ZipFile(package) as archive:
        if archive.namelist() != [BINARY] or archive.read(BINARY) != exe.read_bytes():
            raise SystemExit("Release ZIP check failed")
    for path in [exe, package]:
        print(path, hashlib.sha256(path.read_bytes()).hexdigest())


if __name__ == "__main__":
    main()
