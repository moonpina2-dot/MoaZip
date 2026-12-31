"""Build x64 Windows archive code and bundle the .NET Framework UI in the same executable."""
from concurrent.futures import ThreadPoolExecutor
from hashlib import sha256
import os
from pathlib import Path
import shutil
import struct
import subprocess
import tarfile
import tempfile
from zipfile import ZipFile

NATIVE = Path(__file__).resolve().parent
ROOT = NATIVE.parent
CACHE = ROOT / ".build" / "native"
WIN = os.name == "nt"
LLVM_VERSION = "20261215"
LLVM_FILE = f"llvm-mingw-{LLVM_VERSION}-ucrt-" + ("x86_64.zip" if WIN else "ubuntu-22.04-x86_64.tar.xz")
LLVM_SHA = ("3a8a99a53ba23f48e8f9c41214e3170a97aeb1b0b7d9dd2eb4e2c514669a2797" if WIN
            else "7f4e94c4c3a22644d55d161c15c3c0cb4aae2373a83af87e460bb8c0af7058be")
LLVM_URL = f"https://github.com/mstorsjo/llvm-mingw/releases/download/{LLVM_VERSION}/{LLVM_FILE}"


def package(name, url, checksum):
    """Cache a pinned source/toolchain archive and verify it before extraction."""
    downloads = CACHE / "downloads"
    downloads.mkdir(parents=True, exist_ok=True)
    dst = CACHE / checksum[:16]
    if dst.is_dir():
        return dst
    path = downloads / name
    if not path.is_file():
        print("Downloading", name, flush=True)
        partial = downloads / (name + ".part")
        subprocess.run(["curl", "-q", "--fail", "--location", "--silent", "--show-error", "--retry", "3",
                        "--proto", "=https", "--proto-redir", "=https", "-o", partial, url], check=True)
        partial.replace(path)
    digest = sha256()
    with path.open("rb") as src:
        for chunk in iter(lambda: src.read(1024 * 1024), b""):
            digest.update(chunk)
    if digest.hexdigest() != checksum:
        raise RuntimeError(f"SHA-256 mismatch for {path}. Remove the invalid download and retry.")
    with tempfile.TemporaryDirectory(dir=CACHE) as tmp:
        if name.endswith(".zip"):
            with ZipFile(path) as z:
                z.extractall(tmp)
        else:
            with tarfile.open(path) as t:
                # Only the exact pinned source and compiler archives are extracted.
                t.extractall(tmp, **({"filter": "data"} if hasattr(tarfile, "data_filter") else {}))
        top, = Path(tmp).iterdir()
        top.rename(dst)
    return dst


def bundle(compiler, out, zstd, objects, sources):
    source = NATIVE / "bundle.c"
    key = sha256(source.read_bytes() + str(objects).encode()).hexdigest()[:16]
    exe = out / ("bundle-" + key + ".exe")
    if not exe.exists():
        args = [compiler, "-static", "-s", "-Wl,--gc-sections", *objects]
        if not WIN and not shutil.which("wslpath"):
            # Pure Linux cross-builds can build the helper with a host C compiler.
            args = ["cc", "-O2", "-DZSTD_DISABLE_ASM=1", "-DZSTD_LEGACY_SUPPORT=0", *sources]
        subprocess.run([*args, "-I" + str(zstd / "lib"), source, "-o", exe], cwd=ROOT, check=True)
    return exe


