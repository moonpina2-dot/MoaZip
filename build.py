"""Build portable x64 MoaZip and an independent Moa7z command-line package."""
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
VENDOR_HASHES = {
    "7zip/7z.dll": "aa5c209fe2eb088dc13532fa81b0c8e5d3837343a67688c9e5ff00b640e130d2",
    "libdeflate/libdeflate.dll": "a9b36be23b032c9b462bfa90fc46a34fe4c32617d86ce3a4d777968997913265",
    "zstd/libzstd.dll": "b6b5dde0f586616b7962ea53e47473e90f22ec800c991b23357593e9410059e0",
}
ENGINE = ["MoaEngine.dll", "libdeflate.dll", "libdeflate-License.txt", "libzstd.dll", "zstd-License.txt"]
CLI = ["Moa7z.exe", "Moa7z.exe.config"]
GUI = ["MoaZip.exe", "MoaZip.exe.config", "7z.dll", "7-Zip-License.txt"]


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
        shutil.copytree(output, folder)
        subprocess.run([folder / executable], cwd=folder, check=True, timeout=180)


def test_independent(cli):
    with windows_folder() as work:
        for name in ENGINE + CLI:
            shutil.copyfile(cli / name, work / name)

        def run(*args):
            subprocess.run([work / "Moa7z.exe", *args], cwd=work, check=True, timeout=60, stdout=subprocess.PIPE)

        source = work / "input"
        source.mkdir()
        data = b"abc" * 1200000 + os.urandom(1024 * 1024)
        (source / "test.bin").write_bytes(data)
        for kind in ("7z", "moa"):
            name = "test." + kind
            run("a", name, "input")
            run("l", name)
            run("t", name)
            run("x", name, "-o" + kind)
            if (work / kind / "test/input/test.bin").read_bytes() != data:
                raise SystemExit("Independent CLI data mismatch for " + kind)
            print("PASS  Moa7z a/l/t/x without 7z.dll - " + kind)


def bundle(name, sources, guide):
    target = DIST / name
    target.mkdir(parents=True, exist_ok=True)
    for path in sources:
        shutil.copyfile(path, target / path.name)
    text = (ROOT / "docs" / guide).read_text(encoding="utf-8")
    (target / "Start.txt").write_bytes(text.replace("\n", "\r\n").encode("utf-8-sig"))
    package = DIST / f"{name}-{VERSION}-win-x64.zip"
    with ZipFile(package, "w", ZIP_DEFLATED, compresslevel=9) as archive:
        for filename in [path.name for path in sources] + ["Start.txt"]:
            archive.write(target / filename, name + "/" + filename)
    with ZipFile(package) as archive:
        if archive.testzip() is not None:
            raise SystemExit("Release ZIP check failed")
    print(package, hashlib.sha256(package.read_bytes()).hexdigest())


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--test", action="store_true", help="Run Windows core, UI and CLI tests (Windows or WSL)")
    args = parser.parse_args()
    for path, digest in VENDOR_HASHES.items():
        if hashlib.sha256((ROOT / "vendor" / path).read_bytes()).hexdigest() != digest:
            raise SystemExit(f"Unexpected vendor/{path}. Check the bundled engine version.")
    gui, cli = build("src"), build("cli")
    if args.test:
        test("tests", "MoaZip.Tests.exe")
        test("ui-tests", "MoaZip.UI.exe")
        test_independent(cli)
    common = [cli / name for name in CLI + ENGINE]
    bundle("MoaZip", [gui / name for name in GUI] + common, "Start.txt")
    bundle("Moa7z", common, "CLI.txt")


if __name__ == "__main__":
    main()
