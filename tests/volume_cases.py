"""Build foreign archive layouts without invoking the application's own writers."""
import binascii
import bz2
import io
import lzma
import random
import struct
import zlib
from zipfile import ZipFile


def u32(n):
    return struct.pack("<I", n)


def crc(data):
    return binascii.crc32(data)


def raw(data):
    encoder = zlib.compressobj(6, zlib.DEFLATED, -15)
    return encoder.compress(data) + encoder.flush()


def zip_entry(name, value, disk=0, offset=0, extra=b"", flags=0, wide=False):
    # The local header and the central record use different ZIP64 field lists.
    packed = raw(value)
    common = struct.pack("<5H3I", 45 if wide else 20, flags, 8, 0, 0x5021, crc(value), len(packed), len(value))
    local = b"PK\x03\x04" + common + struct.pack("<HH", len(name), len(extra)) + name + extra + packed
    if wide:
        extra += struct.pack("<HHQI", 1, 12, offset, disk)
        offset, disk = 0xffffffff, 0xffff
    entry = b"PK\x01\x02\x2d\x00" + common + struct.pack(
        "<5H2I", len(name), len(extra), 0, disk, 0, 0, offset) + name + extra
    return local, entry


def end_record(disk, count, start, size, wide=False):
    comment = b"split example PK\x05\x06"
    directory = disk - 1 if disk else 0
    prefix = b""
    if wide:
        prefix = struct.pack("<IQHHIIQQQQ", 0x06064b50, 44, 45, 45, disk, directory, 1, count, size, start)
        prefix += struct.pack("<IIQI", 0x07064b50, disk, size - start, disk + 1)
        disk = directory = count = 0xffff
        size = start = 0xffffffff
    return prefix + struct.pack("<I4H2IH", 0x06054b50, disk, directory, 1, count,
                                size, start, len(comment)) + comment


def inspect_output(work, run, file, folder, expected, *options):
    run("x", *options, file, "-o" + folder)
    dirs = list((work / folder).iterdir())
    assert len(dirs) == 1 and dirs[0].is_dir(), dirs
    result = {p.relative_to(dirs[0]).as_posix(): p.read_bytes() for p in dirs[0].rglob("*") if p.is_file()}
    assert result == expected, (file, list(result), list(expected))


def refuse(work, run, file, folder, contains=""):
    message = run("x", file, "-o" + folder, expected=2).decode("utf-8")
    assert contains in message, message
    assert not list((work / folder).glob("*")), f"partial result in {folder}"


def unicode_extra(name, text, stale=False):
    value = b"\x01" + u32(crc(name) ^ int(stale)) + text.encode()
    return struct.pack("<HH", 0x7075, len(value)) + value


