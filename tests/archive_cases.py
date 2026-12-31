"""Independent file-format fixtures and data checks for the packaged Windows executable."""
import binascii
import hashlib
import io
import lzma
import os
import random
import shutil
import struct
import subprocess
from zipfile import ZipFile, ZIP_DEFLATED

MIB = 1024 * 1024


def crc(data):
    return struct.pack("<I", binascii.crc32(data))


def number(value):
    # 7Z unsigned integer. Use the short form or all eight following bytes.
    if value < 128:
        return bytes([value])
    return b"\xff" + struct.pack("<Q", value)


def solid_fixture(files, resets=True, wrong_crc=None):
    """Create a solid LZMA2 archive with optional resets and an LZMA1 header."""
    names = b"".join(s.encode("utf-16le") + b"\0\0" for s in files)
    parts = list(files.values())
    raw_size = sum(map(len, parts))
    lz2 = [dict(id=lzma.FILTER_LZMA2, preset=0, dict_size=MIB)]
    compressed = bytearray()
    # Ensure reset positions do not necessarily match individual file boundaries.
    compressor = lzma.LZMACompressor(format=lzma.FORMAT_RAW, filters=lz2)
    for content in parts:
        for pos in range(0, len(content), 2*MIB):
            compressed += compressor.compress(content[pos:pos+2*MIB])
            if resets and pos:
                compressed += compressor.flush()[:-1]
                compressor = lzma.LZMACompressor(format=lzma.FORMAT_RAW, filters=lz2)
    compressed += compressor.flush()
    # PackInfo, UnpackInfo and SubStreamsInfo. Each file has its own CRC.
    checksums = bytearray(b"".join(map(crc, parts)))
    if wrong_crc is not None:
        checksums[4 * wrong_crc] ^= 1
    header = (b"\x01\x04\x06\x00\x01\x09" + number(len(compressed)) +
              b"\x00\x07\x0b\x01\x00\x01\x21\x21\x01\x10\x0c" + number(raw_size) +
              b"\x00\x08\x0d" + number(len(parts)) + b"\x09" +
              b"".join(number(len(p)) for p in parts[:-1]) +
              b"\x0a\x01" + checksums + b"\0\0\x05" + number(len(parts)) +
              b"\x19\x02\0\0\x11" + number(len(names)+1) + b"\0" + names +
              b"\x14" + number(2+8*len(parts)) + b"\x01\x00" +
              struct.pack("<Q", 133900000000000000)*len(parts) +
              b"\x15" + number(2+4*len(parts)) + b"\x01\x00" +
              struct.pack("<I", 32)*len(parts) + b"\0\0")
    lz1 = [dict(id=lzma.FILTER_LZMA1, dict_size=4096, lc=3, lp=0, pb=2)]
    coded = lzma.compress(header, format=lzma.FORMAT_RAW, filters=lz1)
    desc = (b"\x17\x06" + number(len(compressed)) + b"\x01\x09" + number(len(coded)) +
            b"\x00\x07\x0b\x01\x00\x01\x23\x03\x01\x01\x05\x5d\x00\x10\x00\x00\x0c" +
            number(len(header)) + b"\x0a\x01" + crc(header) + b"\0\0")
    end = struct.pack("<QQ", len(compressed)+len(coded), len(desc)) + crc(desc)
    return b"7z\xbc\xaf\x27\x1c\x00\x04" + crc(end) + end + compressed + coded + desc


def check_files(folder, source):
    actual = {p.relative_to(folder).as_posix() for p in folder.rglob("*") if p.is_file()}
    if actual != set(source):
        raise RuntimeError(f"Unexpected restored names: {actual}")
    for name, data in source.items():
        digest = hashlib.sha256()
        with (folder / name).open("rb") as stream:
            for chunk in iter(lambda: stream.read(MIB), b""):
                digest.update(chunk)
        if hashlib.sha256(data).digest() != digest.digest():
            raise RuntimeError("SHA-256 mismatch in " + name)


