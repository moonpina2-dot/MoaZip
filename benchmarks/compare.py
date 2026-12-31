"""Compare Windows 7-Zip and Moa7z on generated data, checking every extraction.

Examples (from a Windows terminal):
    python benchmarks/compare.py --7z C:\\tools\\7z.exe --moa C:\\tools\\Moa7z.exe --dataset speed
    python benchmarks/compare.py --dataset size --report backups.json

The speed test alternates run order. The redundancy test compares sizes and
defaults to one run because 480 MiB of random bytes is expensive to recompress.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import random
import shutil
import statistics
import subprocess
import tempfile
import time


MIB = 1 << 20
SEED = 416273
FIXED_MTIME = 1767225600


def logs(folder):
    """Eight independent JSONL request logs, each ending on a record boundary."""
    services = ("catalog", "cart", "orders", "shipping", "search", "profile", "inventory", "billing")
    regions = ("ap-northeast-2", "eu-central-1", "us-west-2")
    for i, service in enumerate(services):
        rng = random.Random(SEED + i)
        stamp = FIXED_MTIME * 1000
        total = 0
        with (folder / (service + ".jsonl")).open("wb") as stream:
            while total < 8 * MIB:
                stamp += rng.randrange(1, 400)
                record = {
                    "time_ms": stamp,
                    "service": service,
                    "region": rng.choice(regions),
                    "trace_id": "%032x" % rng.getrandbits(128),
                    "user": rng.randrange(1000000),
                    "method": rng.choice(("GET", "GET", "GET", "POST", "PUT")),
                    "path": "/v1/%s/%s" % (service, rng.randrange(50000)),
                    "status": rng.choice((200, 200, 200, 200, 201, 204, 304, 400, 404, 503)),
                    "latency_us": rng.randrange(100, 400000),
                    "bytes": rng.randrange(20, 100000),
                    "cache": rng.choice(("hit", "miss", "bypass")),
                }
                line = json.dumps(record, separators=(",", ":")).encode("ascii") + b"\n"
                total += stream.write(line)


def backups(folder):
    """One incompressible backup duplicated verbatim under twelve names."""
    rng = random.Random(SEED)
    first = folder / "snapshot-01.bin"
    with first.open("wb") as stream:
        for _ in range(40):
            stream.write(rng.getrandbits(MIB * 8).to_bytes(MIB, "little"))
    for i in range(2, 13):
        shutil.copyfile(first, folder / ("snapshot-%02d.bin" % i))


def manifest(folder):
    result = {}
    for path in sorted(folder.rglob("*")):
        if path.is_file():
            digest = hashlib.sha256()
            with path.open("rb") as stream:
                for block in iter(lambda: stream.read(MIB), b""):
                    digest.update(block)
            result[path.relative_to(folder).as_posix()] = (path.stat().st_size, digest.hexdigest())
    return result


def execute(work, command):
    start = time.perf_counter_ns()
    process = subprocess.run(
        command, cwd=work, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT, creationflags=getattr(subprocess, "CREATE_NO_WINDOW", 0),
    )
    elapsed_ms = (time.perf_counter_ns() - start) / 1e6
    if process.returncode:
        message = process.stdout.decode("utf-8", errors="replace")[-3000:]
        raise RuntimeError(f"{command} exited with code {process.returncode}\n{message}")
    return round(elapsed_ms, 3)


def measure(work, expected, variant, seven):
    label, executable, switches, extension = variant
    archive = work / ("result." + extension)
    extracted = work / "verify"
    create = execute(work, [executable, "a", *switches, archive.name, "corpus"])
    size = archive.stat().st_size
    if size <= 0:
        raise RuntimeError(f"{label} created an empty archive")
    extract = execute(work, [executable, "x", archive.name, "-o" + extracted.name])
    actual = manifest(extracted)
    # Moa7z adds a directory named after the archive inside the output path.
    prefix = archive.stem + "/"
    if executable != seven and all(name.startswith(prefix) for name in actual):
        actual = {name[len(prefix):]: value for name, value in actual.items()}
    if actual != expected:
        mismatch = sorted(k for k in set(expected) | set(actual) if actual.get(k) != expected.get(k))
        raise RuntimeError(f"{label}: extracted paths, lengths or SHA-256 differ: {mismatch[:5]}")
    if label == "moa-7z":
        execute(work, [seven, "t", archive.name])  # Independent, outside measured durations.
    shutil.rmtree(extracted)
    archive.unlink()
    return {"create_ms": create, "extract_ms": extract, "archive_bytes": size}


def benchmark(dataset, args):
    size_test = dataset == "size"
    trials = args.size_trials if size_test else args.trials
    variants = [("7z-default", args.seven, ["-t7z"], "7z")]
    if not size_test:
        variants.extend([
            ("7z-mx1", args.seven, ["-t7z", "-mx=1"], "7z"),
            ("moa-7z", args.moa, [], "7z"),
            ("moa-turbo", args.moa, [], "moa"),
        ])
    variants.append(("moa-max", args.moa, ["-mx=9"], "moa"))

    with tempfile.TemporaryDirectory(prefix="MoaCompare-", dir=args.temp_root) as tmp:
        work = Path(tmp)
        folder = work / "corpus"
        folder.mkdir()
        print(f"Generating {dataset} data...", flush=True)
        (backups if size_test else logs)(folder)
        for path in [*folder.iterdir(), folder]:
            os.utime(path, (FIXED_MTIME, FIXED_MTIME))
        # Read the same corpus once before trials, regardless of program order.
        expected = {"corpus/" + name: value for name, value in manifest(folder).items()}
        raw = sum(size for size, _ in expected.values())
        print(f"{dataset}: {len(expected)} files, {raw:,} bytes", flush=True)
        results = {variant[0]: [] for variant in variants}
        for i in range(0 if size_test else -1, trials):
            ordered = variants if i <= 0 or i % 2 == 0 else reversed(variants)
            for variant in ordered:
                label = variant[0]
                iteration = "warm-up" if i < 0 else f"{i + 1}/{trials}"
                print(f"  {iteration} {label:12s}", end=" ", flush=True)
                row = measure(work, expected, variant, args.seven)
                if i >= 0:
                    results[label].append(row)
                print(f"create {row['create_ms']:,.3f} ms, extract {row['extract_ms']:,.3f} ms, "
                      f"{row['archive_bytes']:,} bytes, verified", flush=True)

    print(f"\n{dataset} medians over {trials} run(s)")
    summary = {}
    for label, records in results.items():
        medians = {key: statistics.median(row[key] for row in records) for key in records[0]}
        summary[label] = medians
        default = summary["7z-default"]
        print(f"  {label:12s} {medians['archive_bytes']:,.0f} bytes "
              f"({medians['archive_bytes'] / raw:.2%} of input), "
              f"create {medians['create_ms']:,.3f} ms, extract {medians['extract_ms']:,.3f} ms")
        if label != "7z-default" and not size_test:
            print(f"    speed relative to 7z-default: create "
                  f"{default['create_ms'] / medians['create_ms']:.2f}x, "
                  f"extract {default['extract_ms'] / medians['extract_ms']:.2f}x")
    return {
        "seed": SEED, "source_bytes": raw, "source_manifest": expected,
        "trials": trials, "excluded_warmups": 0 if size_test else 1,
        "runs": results, "medians": summary,
        "verified": "Each extraction matched all file paths, byte lengths and SHA-256 digests.",
    }


def main():
    parser = argparse.ArgumentParser(description="Verify and benchmark Windows 7-Zip and Moa7z.")
    parser.add_argument("--7z", "--sevenzip", dest="seven", default="7z.exe", help="Path to 7z.exe")
    parser.add_argument("--moa", "--moa7z", default="Moa7z.exe", help="Path to Moa7z.exe")
    parser.add_argument("--dataset", choices=("speed", "size", "all"), default="all",
                        help="speed: eight JSONL logs; size: twelve copies of a 40 MiB random file")
    parser.add_argument("--trials", type=int, default=3, help="Trials per speed variant (default: 3)")
    parser.add_argument("--size-trials", type=int, default=1, help="Trials per size variant (default: 1)")
    parser.add_argument("--temp-root", type=Path, help="Directory for temporary input and output")
    parser.add_argument("--report", type=Path, help="Optional JSON report, including every trial")
    args = parser.parse_args()
    if args.trials <= 0 or args.size_trials <= 0:
        parser.error("Both trial counts must be positive.")
    for attr in ("seven", "moa"):
        value = getattr(args, attr)
        resolved = shutil.which(value)
        if not resolved:
            parser.error(f"Executable not found: {value}")
        setattr(args, attr, str(Path(resolved).resolve()))
    report = {"windows": platform.platform(), "python": platform.python_version(),
              "logical_processors": os.cpu_count(), "datasets": {}}
    for dataset in (("speed", "size") if args.dataset == "all" else (args.dataset,)):
        report["datasets"][dataset] = benchmark(dataset, args)
        if args.report:
            args.report.write_text(json.dumps(report, indent=2) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
