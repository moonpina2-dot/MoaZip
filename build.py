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
from native.build_native import build_native

ROOT = Path(__file__).resolve().parent
DIST = ROOT / "dist"
VERSION = ElementTree.parse(ROOT / "src/MoaZip.csproj").findtext(".//Version")
BINARY = "MoaZip.exe"


def build(project, host_dir=None):
    sdk = shutil.which("dotnet") or ROOT / ".build" / "dotnet" / ("dotnet.exe" if os.name == "nt" else "dotnet")
    if not Path(sdk).is_file():
        raise SystemExit("Install the .NET 10 SDK or put it in .build/dotnet.")
    args = [sdk, "build", project, "-c", "Release", "--nologo", "-warnaserror"]
    if host_dir:
        args.extend(["-p:MoaNativeBundle=true", "-p:IntermediateOutputPath=obj/host/Release/net48/",
                     "--output", host_dir])
    subprocess.run(args, cwd=ROOT, check=True)
    return host_dir or ROOT / project / "bin" / "Release" / "net48"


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


def test(project, executable, desktop, codecs):
    output = build(project)
    with windows_folder() as temp:
        folder = temp / "run"
        folder.mkdir()
        for filename in [executable, BINARY]:
            shutil.copyfile(output / filename, folder / filename)
        subprocess.run([folder / executable], cwd=folder, check=True, timeout=180)
        print(f"Testing {project} through the native host", flush=True)
        shutil.copyfile(desktop, folder / BINARY)
        hosted = build_native(output / executable, VERSION, "Host-" + executable, codecs)
        shutil.copyfile(hosted, folder / hosted.name)
        subprocess.run([folder / hosted.name], cwd=folder, check=True, timeout=180)


def test_single(output):
    from tests.volume_cases import backup_cases, egg_cases, image_cases, other_cases, writer_cases, zip_cases
    from tests.archive_cases import block_cases, descriptor_cases, solid_cases, stored_cases, windowed_case

    with windows_folder() as work:
        app = work / "program"
        app.mkdir()
        exe = app / BINARY
        shutil.copyfile(output / BINARY, exe)

        def run(*args, expected=0, program=exe):
            result = subprocess.run([program, *args], cwd=work, timeout=120, stdout=subprocess.PIPE,
                                    stderr=subprocess.STDOUT, stdin=subprocess.DEVNULL)
            if result.returncode != expected:
                raise RuntimeError(f"{program.name} {args} exited with {result.returncode}, expected {expected}\n"
                                   + result.stdout.decode("utf-8", errors="replace")[-2000:])
            return result.stdout

        if VERSION.encode() not in run("--version"):
            raise SystemExit("Version mismatch")
        # Query the final PE through the Windows API used by Explorer and
        # Open With. Checking the UTF-8 source alone misses RC misdecoding.
        metadata = subprocess.check_output(
            ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
             "[Console]::OutputEncoding=[Text.Encoding]::UTF8;"
             "$v=(Get-Item -LiteralPath '.\\program\\MoaZip.exe').VersionInfo;"
             "$v.FileDescription;$v.ProductName;$v.FileVersion"],
            cwd=work, timeout=30).decode("utf-8-sig").splitlines()
        if metadata != ["모아집", "모아집", VERSION + ".0"]:
            raise SystemExit(f"Incorrect Windows application metadata: {metadata!r}")
        print("PASS  Windows Korean file and product names")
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
        compat = work / "managed" / BINARY
        compat.parent.mkdir()
        shutil.copyfile(ROOT / "src/bin/Release/net48" / BINARY, compat)
        zip_cases(work, run)
        egg_cases(work, run)
        writer_cases(work, run)
        other_cases(work, run)
        backup_cases(work, run)
        image_cases(work, run)
        descriptor_cases(work, run)
        solid_cases(work, run)

        def managed(*args):
            return run(*args, program=compat)

        stored_cases(work, run, managed)
        windowed_case(work, run, managed)
        block_cases(work, run, managed)
        if list(app.iterdir()) != [exe]:
            raise SystemExit("Unexpected companion file in application folder")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--test", action="store_true", help="Run Windows core, UI and CLI tests (Windows or WSL)")
    args = parser.parse_args()
    cache = ROOT / ".build"
    cache.mkdir(exist_ok=True)
    # A fresh output directory prevents stale dependencies from being bundled.
    with tempfile.TemporaryDirectory(prefix="desktop-", dir=cache) as temp:
        managed = build("src", Path(temp))
        desktop = managed / BINARY
        codecs = sorted(managed.glob("*.dll"))
        if not codecs:
            raise SystemExit("The desktop build did not supply the managed codecs.")
        output = build_native(desktop, VERSION, codecs=codecs).parent
        if args.test:
            test("tests", "MoaZip.Tests.exe", desktop, codecs)
            test("ui-tests", "MoaZip.UI.exe", desktop, codecs)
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