def zip_cases(work, run):
    data = random.Random(71).randbytes(155611)
    expected = {"한글 자료.dat": data, "폴더/📦.txt": "두 번째".encode()}
    for wide, base, last, part in [(False, "span", "zip", "z"), (True, "wide", "zip", "z"),
                                    (False, "winzip", "zipx", "zx")]:
        first, second = list(expected)
        l1, c1 = zip_entry(first.encode("cp949"), expected[first], offset=4, wide=wide)
        l2, c2 = zip_entry(second.encode(), expected[second], 2, len(l1) - 110000, flags=0x800, wide=wide)
        # Split through deflated bytes, then between two central entries.
        chunks = [b"PK\x07\x08" + l1[:51000], l1[51000:110000], l1[110000:] + l2, c1, c2]
        chunks[-1] += end_record(4, 2, 0, len(c1 + c2))
        if wide:
            # ZIP64 locator is relative to the final disk.
            trailer = bytearray(end_record(4, 2, 0, len(c1 + c2), True))
            struct.pack_into("<Q", trailer, 64, len(c2))
            chunks[-1] = c2 + trailer
        paths = [f"{base}.{part}{i:02}" for i in range(1, 5)] + [f"{base}.{last}"]
        for path, chunk in zip(paths, chunks):
            (work / path).write_bytes(chunk)
        for i, path in enumerate(paths):
            output = run("l", path).decode("utf-8")
            assert first in output and second.replace("/", "\\") in output
            run("t", path)
            inspect_output(work, run, path, f"{base}-out{i}", expected)
        (work / paths[1]).unlink()
        refuse(work, run, paths[2], base + "-partial", paths[1])
        (work / paths[1]).write_bytes(bytes([chunks[1][0] ^ 1]) + chunks[1][1:])
        refuse(work, run, paths[0], base + "-crc")
        (work / paths[-1]).unlink()
        refuse(work, run, paths[0], base + "-last", paths[-1])
        print(f"PASS  {base} 5 entry points, split directory, Unicode, missing parts, damaged payload and rollback")

    for seq, (name, flags, text, extra, options) in enumerate([
        ("가을.txt".encode("cp949"), 0, "가을.txt", b"", []),
        ("봄날.txt".encode("cp949"), 0x800, "봄날.txt", b"", []),
        ("자료📦.txt".encode(), 0, "자료📦.txt", b"", []),
        (b"name.txt", 0, "모아집.txt", unicode_extra(b"name.txt", "모아집.txt"), []),
        (b"safe.txt", 0, "safe.txt", unicode_extra(b"safe.txt", "../stale", True), []),
        ("小さい.txt".encode("cp932"), 0, "小さい.txt", b"", ["--encoding=932"]),
        ("中文简体.txt".encode("gbk"), 0, "中文简体.txt", b"", ["--encoding=936"]),
        ("café.txt".encode("cp437"), 0, "café.txt", b"", ["--encoding=437"]),
        (("원본/" + "모아집".encode().decode("cp1252") + ".txt").encode(),
         0x800, "원본/모아집.txt", b"", ["--encoding=repair"]),
        (("새 폴더/한글_" + "모아집".encode().decode("cp1252") + "_📦.txt").encode(),
         0x800, "새 폴더/한글_모아집_📦.txt", b"", ["--encoding=repair"])
    ]):
        local, entry = zip_entry(name, data, extra=extra, flags=flags)
        file = f"language-{seq}.zip"
        (work / file).write_bytes(local + entry + end_record(0, 1, len(local), len(entry)))
        assert text.replace("/", "\\") in run("l", *options, file).decode()
        inspect_output(work, run, file, f"lang-out{seq}", {text: data}, *options)
    local, entry = zip_entry(b"a.txt", data, extra=unicode_extra(b"a.txt", "../escape.txt"))
    (work / "escape.zip").write_bytes(local + entry + end_record(0, 1, len(local), len(entry)))
    refuse(work, run, "escape.zip", "denied")
    assert not (work / "escape.txt").exists()
    print("PASS  ZIP legacy names, Unicode Path CRC, mismatched UTF-8 flag, manual decoding, unsafe Unicode path")

    buf = io.BytesIO()
    with ZipFile(buf, "w") as z:
        z.writestr("과일 🍇.txt", data)
    blob = buf.getvalue()
    for suffixes in ([".z01", ".z02", ".zip"], [".zip.001", ".zip.002", ".zip.003"], [".001", ".002", ".003"]):
        for suffix, payload in zip(suffixes, (blob[:24312], blob[24312:98919], blob[98919:])):
            (work / ("sliced" + suffix)).write_bytes(payload)
        for suffix in suffixes:
            run("t", "sliced" + suffix)
    print("PASS  Byte-sliced ZIP including .zip.002 and bare .002")
    with ZipFile(buf, "a") as z:
        z.comment = b"comment containing a second PK\x05\x06" + bytes(18)
    blob = buf.getvalue()
    (work / "comment.zip").write_bytes(blob)
    inspect_output(work, run, "comment.zip", "comment", {"과일 🍇.txt": data})
    for final_bytes in (1, 19, 22, 41):
        base = "tail" + str(final_bytes)
        (work / (base + ".z001")).write_bytes(blob[:-final_bytes])
        (work / (base + ".zip")).write_bytes(blob[-final_bytes:])
        inspect_output(work, run, base + ".z001", base + "-selected", {"과일 🍇.txt": data})
        run("t", base + ".zip")
    print("PASS  ZIP comment signature and short final fragments including one byte")
    (work / "tail1.z01").write_bytes(b"other file")
    inspect_output(work, run, "tail1.z001", "explicit-padding", {"과일 🍇.txt": data})
    refuse(work, run, "tail1.z01", "other-padding")
    print("PASS  Keep the selected ZIP part when both .z01 and .z001 are present")


def field(tag, data, flags=0):
    return u32(tag) + bytes([flags]) + struct.pack("<I" if flags & 1 else "<H", len(data)) + data


STOP = u32(0x08e28222)


