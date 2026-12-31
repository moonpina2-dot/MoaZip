"""Time complete Windows CLI runs from two or more MoaZip releases.

Example:
    python benchmarks/versions.py --app 1.1=old/Moa7z.exe --app 1.2=previous/MoaZip.exe \
        --app 1.3=dist/MoaZip.exe --suite logs single tree binary --report results.json

Except in 'legacy', each sample creates its own archive. All samples extract
to a new directory. 'legacy' compares reading the same file from the first app.
"""
import argparse
import ctypes
from ctypes import wintypes
import hashlib
from pathlib import Path
import json
import os
import platform
import random
import shutil
import statistics
import subprocess
import tempfile
import time

from compare import MIB, SEED, FIXED_MTIME, logs, backups, manifest, measure, execute

KINDS = ("7z", "moa", "zip")
SUITES = ("logs", "single", "tree", "binary", "mixed", "copies", "levels", "maximum", "legacy")


class MemoryCounters(ctypes.Structure):
    _fields_ = [
        ("cb", wintypes.DWORD), ("page_faults", wintypes.DWORD),
        ("peak_working_set", ctypes.c_size_t), ("working_set", ctypes.c_size_t),
        ("quotas_and_pagefile", ctypes.c_size_t * 6),
    ]


def timed(metrics):
    # Get the lifetime high-water mark from the process handle after exit.
    # Periodic sampling can miss spikes in short-lived tools.
    query = ctypes.WinDLL("psapi", use_last_error=True).GetProcessMemoryInfo
    query.argtypes = (wintypes.HANDLE, ctypes.POINTER(MemoryCounters), wintypes.DWORD)
    query.restype = wintypes.BOOL

    def run(work, command):
        name = {"a": "create", "x": "extract", "t": "test", "l": "list"}[command[1]]
        start = time.perf_counter_ns()
        with subprocess.Popen(command, cwd=work, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                              stderr=subprocess.STDOUT, creationflags=subprocess.CREATE_NO_WINDOW) as process:
            output = process.communicate()[0]
            elapsed = time.perf_counter_ns() - start
            if process.returncode:
                raise RuntimeError(f"{command} failed\n" + output.decode("utf-8", errors="replace")[-2000:])
            counters = MemoryCounters()
            counters.cb = ctypes.sizeof(counters)
            if not query(int(process._handle), ctypes.byref(counters), counters.cb):
                raise ctypes.WinError(ctypes.get_last_error())
            metrics[name + "_peak_working_set"] = counters.peak_working_set
        return round(elapsed / 1e6, 3)

    return run


def make_input(root, name):
    src = root / "corpus"
    src.mkdir()
    rng = random.Random(SEED)
    if name == "copies":
        backups(src)
    elif name == "tree":
        # A tree of UTF-8 text files and four incompressible binary files.
        for i in range(1000):
            parent = src / ("그룹-%02d" % (i % 20))
            parent.mkdir(exist_ok=True)
            content = [f"{i:04d}  문서 {j}  {rng.randrange(100000):05d}  application events\n"
                       for j in range(128)]
            (parent / f"item-{i:04d}.txt").write_bytes("".join(content).encode("utf8"))
        for i in range(4):
            (src / f"{i}.bin").write_bytes(rng.randbytes(MIB))
    elif name == "binary":
        for i in range(8):
            (src / f"{i}.bin").write_bytes(rng.randbytes(8*MIB))
    elif name == "mixed":
        # Plain UTF-8 text and tabular data, a dense binary, and a file
        # whose compressibility changes within a single member.
        with (src / "업무 기록.txt").open("wb") as notes, (src / "집계.csv").open("wb") as table:
            for i in range(80000):
                notes.write((f"{i:05}  자료 {i % 137}번을 정리하고 다음 회의에서 변경 내용을 확인합니다.\r\n").encode())
                table.write(f"{i},{i % 53},{rng.randrange(10**7)},{rng.randrange(10**7)},{i // 10}\r\n".encode())
        (src / "사진.bin").write_bytes(rng.randbytes(4*MIB))
        with (src / "디스크.img").open("wb") as image:
            for _ in range(8):
                image.write(rng.randbytes(256*1024))
                image.write(bytes(256*1024))
    else:
        logs(src)
        if name == "levels":
            for path in src.iterdir():
                with path.open("r+b") as stream:
                    stream.truncate(256*1024)
        elif name == "single":
            paths = sorted(src.iterdir())
            with (src / "requests.jsonl").open("wb") as stream:
                for path in paths:
                    with path.open("rb") as part:
                        shutil.copyfileobj(part, stream)
                    path.unlink()
    for path in [*src.rglob("*"), src]:
        os.utime(path, (FIXED_MTIME, FIXED_MTIME))
    return {"corpus/"+k: v for k, v in manifest(src).items()}


