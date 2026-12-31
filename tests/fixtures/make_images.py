"""Optional regeneration with wimlib, genisoimage and the Free Pascal CHM compiler.

The normal test suite only needs the checked-in gzip files. Tool versions,
GUIDs and timestamps may vary; tests compare the files inside each image.
"""
from pathlib import Path
from shutil import which
from subprocess import run
from tempfile import TemporaryDirectory
import gzip


def main():
    with TemporaryDirectory() as root:
        folder = Path(root)
        sub = folder / "data/한글"
        (sub / "빈 폴더").mkdir(parents=True)
        (sub / "문서.txt").write_bytes("모아집 한글 테스트 📦\n".encode() * 127)
        (folder / "data/empty").write_bytes(b"")
        (folder / "data/note.txt").write_bytes(b"File data\n")

        def make(out, *command):
            run(command, cwd=root, check=True)
            result = Path(__file__).with_name(out + ".gz")
            result.write_bytes(gzip.compress((folder / out).read_bytes(), mtime=0))

        for label, codec in [("plain", "NONE"), ("fast", "XPRESS"), ("standard", "LZX"), ("dense", "LZMS")]:
            file = label + ".wim"
            make(file, "wimlib-imagex", "capture", "data", file, "MoaZip", "--compress=" + codec, "--no-acls")
        make("solid.esd", "wimlib-imagex", "capture", "data", "solid.esd", "MoaZip", "--solid", "--no-acls")
        for name, options in [("disc.iso", []), ("disc.udf", ["-udf"])]:
            make(name, "genisoimage", "-quiet", *options, "-J", "-input-charset", "utf-8", "-o", name, "data")
        (folder / "index.html").write_text('<meta charset="utf-8"><title>모아집</title>한국어 도움말', encoding="utf-8")
        (folder / "manual.hhp").write_text(
            "[OPTIONS]\nCompiled file=manual.chm\nDefault topic=index.html\nTitle=MoaZip\n"
            "Language=0x412 Korean\n[FILES]\nindex.html\n", encoding="utf-8")
        make("manual.chm", which("chmcmd") or "chmcmd-3.2.2", "--no-html-scan", "manual.hhp")


if __name__ == "__main__":
    main()