def windowed_case(work, run, managed):
    # Two independent multi-MiB Zstd frames with 512 KiB windows. Build
    # RLE blocks directly so that changes in the encoder cannot skip this case.
    content = bytearray()
    archive = bytearray(b"MOA\x1a\x01\0\r\n")
    index = bytearray(struct.pack("<II", 1, 2))
    for count in (25, 41):
        sizes = [128 * 1024] * count + [count]
        frame = bytearray(b"\x28\xb5\x2f\xfd\x80\x48" + struct.pack("<I", sum(sizes)))
        raw = bytearray()
        for i, size in enumerate(sizes):
            frame += ((size << 3) | 2 | (i == count)).to_bytes(3, "little")
            frame.append(i)
            raw += bytes([i]) * size
        index += struct.pack("<II", len(raw), len(frame)) + crc(raw)
        content += raw
        archive += frame
    last = len(archive) - 1
    index += struct.pack("<BQQI", 0, len(content), 0, 8) + b"runs.bin"
    archive += index + struct.pack("<II", len(index), len(index)) + crc(index) + b"MOA!"
    path = work / "frames.moa"
    path.write_bytes(archive)
    managed("t", path.name)
    run("t", path.name)
    run("x", path.name, "-oframes-out")
    check_files(work / "frames-out/frames", {"runs.bin": content})
    shutil.rmtree(work / "frames-out")
    archive[last] ^= 1
    path.write_bytes(archive)
    run("t", path.name, expected=2)
    run("x", path.name, "-oframes-out", expected=2)
    if list((work / "frames-out").glob("*")):
        raise RuntimeError("A damaged Zstd frame was published")
    print("PASS  Streaming MOA frames, partial last chunks and rollback")