def prefix(i=0, n=0, solid=False):
    head = b"EGGA\x00\x01" + u32(100 + i) + bytes(4)
    if n:
        head += field(0x24f5a262, u32(99 + i if i > 1 else 0) + u32(101 + i if i < n else 0))
    if solid:
        head += field(0x24e5a060, b"")
    return head + STOP


def member(index, name, size, *, locale=0, folder=False, parent=None, link=False):
    raw_name = name.encode(f"cp{locale}" if locale else "utf-8")
    flags = (8 if locale else 0) | (16 if parent is not None else 0)
    info = u32(0x0a8591ac) + struct.pack("<BH", flags, len(raw_name))
    if locale:
        info += struct.pack("<H", locale)
    if parent is not None:
        info += u32(parent)
    info += raw_name
    info += field(0x2c86950b, bytes(8) + bytes([128 if folder else 8 if link else 0]))
    return struct.pack("<IIQ", 0x0a8590e3, index, size) + info + STOP


def block(data, method=1, bad=False):
    if method == 1:
        payload = raw(data)
    elif method == 2:
        payload = bz2.compress(data)
    elif method == 4:
        encoded = lzma.compress(data, format=lzma.FORMAT_ALONE)
        payload = bytes(4) + encoded[:5] + encoded[13:]
    else:
        payload = data
    return struct.pack("<IBBIII", 0x02b50c13, method, 0, len(data), len(payload), crc(data) ^ int(bad)) + STOP + payload