def resources(windres, out, program, version, notices, packer, codecs):
    def pack(path):
        data = path.read_bytes()
        digest = sha256(packer.name.encode() + data).hexdigest()[:24]
        dest = out / (digest + ".zst")
        if not dest.is_file():
            size = struct.pack("<I", len(data))
            packed = subprocess.check_output([packer], input=size + data, timeout=120)
            dest.write_bytes(size + packed)
        return dest.name

    assemblies = {}
    for codec in codecs:
        key = codec.stem.upper().replace(".", "_").replace("-", "_")
        if key in assemblies or not (key.isascii() and key.isidentifier()):
            raise ValueError(f"Unexpected assembly name: {codec.name}")
        assemblies[key] = f'CODEC_{key} RCDATA "{pack(codec)}"'
    (out / "notices.txt").write_text("\n\n".join(p.read_text(encoding="utf8") for p in notices), encoding="utf8")
    shutil.copyfile(ROOT / "src/Assets/MoaZip.ico", out / "app.ico")
    try:
        commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT,
                                         stderr=subprocess.DEVNULL, text=True).strip()
    except (FileNotFoundError, subprocess.CalledProcessError):
        commit = ""
    full = version + ("+" + commit if commit else "")
    numbers = version.replace(".", ",") + ",0"
    rc = f'''#pragma code_page(65001)
1 ICON "app.ico"
102 RCDATA "{pack(program)}"
103 RCDATA "notices.txt"
{os.linesep.join(assemblies.values())}
1 VERSIONINFO
FILEVERSION {numbers}
PRODUCTVERSION {numbers}
FILEOS 0x40004
FILETYPE 1
BEGIN
 BLOCK "StringFileInfo"
 BEGIN
  BLOCK "041204b0"
  BEGIN
   VALUE "FileDescription", "모아집"
   VALUE "FileVersion", "{version}.0"
   VALUE "InternalName", "MoaZip"
   VALUE "OriginalFilename", "MoaZip.exe"
   VALUE "ProductName", "모아집"
   VALUE "ProductVersion", "{full}"
  END
 END
 BLOCK "VarFileInfo"
 BEGIN
  VALUE "Translation", 0x0412, 1200
 END
END
'''
    (out / "app.rc").write_text(rc, encoding="utf8")
    subprocess.run([windres, "-i", "app.rc", "-O", "coff", "-o", "app.res"], cwd=out, check=True)
    return out / "app.res"


def chunk_encoder(deflate, out):
    """Use the pinned encoder's own bit writer for byte-aligned parallel chunks.

    The copy in the build directory has an extra per-stream flag. It clears the
    DEFLATE BFINAL bit during non-final chunks. Standard calls always set it off.
    """
    src = (deflate / "lib/deflate_compress.c").read_text(encoding="utf8")
    changes = {
        "struct deflate_output_bitstream {": "bool more_chunks;",
        "os.overflow = false;": "os.more_chunks = false;",
        "ASSERT(block_length <= MAX_BLOCK_LENGTH);": "if (os->more_chunks) is_final_block = false;",
    }
    for marker, line in changes.items():
        if src.count(marker) != 1:
            raise RuntimeError("Unexpected libdeflate source format")
        src = src.replace(marker, marker + "\n\t" + line)
    (out / "chunk_encoder.inc").write_text(src, encoding="utf8")
    return sha256(src.encode()).digest()