def stored_cases(work, run, managed):
    # Exercise whole-block verification and disjoint output writes. A
    # damaged last slice must not publish even the intact first 8 MiB.
    data = random.Random(8271).randbytes(9 * MIB + 31)
    source = work / "원본.bin"
    source.write_bytes(data)
    archive = work / "stored.moa"
    run("a", "-mx=0", archive.name, source.name)
    managed("t", archive.name)
    run("x", archive.name, "-ostore-out")
    check_files(work / "store-out/stored", {source.name: data})
    shutil.rmtree(work / "store-out")
    with archive.open("r+b") as stream:
        stream.seek(8 + len(data) - 9)
        stream.write(bytes([data[-9] ^ 0x40]))
    run("t", archive.name, expected=2)
    run("x", archive.name, "-ostore-out", expected=2)
    if list((work / "store-out").glob("*")):
        raise RuntimeError("A partial uncompressed block was published")
    print("PASS  Stored MOA large spans, read-back and rollback")

    files = {"whole": 1767225601_000000000, "fraction": 1767225602_123456700}
    for name, stamp in files.items():
        item = work / name
        item.write_bytes(name.encode())
        os.utime(item, ns=(stamp, stamp))
        if os.name != "nt" and item.stat().st_mtime_ns != stamp:
            # Some WSL mounts round utime to whole seconds on Windows files.
            ticks = stamp // 100 + 116444736000000000
            subprocess.run(["powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                            f"[IO.File]::SetLastWriteTimeUtc('{name}', [DateTime]::FromFileTimeUtc({ticks}))"],
                           cwd=work, check=True, timeout=15)
        if item.stat().st_mtime_ns != stamp:
            raise RuntimeError("The test folder did not retain the source timestamp")
    run("a", "times.zip", *files)
    managed("t", "times.zip")
    with ZipFile(work / "times.zip") as z:
        if z.getinfo("whole").extra != struct.pack("<HHBI", 0x5455, 5, 1, 1767225601):
            raise RuntimeError("Missing portable timestamp")
        if not z.getinfo("fraction").extra.startswith(struct.pack("<HH", 10, 32)):
            raise RuntimeError("Lost NTFS timestamp")
    run("x", "times.zip", "-otime-out")
    for name, stamp in files.items():
        if (work / "time-out/times" / name).stat().st_mtime_ns != stamp:
            raise RuntimeError("Timestamp changed for " + name)
    print("PASS  Whole-second and fractional ZIP timestamps")


def descriptor_cases(work, run):
    class Pipe(io.BytesIO):
        def seek(self, *args):
            raise io.UnsupportedOperation("not seekable")

    stream = Pipe()
    files = {"빈 파일.txt": b"", "a/one.txt": b"log data" * 4000, "b/two": b"last"}
    with ZipFile(stream, "w", ZIP_DEFLATED) as archive:
        archive.comment = b"archive with descriptors"
        for name, data in files.items():
            archive.writestr(name, data)
    source = work / "stream.zip"
    source.write_bytes(stream.getvalue())
    if b"MoaEngine" not in run("l", source.name):
        raise RuntimeError("The native reader did not handle a streaming ZIP.")
    run("x", source.name, "-ostream-out")
    check_files(work / "stream-out/stream", files)
    damaged = bytearray(stream.getvalue())
    damaged[damaged.index(b"PK\x07\x08")+4] ^= 1
    source.write_bytes(damaged)
    run("t", source.name, expected=2)
    print("PASS  Streaming ZIP descriptors, empty Deflate, comments and damage")


def solid_cases(work, run):
    for size, resets in ((7, True), (99, True), (33, False)):
        files = {"앞.txt": b"first\n"*71, "sub/report.bin": b"0123456789abcdef"*(size*MIB//16)+b"end",
                 "end.txt": b"last"*51}
        source = work / "solid.7z"
        content = solid_fixture(files, resets)
        source.write_bytes(content)
        if b"MoaEngine" not in run("l", source.name):
            raise RuntimeError("The accelerated solid reader did not open the compressed header.")
        run("t", source.name)
        run("x", source.name, "-osolid-out")
        check_files(work / "solid-out/solid", files)
        shutil.rmtree(work / "solid-out")
        damaged = bytearray(content)
        damaged[56] ^= 1
        source.write_bytes(damaged)
        run("x", source.name, "-osolid-out", expected=2)
        if list((work / "solid-out").glob("*")):
            raise RuntimeError("Damaged solid output was published.")
        if not resets:
            # Fail in the writer both while the decoder is busy and after
            # it submitted the final buffer. Neither may publish any files.
            for index in (0, 2):
                source.write_bytes(solid_fixture(files, resets, wrong_crc=index))
                run("x", source.name, "-osolid-out", expected=2)
                if list((work / "solid-out").glob("*")):
                    raise RuntimeError("An error from the solid writer was lost")
            print("PASS  Early and final solid writer errors with rollback")
        source.unlink()
        print(f"PASS  Solid 7Z, compressed header and rollback - {size} MiB")


def block_cases(work, run, managed):
    folder = work / "segments"
    folder.mkdir()
    rng = random.Random(20261231)
    rows = b"".join((f"event={j:07} machine={j%302:03} sample={rng.getrandbits(72):018x} "
                     f"count={rng.randrange(1000000)} response=normal\n").encode() for j in range(48000))
    pattern = b"\0\0\xff\xff\0\0\0\xff\xff"
    mixed = b"".join(rng.randbytes(MIB) if i in (0, 3, 4, 7) else b"X"*MIB for i in range(8))
    files = {
        "rows.txt": rows, "copy.txt": rows,
        "before": b"7"*(MIB//2-1), "on": b"9"*(MIB//2), "after": b"8"*(MIB//2+1),
        "미만.txt": b"a"*(2*MIB-1), "경계.bin": rng.randbytes(2*MIB),
        "초과.bin": rng.randbytes(2*MIB+1),
        "mixed.bin": b"abcde"*500000 + rng.randbytes(3*MIB) + pattern*190000,
        "alternating.bin": mixed,
        "zero": b"",
    }
    for name, data in files.items():
        (folder / name).write_bytes(data)
    for ext in ("zip", "7z", "moa"):
        for mode in ([], ["-mx=9"]):
            name = "boundaries." + ext
            run("a", *mode, name, folder.name)
            run("t", name)
            # Force the independent managed compatibility reader too.
            managed("t", name)
            run("x", name, "-osplit-out")
            check_files(work / "split-out/boundaries/segments", files)
            if ext == "zip":
                with ZipFile(work / name) as archive:
                    if archive.getinfo("segments/alternating.bin").compress_size > 5*MIB:
                        raise RuntimeError("Compressed data hid long runs of compressible data.")
                    for path, data in files.items():
                        if archive.read("segments/" + path) != data:
                            raise RuntimeError("Python ZIP decoder disagrees for " + path)
            shutil.rmtree(work / "split-out")
            (work / name).unlink()
            print("PASS  Block boundaries, stored spans and independent decode -", ext, *mode)