def variants(name, formats):
    for extension in formats:
        if name == "maximum":
            if extension == "moa":
                yield "moa-mx9", extension, ["-mx=9"]
        elif name == "levels":
            for level in (0, 1, 5, 9):
                yield extension+f"-mx{level}", extension, [f"-mx={level}"]
        elif name != "copies" or extension == "moa":
            yield extension, extension, []
            if name == "copies":
                yield "moa-mx9", extension, ["-mx=9"]
            if name == "legacy" and extension == "7z":
                for level in (1, 5):
                    yield f"7z-mx{level}", extension, [f"-mx={level}"]


def read_legacy(root, expected, path, archive, run):
    stats = {"archive_bytes": archive.stat().st_size}
    for name, cmd in (("list", "l"), ("test", "t"), ("extract", "x")):
        extra = ["-overify"] if cmd == "x" else []
        stats[name + "_ms"] = run(root, [path, cmd, archive.name, *extra])
    if manifest(root / "verify") != {f"{archive.stem}/" + k: v for k, v in expected.items()}:
        raise RuntimeError(f"{path}: legacy extraction mismatch")
    shutil.rmtree(root / "verify")
    return stats


def benchmark(args, apps, name):
    with tempfile.TemporaryDirectory(prefix="MoaVersions-", dir=args.temp_root) as tmp:
        root = Path(tmp)
        expected = make_input(root, name)
        raw = sum(row[0] for row in expected.values())
        print(f"{name}  {len(expected)} files, {raw:,} bytes", flush=True)
        results = {}
        for variant, ext, options in variants(name, args.formats):
            samples = {version: [] for version, _ in apps}
            if name == "legacy":
                archive = root / ("reference." + ext)
                execute(root, [apps[0][1], "a", *options, archive.name, "corpus"])
            for i in range(-1, args.trials):
                # Rotate the first executable for each measured round.
                start = max(i, 0) % len(apps)
                order = apps[start:] + apps[:start]
                for version, path in order:
                    metrics = {}
                    if name == "legacy":
                        row = read_legacy(root, expected, path, archive, timed(metrics))
                    else:
                        row = measure(root, expected, (version, path, options, ext), None, timed(metrics))
                    row.update(metrics)
                    if i >= 0:
                        samples[version].append(row)
            if name == "legacy":
                archive.unlink()
            summary = {}
            for version, values in samples.items():
                medians = {key: statistics.median(r[key] for r in values) for key in values[0]}
                first = "list_ms" if name == "legacy" else "create_ms"
                print(f"  {variant:12s} {version:7s}  {medians[first]:9.3f} ms"
                      f"  {medians['extract_ms']:9.3f} ms  {medians['archive_bytes']:12,.0f} bytes",
                      flush=True)
                summary[version] = {"medians": medians, "runs": values}
            results[variant] = summary
        return {"files": len(expected), "source_bytes": raw, "measurements": results}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--app", metavar="LABEL=EXE", action="append", required=True)
    parser.add_argument("--suite", nargs="+", choices=SUITES, default=["logs"])
    parser.add_argument("--formats", nargs="+", choices=KINDS, default=list(KINDS))
    parser.add_argument("--trials", type=int, default=3)
    parser.add_argument("--temp-root", type=Path, default=Path.cwd(),
                        help="Parent for disposable data (default: current directory, outside Windows Temp)")
    parser.add_argument("--report", type=Path, required=True)
    args = parser.parse_args()
    if args.trials < 1 or os.name != "nt":
        parser.error("Run on Windows with a positive number of trials.")
    apps = []
    for app in args.app:
        label, _, path = app.partition("=")
        if not label or not Path(path).is_file() or any(k == label for k, _ in apps):
            parser.error(f"Invalid application or duplicate label: {label}")
        exe = str(Path(path).resolve())
        execute(Path.cwd(), [exe, "--version"])
        apps.append((label, exe))
    report = {
        "windows": platform.platform(), "processors": os.cpu_count(), "python": platform.python_version(),
        "executables": {
            label: {"name": Path(path).name, "bytes": Path(path).stat().st_size,
                    "sha256": hashlib.sha256(Path(path).read_bytes()).hexdigest()}
            for label, path in apps
        },
        "seed": SEED, "trials": args.trials, "excluded_warmups": 1,
        "verified": "Each extraction matched the original file paths, lengths and SHA-256 values.",
        "working_set": "PeakWorkingSetSize of each Windows CLI process in bytes, including startup.",
        "legacy_creator": apps[0][0] if "legacy" in args.suite else None,
        "suites": {},
    }
    for name in args.suite:
        report["suites"][name] = benchmark(args, apps, name)
        args.report.write_text(json.dumps(report, indent=2)+"\n", encoding="utf8")


if __name__ == "__main__":
    main()