def build_native(managed, version, name="MoaZip.exe", codecs=()):
    compiler = package(LLVM_FILE, LLVM_URL, LLVM_SHA) / "bin"
    deflate = package("libdeflate-1.27.tar.gz", "https://codeload.github.com/ebiggers/libdeflate/tar.gz/refs/tags/v1.27",
                      "ba2050017be82bac2b18b0bb0e27f1991fc2365cbe5ad5582e05371c617ab1cb")
    zstd = package("zstd-1.6.0.tar.gz", "https://codeload.github.com/meta/zstd/tar.gz/refs/tags/v1.6.0",
                   "289bb207935e5b4f241239f9832e665fa6b9636c3f87f479e125371e13842b8e")
    xz = package("xz-5.8.5.tar.gz", "https://codeload.github.com/tukaani-project/xz/tar.gz/refs/tags/v5.8.5",
                 "bb8cd43164df8cc54ed3359a66a78e8805a1fed0d40c7bac04ba89fac837c4f1")
    lzma = xz / "src/liblzma"
    out = CACHE / "obj"
    out.mkdir(exist_ok=True)

    def tool(name):
        return compiler / ("x86_64-w64-mingw32-" + name + (".exe" if WIN else ""))

    c, cxx = tool("clang"), tool("clang++")
    common = ["-O3", "-DNDEBUG", "-D_WIN32_WINNT=0x0a00", "-ffunction-sections", "-fdata-sections",
              "-I" + str(deflate), "-I" + str(zstd / "lib")]
    sources = [deflate / "lib" / (name + ".c") for name in (
        "utils", "deflate_decompress", "crc32", "x86/cpu_features")]
    zstd_sources = []
    for part in ("common", "compress", "decompress"):
        zstd_sources.extend(sorted((zstd / "lib" / part).glob("*.c")))
    sources.extend(zstd_sources)
    # The raw LZMA1 encoder is compiled once as part of lzma_fields.c.
    xz_sources = [lzma / (unit + ".c") for unit in (
        "common/common", "common/filter_common", "common/filter_decoder", "common/filter_buffer_decoder",
        "check/crc32_fast", "lz/lz_decoder", "lzma/lzma_decoder", "lzma/lzma2_decoder", "common/filter_encoder",
        "common/filter_buffer_encoder", "lz/lz_encoder", "lz/lz_encoder_mf", "lzma/fastpos_table",
        "lzma/lzma_encoder_optimum_fast", "lzma/lzma_encoder_optimum_normal", "rangecoder/price_table")]
    xz_sources.append(NATIVE / "lzma_fields.c")
    sources.extend(xz_sources)
    adapted = chunk_encoder(deflate, out)
    sources.append(NATIVE / "records.c")
    sources.extend(sorted(NATIVE.glob("*.cpp")))
    headers = b"".join(path.read_bytes() for path in sorted(NATIVE.glob("*.hpp")))

    def compile_file(source):
        cpp = source.suffix == ".cpp"
        args = [str(cxx if cpp else c), *common, "-c", str(source)]
        if source.name == "records.c":
            args.extend(["-I" + str(out), "-I" + str(deflate / "lib")])
        if source in xz_sources or source.name == "solid.cpp":
            args.extend(["-DLZMA_API_STATIC", "-I" + str(lzma / "api")])
        if source in xz_sources:
            args.extend(["-DHAVE_INTTYPES_H=1", "-DHAVE_STDINT_H=1", "-DHAVE_STDBOOL_H=1",
                         "-DHAVE_DECODER_LZMA1=1", "-DHAVE_DECODER_LZMA2=1", "-DHAVE_DECODERS=1",
                         "-DHAVE_ENCODER_LZMA1=1", "-DHAVE_ENCODERS=1", "-DHAVE_MF_HC4=1", "-DHAVE_MF_BT4=1",
                         "-DTUKLIB_FAST_UNALIGNED_ACCESS=1", "-I" + str(xz / "src/common")])
            args.extend("-I" + str(lzma / part) for part in ("common", "lz", "lzma", "rangecoder",
                                                             "check", "simple", "delta"))
        if cpp:
            args.extend([f'-DMOA_VERSION=L"{version}"', "-std=c++20", "-Wall", "-Wextra", "-Werror"])
        else:
            args.extend(["-fno-strict-aliasing", "-DZSTD_DISABLE_ASM=1", "-DZSTD_LEGACY_SUPPORT=0"])
        dependencies = headers if cpp else adapted if source.name == "records.c" else b""
        key = sha256(str(args).encode() + source.read_bytes() + dependencies).hexdigest()[:16]
        obj = out / (source.stem + "-" + key + ".o")
        if not obj.exists():
            subprocess.run([*args, "-o", obj], cwd=ROOT, check=True)
        return obj

    print("Compiling Windows x64 archive engine", flush=True)
    with ThreadPoolExecutor(max_workers=min(8, os.cpu_count() or 1)) as pool:
        objects = list(pool.map(compile_file, sources))
    zstd_objects = [obj for unit, obj in zip(sources, objects) if unit in zstd_sources]
    packer = bundle(c, out, zstd, zstd_objects, zstd_sources)
    rc = resources(tool("windres"), out, managed, version,
                   [deflate / "COPYING", zstd / "LICENSE", xz / "COPYING.0BSD"], packer, codecs)
    program = out / name
    # The native CLI can run without loading WPF, COM or the XPRESS codec.
    deferred = ["-Wl,--delayload=" + dll for dll in ("ole32.dll", "oleaut32.dll", "user32.dll", "cabinet.dll")]
    subprocess.run([cxx, "-static", "-s", "-mwindows", "-municode", *objects, rc,
                    "-Wl,--gc-sections,--no-insert-timestamp", *deferred,
                    "-lole32", "-loleaut32", "-luuid", "-lcabinet",
                    "-lbcrypt", "-luser32", "-o", program], cwd=ROOT, check=True)
    return program