def alz_bzip(data):
    # Replace just the framing of Python's bzip2 blocks. Keep the original
    # compressed bitstream across byte boundaries as written by libbz2.
    payload = bz2.compress(data, 1)
    bits = format(int.from_bytes(payload, "big"), f"0{len(payload) * 8}b")
    mark = f"{0x314159265359:048b}"
    stop = f"{0x177245385090:048b}"
    blocks = bits[32:bits.rindex(stop)].split(mark)
    assert blocks[0] == "" and len(blocks) > 2
    body = "".join(f"{0x444c5a01:032b}" + block[33:] for block in blocks[1:]) + f"{0x444c5a02:032b}"
    body += "0" * (-len(body) % 8)
    encoded = int(body, 2).to_bytes(len(body) // 8, "big")
    name = "옛날 자료.txt".encode("cp949")
    return (b"ALZ\x01\x0a\x00\x00\x00" +
            struct.pack("<IHBI4BIII", 0x015a4c42, len(name), 32, 0, 64, 0, 1, 0, crc(data), len(encoded), len(data)) +
            name + encoded + b"CLZ\x01" + bytes(8) + b"CLZ\x02")


def egg_cases(work, run):
    a = "가을 오후".encode() * 1999
    b = random.Random(45).randbytes(151951)
    c = b"one" * 101
    expected = {"자료/목록.txt": a, "小さい.txt": b, "🎁.dat": c, "빈 파일": b""}
    fields = (member(0, "자료", 0, folder=True) +
              member(1, "목록.txt", len(a), locale=949, parent=0) +
              member(2, "小さい.txt", len(b), locale=932) +
              member(3, "🎁.dat", len(c)) + member(4, "빈 파일", 0))
    (work / "solid.egg").write_bytes(prefix(solid=True) + fields + block(a + b + c) + STOP)
    inspect_output(work, run, "solid.egg", "solid-eggs", expected)
    print("PASS  Solid EGG, parent references, UTF-8, CP949, Shift JIS, empty files")

    body = (member(0, "자료", 0, folder=True) + member(1, "목록.txt", len(a), locale=949, parent=0) +
            block(a[:2000], 0) + block(a[2000:], 4) +
            member(2, "小さい.txt", len(b), locale=932) + block(b, 1) +
            member(3, "🎁.dat", len(c)) + block(c, 2) + member(4, "빈 파일", 0) +
            field(0x04c63672, b"terminating comment", 1) + STOP)
    (work / "mixed.egg").write_bytes(prefix() + body)
    inspect_output(work, run, "mixed.egg", "mixed-eggs", expected)
    print("PASS  EGG STORE, LZMA, Deflate, BZip2, multi-block and comments")

    parts = [(work / f"archive.vol{i}.egg") for i in range(1, 12)]
    step = (len(body) + len(parts) - 1) // len(parts)
    for i, part in enumerate(parts):
        part.write_bytes(prefix(i+1, len(parts)) + body[i*step:(i+1)*step])
    for i in [1, 2, 10, 11]:
        inspect_output(work, run, parts[i-1].name, f"from-{i}", expected)
    first = work / "archive.egg"
    parts[0].rename(first)
    inspect_output(work, run, parts[1].name, "plain-first", expected)
    inspect_output(work, run, parts[-1].name, "plain-last", expected)
    padded = [work / f"archive.vol{i:02}.egg" for i in range(2, 12)]
    for original, renamed in zip(parts[1:], padded):
        if original != renamed:
            original.rename(renamed)
    for seq, entry in enumerate([first, padded[0], padded[-1]]):
        inspect_output(work, run, entry.name, f"plain-padded-{seq}", expected)
    for original, renamed in zip(parts[1:], padded):
        if original != renamed:
            renamed.rename(original)
    print("PASS  Plain .egg followed by .vol02.egg through .vol11.egg")
    first.rename(parts[0])
    print("PASS  Split EGG with a plain .egg first volume, opened from the second and last volumes")
    good = parts[4].read_bytes()
    parts[4].unlink()
    refuse(work, run, parts[-1].name, "missing-egg", parts[4].name)
    parts[4].write_bytes(good[:6] + u32(315) + good[10:])
    refuse(work, run, parts[0].name, "foreign-egg")
    print("PASS  Eleven EGG volumes, numbering beyond 9, missing/foreign parts")

    for name, invalid in [
        ("crc", member(0, "bad", len(a)) + block(a, bad=True) + STOP),
        ("cut", body[:-12]),
        ("truncated", member(0, "missing", 932) + STOP),
        ("traversal", member(0, "../unsafe", 0) + STOP),
        ("link", member(0, "link", 0, link=True) + STOP),
        ("oversized", u32(0x04c63672) + b"\1" + b"\xff"*4 + STOP),
        ("duplicate", member(0, "one", 0) + member(1, "ONE", 0) + STOP)
    ]:
        file = "invalid-" + name + ".egg"
        (work / file).write_bytes(prefix() + invalid)
        refuse(work, run, file, "denied-" + name)
    print("PASS  Refuse EGG CRC failure, truncation, links, path traversal, duplicates and large metadata")

    name = "알집.dat".encode("cp949")
    packed = raw(b)
    alz = (b"ALZ\x01\x0a\x00\x00\x00" +
           struct.pack("<IHBI4BIII", 0x015a4c42, len(name), 32, 0, 64, 0, 2, 0, crc(b), len(packed), len(b)) +
           name + packed + b"CLZ\x01" + bytes(8) + b"CLZ\x02")
    (work / "single.alz").write_bytes(alz)
    inspect_output(work, run, "single.alz", "single-alz", {"알집.dat": b})
    trailer = b"CLZ\x01" + bytes(8) + b"CLZ\x03"
    (work / "old.alz").write_bytes(alz[:45000] + trailer)
    (work / "old.a00").write_bytes(alz[:8] + alz[45000:98000] + trailer)
    (work / "old.a01").write_bytes(alz[:8] + alz[98000:])
    for suffix in ("alz", "a00", "a01"):
        inspect_output(work, run, "old." + suffix, "old-" + suffix, {"알집.dat": b})
    (work / "old.a00").unlink()
    refuse(work, run, "old.a01", "old-missing", "old.a00")
    print("PASS  ALZ CP949 and .alz/.a00/.a01 volumes")
    payload = b"aaaa" + b + bytes(89831) + b + a + b"1111"
    legacy = alz_bzip(payload)
    (work / "legacy.alz").write_bytes(legacy)
    inspect_output(work, run, "legacy.alz", "legacy-out", {"옛날 자료.txt": payload})
    at = legacy.index(b"DLZ\x01") + 4
    for i, wrong in enumerate([legacy[:at] + b"\xff\xff\xff" + legacy[at + 3:],
                               legacy[:-18] + b"\xff\xff" + legacy[-16:],
                               legacy[:-32]]):
        (work / "broken.alz").write_bytes(wrong)
        refuse(work, run, "broken.alz", "legacy-bad" + str(i))
    print("PASS  ALZ modified BZip2 blocks, run lengths, damaged markers and invalid indexes")


def writer_cases(work, run):
    name = "보고서 🌤.bin"
    data = random.Random(127).randbytes(271644)
    (work / name).write_bytes(data)
    for tag in ["zip", "egg"]:
        args = ["--z01"] if tag == "zip" else []
        run("a", "-v64k", *args, "writer." + tag, name)
        if tag == "zip":
            parts = ["writer.z01", "writer.z02", "writer.z03", "writer.z04", "writer.zip"]
            first = (work / parts[0]).read_bytes()
            assert first[:8] == b"PK\x07\x08PK\x03\x04"
            last = (work / parts[-1]).read_bytes()
            assert struct.unpack_from("<HH", last, len(last)-18) == (4, 4)
            pos = struct.unpack_from("<I", last, len(last)-6)[0]
            assert last[pos:pos+4] == b"PK\x01\x02" and struct.unpack_from("<I", last, pos+42)[0] == 4
            local = b"".join((work / part).read_bytes() for part in parts)
            offset = 4 + 30 + sum(struct.unpack_from("<HH", local, 4+26))
            assert zlib.decompress(local[offset:], -15) == data
        else:
            parts = [f"writer.vol{i}.egg" for i in range(1, 6)]
            prev = following = 0
            for i, part in enumerate(parts):
                header = (work / part).read_bytes()[:33]
                assert header[:4] == b"EGGA" and header[29:] == STOP
                identifier = struct.unpack_from("<I", header, 6)[0]
                assert identifier and (i == 0 or identifier == following)
                previous, following = struct.unpack_from("<II", header, 21)
                assert previous == prev
                prev = identifier
            assert not following
        assert all((work/part).stat().st_size <= 65536 for part in parts)
        inspect_output(work, run, parts[1], "writer-" + tag, {name: data})
        previous = [(work / part).read_bytes() for part in parts]
        run("a", "-v64k", *args, "writer." + tag, name, expected=2)
        assert all((work / part).read_bytes() == payload for part, payload in zip(parts, previous))
        print(f"PASS  {tag} writer headers, capacity, roundtrip, collisions")
    run("a", "-v64k", "numbered.zip", name)
    inspect_output(work, run, "numbered.zip.003", "numbered-out", {name: data})
    run("a", "--z01", "-v10k", "tiny.zip", name, expected=2)
    (work / "orphan.z93").write_bytes(b"keep")
    run("a", "--z01", "-v64k", "orphan.zip", name, expected=2)
    assert (work / "orphan.z93").read_bytes() == b"keep" and not (work / "orphan.zip").exists()
    assert not list(work.glob(".moazip-*"))
    print("PASS  Legacy .zip.001 output, size errors and orphan protection")


def ace_image():
    # A single Huffman symbol (283) selects ACE's image filter. Encode a
    # 12-byte black scan line with zero prediction errors and one plane.
    main = f"{283:09b}{0:04b}{2:04b}" + "001010010" + "0" * 283 + "10"
    lengths = "0" * (9 + 4 + 4 + 3 + 5)
    select = f"{1:015b}0{7:08b}"
    row = f"{12:012b}0{1:02b}01" + "".join("0" * ((4 // i).bit_length() + 1) for i in range(1, 13))
    bits = main + lengths + select + row
    bits += "0" * (-len(bits) % 32)
    return b"".join(u32(int(bits[i:i + 32], 2)) for i in range(0, len(bits), 32))


def ace_part(name, data, payload, disk, flags, method=2):
    def header(body):
        return struct.pack("<HH", ~crc(body) & 65535, len(body)) + body
    main = struct.pack("<BH7sBBBBI8sB", 0, 0x800, b"**ACE**", 20, 20, 2, disk, 0, b"", 0)
    h = struct.pack("<BH5IBBHHH", 1, flags | 1, len(payload), len(data), 0, 32,
                    ~crc(data) & 0xffffffff, method, 1, 10, 0, len(name))
    return header(main) + header(h + name) + payload


def ace_cases(work, run):
    image = ace_image()
    label, pixels = "검정 그림.raw", bytes(12)
    name = label.encode("cp949")
    first = ace_part(name, pixels, image[:23], 0, 0x2000)
    last = ace_part(name, pixels, image[23:], 1, 0x1000)
    (work / "picture.ace").write_bytes(first)
    refuse(work, run, "picture.ace", "ace-missing", "picture.c00")
    (work / "picture.c00").write_bytes(last)
    inspect_output(work, run, "picture.c00", "ace-picture", {label: pixels})
    (work / "picture.c00").write_bytes(ace_part(name, pixels, image[23:], 2, 0x1000))
    refuse(work, run, "picture.ace", "ace-order")
    (work / "picture.c00").write_bytes(last[:2] + bytes([last[2] ^ 1]) + last[3:])
    refuse(work, run, "picture.ace", "ace-header")
    (work / "stored.ace").write_bytes(ace_part(name, pixels, b"?" * len(pixels), 0, 0, 0))
    refuse(work, run, "stored.ace", "ace-crc", "CRC")
    print("PASS  ACE image, CP949, split inside a word, missing and wrong volume, header and content CRC")


def other_cases(work, run):
    ace_cases(work, run)
    data = random.Random(91).randbytes(5449)
    label = "원본 이름.bin"
    name = label.encode("cp949")
    xx_alphabet = b"+-0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz"
    xx = bytes.maketrans(bytes(range(32, 96)), xx_alphabet)

    def encoded(filename, body, kind):
        if kind == "b64":
            return b"begin-base64 644 " + filename + b"\n" + binascii.b2a_base64(body) + b"====\n"
        lines = [binascii.b2a_uu(body[n:n + 45]) for n in range(0, len(body), 45)]
        payload = b"".join(lines) + b" \n"
        if kind == "xxe":
            payload = payload.translate(xx)
        return b"begin 644 " + filename + b"\n" + payload + b"end\n"

    for ext in ("uu", "uue", "xxe"):
        body = b"Mail subject\n\n" + encoded(name, data, ext)
        body += encoded(b"note.txt", b"Test", "b64" if ext != "xxe" else ext)
        file = "mail." + ext
        (work / file).write_bytes(body.replace(b"\n", b"\r\n"))
        inspect_output(work, run, file, "decoded-" + ext, {label: data, "note.txt": b"Test"})
        (work / file).write_bytes(body[:-6])
        refuse(work, run, file, "short-" + ext)
        (work / file).write_bytes(encoded(b"../escape.txt", data, ext))
        refuse(work, run, file, "outside-" + ext)
    print("PASS  UU, UUE, XXE, begin-base64, multiple attachments, CP949, truncation and unsafe names")

    for method, payload in [(0, data), (8, raw(data))]:
        packed = struct.pack("<4sH5B2H3IHI2H", b"BH\x05\x07", 37 + len(name), 37, 218, 4, 0, method, 0,
                             0x5021, len(payload), len(data), crc(data), 32, 0, len(name), 0) + name + payload
        (work / "data.bh").write_bytes(packed)
        inspect_output(work, run, "data.bh", "bh" + str(method), {label: data})
        (work / "data.bh").write_bytes(packed[:-1])
        refuse(work, run, "data.bh", "short-bh" + str(method))
    print("PASS  BH Store, raw Deflate and truncation")

    name = b"MSX."
    fields = struct.pack("<5sIIIBBB", b"-pm0-", len(data), len(data), 0, 32, 0, len(name)) + name
    value = 0
    for byte in data:
        value ^= byte
        for _ in range(8):
            value = (value >> 1) ^ (0xa001 if value & 1 else 0)
    fields += struct.pack("<H", value)
    packed = bytes([len(fields), sum(fields) % 256]) + fields + data + b"\0\x1a"
    (work / "msx.pma").write_bytes(packed)
    inspect_output(work, run, "msx.pma", "pma-out", {"MSX": data})
    (work / "msx.pma").write_bytes(packed[:-3] + bytes([packed[-3] ^ 1]) + packed[-2:])
    refuse(work, run, "msx.pma", "bad-crc")
    print("PASS  PMA CP/M names, header checksum and data CRC")


def backup_cases(work, run):
    from pathlib import Path
    from hashlib import sha256
    # The tiny, independent fixtures were built using zpaq 7.15, with the
    # relative input "txt/" and methods 1 (journal) and s1 (stream).
    expected = {"txt/예쁜/한글.dat": "예쁜 글 제목".encode(), "txt/empty": b"", "txt/world.txt": b"Hello"}
    for kind in ["journal", "stream"]:
        name = kind + ".zpaq"
        data = (Path(__file__).parent / "fixtures" / name).read_bytes()
        (work / name).write_bytes(data)
        inspect_output(work, run, name, "zpaq-" + kind, expected)
        (work / name).write_bytes(data[:-8])
        refuse(work, run, name, kind + "-unfinished")
        (work / name).write_bytes(data[:-4] + bytes([data[-4] ^ 1]) + data[-3:])
        refuse(work, run, name, kind + "-damaged")
    print("PASS  ZPAQ journal and streaming, UTF-8, truncated block and invalid checksum")

    header = bytes.fromhex("ea0106020033300121000000504f440002001313") + u32(65536)
    body = bytearray(header)
    folder = b"C:\\origin\\txt\\"
    first = struct.pack("<H", len(folder)) + folder + struct.pack("<II", 0, 16)
    body.extend(first + sha256(first).digest())
    payload = random.Random(209).randbytes(67540) + "한글 자료".encode() * 11528
    name = folder + "자료.bin".encode()
    fields = struct.pack("<H", len(name)) + name + struct.pack("<IIQ", 0, 32, len(payload))
    obj = sha256(fields)
    body.extend(fields)
    for at in range(0, len(payload), 65536):
        piece = payload[at:at + 65536]
        packed = zlib.compress(piece)
        if len(packed) >= len(piece):
            packed = piece
        body.extend(u32(len(packed)) + packed)
        obj.update(u32(len(packed)) + piece)
    body.extend(u32(len(piece)))
    obj.update(u32(len(piece)))
    body.extend(obj.digest() + b"\0\0EOA\0")
    body.extend(sha256(body).digest())

    def volume(chunk):
        return chunk + u32(crc(chunk))

    expected = {"txt/자료.bin": payload}
    (work / "single.pea").write_bytes(volume(body))
    inspect_output(work, run, "single.pea", "pea-single", expected)
    paths = []
    for i, pos in enumerate(range(0, len(body), 24000), 1):
        path = work / f"test.{i:06}.pea"
        paths.append(path)
        path.write_bytes(volume(body[pos:pos + 24000]))
    inspect_output(work, run, paths[-1].name, "pea-split", expected)
    paths[1].unlink()
    refuse(work, run, paths[0].name, "pea-missing", paths[1].name)
    body[-1] ^= 1
    (work / "single.pea").write_bytes(volume(body))
    refuse(work, run, "single.pea", "pea-stream")
    print("PASS  PEA split volumes, stored + zlib blocks, original paths and three checksums")


def image_cases(work, run):
    import gzip
    from pathlib import Path
    fixtures = Path(__file__).parent / "fixtures"
    expected = {"한글/문서.txt": "모아집 한글 테스트 📦\n".encode() * 127,
                "empty": b"", "note.txt": b"File data\n"}
    for kind in ("plain.wim", "fast.wim", "standard.wim", "dense.wim", "solid.esd", "disc.iso", "disc.udf"):
        data = gzip.decompress((fixtures / (kind + ".gz")).read_bytes())
        (work / kind).write_bytes(data)
        assert "한글\\문서.txt" in run("l", kind).decode()
        run("t", kind)
        folder = "out-" + kind
        inspect_output(work, run, kind, folder, expected)
        assert (work / folder / Path(kind).stem / "한글/빈 폴더").is_dir()
        if kind == "plain.wim":
            damaged = data.replace(b"File data\n", b"File dAta\n")
            assert damaged != data
            (work / kind).write_bytes(damaged)
            refuse(work, run, kind, "wim-hash")
        elif kind == "solid.esd":
            (work / kind).write_bytes(data[:224])
            refuse(work, run, kind, "truncated-esd")
    print("PASS  Korean names and empty directories in UDF, Joliet ISO, WIM Store/XPRESS/LZX/LZMS, solid ESD, WIM hash")

    manual = gzip.decompress((fixtures / "manual.chm.gz").read_bytes())
    for n, marker in enumerate((16, 17)):
        chm = manual[:40] + bytes([marker]) + manual[41:]
        (work / "manual.chm").write_bytes(chm)
        assert b"index.html" in run("l", "manual.chm")
        run("t", "manual.chm")
        run("x", "manual.chm", f"-ohelp{n}")
        entry = work / f"help{n}" / "manual/index.html"
        assert entry.read_text(encoding="utf-8") == '<meta charset="utf-8"><title>모아집</title>한국어 도움말'
        assert (work / "manual.chm").read_bytes() == chm
    for i, damaged in enumerate((manual[:-1024], manual[:40] + b"X" + manual[41:])):
        (work / "manual.chm").write_bytes(damaged)
        refuse(work, run, "manual.chm", f"bad-chm{i}")
    print("PASS  CHM Korean content, both CHM header layouts, damaged header and truncation")
