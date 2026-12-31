using System;
using System.IO;
using System.IO.Compression;
using System.IO.MemoryMappedFiles;
using System.Linq;
using System.Text;
using System.Threading;
using MoaZip.Core;
using static System.IO.Path;

namespace MoaZip.Tests;

// Each case has a fresh temporary directory. Never create fixtures in the source tree.
internal static partial class Program
{
    private static readonly byte[] Payload = Encoding.UTF8.GetBytes("한글 이름과 내용 ✨\r\n다음 줄\0");

    private static int Main()
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        int failed = 0, total = 0;
        void Run(string name, Action<string> test)
        {
            total++;
            var folder = Directory.CreateDirectory(Combine(GetTempPath(), "MoaZip-" + Guid.NewGuid().ToString("N")));
            try
            {
                try { test(folder.FullName); }
                finally { Directory.Delete(Extended(folder.FullName), true); }
                Console.WriteLine("PASS  " + name);
            }
            catch (Exception error)
            {
                failed++;
                Console.Error.WriteLine($"FAIL  {name}\n{error}");
            }
        }

        foreach (var ext in new[] { ".zip", ".7z" })
        {
            Run("mixed roots, Unicode, preview, selection " + ext, dir => RoundTrip(dir, ext));
            Run("encrypted archive " + ext, dir => Encrypted(dir, ext));
            Run("smart extraction, collisions " + ext, dir => Smart(dir, ext));
            Run("numbered volumes " + ext + ".001", dir => SplitVolumes(dir, ext));
            Run("split writer and rollback " + ext, dir => WriteVolumes(dir, ext));
        }
        Run("EGG mixed roots, Unicode, empty folders, preview, selection", dir => RoundTrip(dir, ".egg"));
        Run("EGG volume hopping, cancellation and selection", dir => Span(dir, ".egg"));
        Run("ZIP volume hopping, cancellation and selection", dir => Span(dir, ".zip"));
        Run("Encrypted ZIP volume hopping, cancellation and selection", dir => Span(dir, ".zip", "roundtrip-test!"));
        foreach (PackLevel level in Enum.GetValues(typeof(PackLevel)))
            Run("MOA mixed data and selection " + level, dir => EngineRoundTrip(dir, ".moa", level));
        Run("7z Turbo mixed data and selection", dir => EngineRoundTrip(dir, ".7z", PackLevel.Turbo));
        Run("maximum 7z groups, empty members and selection", MaximumGroups);
        Run("legacy solid LZMA and selective preview", SolidSelection);
        Run("legacy MOA shared blocks and selected slices", SharedBlocks);
        foreach (var ext in new[] { ".moa", ".7z" })
        {
            var level = ext == ".moa" ? PackLevel.Fast : PackLevel.Turbo;
            Run("MoaEngine empty files " + ext, dir => EngineEmpty(dir, ext, level));
            Run("MoaEngine split and cancellation " + ext, dir => WriteVolumes(dir, ext, level));
            Run("MoaEngine damaged index and data " + ext, dir => EngineDamage(dir, ext, level));
        }
        Run("MOA duplicate block reuse", DuplicateBlocks);
        Run("detect staging write mismatch", ReadBack);
        Run("verify complete block CRC during output readback", RangeVerification);
        Run("large streaming Turbo 7z", StreamedTurbo);
        Run("nested .tar.gz and rollback", dir => CompressedTar(dir, ".tar.gz"));
        Run("nested .tgz and rollback", dir => CompressedTar(dir, ".tgz"));
        Run("duplicate source names and existing destination", PackCollisions);
        Run("locked input, rollback, self-inclusion", PackRollback);
        Run("long Windows paths", LongPaths);
        Run("legacy Korean ZIP filenames", LegacyKorean);
        Run("Korean ZIP, EGG and ALZ passwords, UTF-8 and CP949, authentication and rollback", KoreanPasswords);
        Run("AES Crypt v2 and incorrect password rollback", AesCrypt);
        Run("cancellation and cleanup", Cancelled);
        Run("cancel between files", dir => CancelDuringExtract(dir, false));
        Run("cancel while writing one file", dir => CancelDuringExtract(dir, true));
        Run("untrusted paths", UnsafePaths);
        Run("Unix symbolic link in ZIP", SymbolicLink);
        Run("corrupt data and rollback", Corrupt);
        Console.WriteLine($"{total - failed}/{total} passed");
        return failed == 0 ? 0 : 1;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void Expect<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}");
    }

    private static string Write(string dir, string name)
    {
        var path = Combine(dir, name);
        Directory.CreateDirectory(GetDirectoryName(path)!);
        File.WriteAllBytes(path, Payload);
        return path;
    }

    private static void CheckFile(string path) =>
        Require(File.ReadAllBytes(path).SequenceEqual(Payload), "Unexpected bytes in " + path);

    private static void Empty(string folder) =>
        Require(!Directory.EnumerateFileSystemEntries(folder).Any(), "Partial files left in " + folder);

    // Test setup and cleanup must work when Windows' LongPathsEnabled setting is off.
    private static string Extended(string path) => path.StartsWith(@"\\", StringComparison.Ordinal)
        ? @"\\?\UNC\" + path.Substring(2) : @"\\?\" + path;

    private static void RoundTrip(string dir, string ext)
    {
        string folder = Combine(dir, "작업 자료");
        var file = Write(folder, "하위/보고서 📁.txt");
        Directory.CreateDirectory(Combine(folder, "빈 폴더"));
        var extra = Write(dir, "별도/첨부.bin");
        var dest = Combine(dir, "묶음" + ext);
        var path = Archives.Pack(new[] { folder, extra }, dest, PackLevel.Normal, null, null, default);
        Require(path == dest, "Unexpected pack path");
        Archives.Test(path, null, null, default);
        var archive = Archives.Open(path, null, default);
        Require(archive.UnpackedSize == Payload.Length * 2, "Unexpected uncompressed size");
        Require(archive.Entries.Count(x => !x.IsDirectory) == 2, "Wrong number of files");
        var entry = archive.Entries.Single(x => x.Name == GetFileName(file));
        Require(entry.Size == Payload.Length, "Wrong entry size");
        var bytes = Archives.Preview(path, entry.Index, null, Payload.Length, default);
        Require(bytes.SequenceEqual(Payload), "Preview omitted bytes");
        Expect<InvalidDataException>(() => Archives.Preview(path, entry.Index, null, Payload.Length - 1, default));

        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        var result = Archives.Extract(path, output, null, true, null, null, default);
        Require(result == Combine(output, "묶음"), "Multiple roots should be grouped by archive name");
        CheckFile(Combine(result, "작업 자료/하위", GetFileName(file)));
        CheckFile(Combine(result, GetFileName(extra)));
        Require(Directory.Exists(Combine(result, "작업 자료/빈 폴더")), "Missing empty directory");

        var selected = Archives.Extract(path, output, new[] { entry.Index }, true, null, null, default);
        Require(selected == Combine(output, "작업 자료"), "Selected root was wrapped or stripped");
        Require(Directory.GetFiles(selected, "*", SearchOption.AllDirectories).Length == 1,
            "Selection leaked other files");
        CheckFile(Combine(selected, "하위", GetFileName(file)));

        if (ext == ".zip")
        {
            // Check interoperability independently of the native codec.
            using var zip = new ZipArchive(File.OpenRead(path), ZipArchiveMode.Read);
            var item = zip.Entries.Single(x => x.Name == GetFileName(file));
            using var stream = item.Open();
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            Require(copy.ToArray().SequenceEqual(Payload), "System.IO.Compression failed to read ZIP");
        }
    }

    private static void Encrypted(string dir, string ext)
    {
        string secret = ext == ".zip" ? "P@ss word 2026!" : "비밀 번호 2026!";
        var source = Write(dir, "기록.txt");
        var path = Archives.Pack(new[] { source }, Combine(dir, "암호" + ext), PackLevel.Fast, secret, null, default);
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        if (ext == ".7z")
            Expect<PasswordRequiredException>(() => Archives.Open(path, null, default));
        Expect<PasswordRequiredException>(() => Archives.Test(path, "wrong", null, default));
        Expect<PasswordRequiredException>(() => Archives.Extract(path, output, null, true, null, null, default));
        Expect<PasswordRequiredException>(() => Archives.Extract(path, output, null, true, "wrong", null, default));
        Empty(output);
        Archives.Test(path, secret, null, default);
        var archive = Archives.Open(path, secret, default);
        var item = archive.Entries.Single();
        Require(!archive.UsesMoaEngine, "Encrypted input should use the legacy codec");
        Require(item.Encrypted, "File not marked encrypted");
        var preview = Archives.Preview(path, item.Index, secret, 1024, default);
        Require(preview.SequenceEqual(Payload), "Failed to preview encrypted file");
        CheckFile(Archives.Extract(path, output, null, true, secret, null, default));
    }

    private static void SharedBlocks(string dir)
    {
        string path = Combine(dir, "기존.moa");
        string[] names = Enumerable.Range(0, 9).Select(i => Combine(dir, $"file{i}.bin")).ToArray();
        var random = new Random(2026);
        foreach (string name in names)
        {
            byte[] data = new byte[730173];
            random.NextBytes(data);
            File.WriteAllBytes(name, data);
        }
        string first = Archives.Pack(names, path, PackLevel.Fast, null, null, default, 16 << 20);
        File.Move(first, path);
        var info = Archives.Open(path, null, default);
        Require(info.Entries.Count == names.Length && info.Entries.All(e => e.PackedSize > 0),
            "Missing shared-block metadata");
        Archives.Test(path, null, null, default);
        int[] selected = { 2, 5, 7 };
        string result = Archives.Extract(path, Combine(dir, "out"), selected, false, null, null, default);
        Require(Directory.GetFiles(result).Length == selected.Length, "Unwanted files from a shared block");
        foreach (int index in selected)
        {
            var entry = info.Entries[index];
            var data = File.ReadAllBytes(Combine(dir, entry.Name));
            Require(Archives.Preview(path, index, null, data.Length, default).SequenceEqual(data),
                "Preview crossed a file boundary");
            Require(File.ReadAllBytes(Combine(result, entry.Name)).SequenceEqual(data), "Shared block changed");
        }
    }

    private static void MaximumGroups(string dir)
    {
        var source = Directory.CreateDirectory(Combine(dir, "정리 📚")).FullName;
        Directory.CreateDirectory(Combine(source, "빈 폴더"));
        File.WriteAllBytes(Combine(source, "비어 있음.txt"), Array.Empty<byte>());
        var bytes = Enumerable.Repeat((byte)0x61, (200 << 10) + 17).ToArray();
        for (int i = 0; i < 5; ++i)
        {
            bytes[0] = bytes[bytes.Length - 1] = (byte)i;
            File.WriteAllBytes(Combine(source, i + ".bin"), bytes);
        }
        var path = Archives.Pack(new[] { source }, Combine(dir, "groups.7z"), PackLevel.Maximum, null, null, default);
        var info = Archives.Open(path, null, default);
        Require(info.UnpackedSize == 5L * bytes.Length && info.PackedSize < bytes.Length, "Incorrect solid archive sizes");
        Archives.Test(path, null, null, default);
        var first = info.Entries.Single(e => e.Name == "1.bin");
        var last = info.Entries.Single(e => e.Name == "4.bin");
        Require(Archives.Preview(path, last.Index, null, bytes.Length, default).SequenceEqual(bytes), "Wrong preview of last group");
        var output = Combine(dir, "out");
        var selected = Archives.Extract(path, output, new[] { last.Index, first.Index }, true, null, null, default);
        Require(Directory.GetFiles(selected).Length == 2, "Unselected group members were restored");
        foreach (var name in new[] { "1.bin", "4.bin" })
            Require(File.ReadAllBytes(Combine(source, name)).SequenceEqual(File.ReadAllBytes(Combine(selected, name))),
                "Incorrect member in a selected group");
        var all = Archives.Extract(path, output, null, true, null, null, default);
        Require(Directory.Exists(Combine(all, "빈 폴더")) && new FileInfo(Combine(all, "비어 있음.txt")).Length == 0,
            "Lost empty members when restoring all groups");
    }

    private static void SolidSelection(string dir)
    {
        // The split writer still produces solid LZMA. Put its single volume
        // back under its original name for cross-reader interoperability.
        var path = Combine(dir, "solid.7z");
        string report = Combine(dir, "보고서.txt");
        File.WriteAllBytes(report, Enumerable.Repeat((byte)42, (2 << 20) + 11).ToArray());
        string[] paths = { Write(dir, "a.txt"), report, Write(dir, "last.txt") };
        var first = Archives.Pack(paths, path, PackLevel.Fast, null, null, default, 8 << 20);
        File.Move(first, path);
        var info = Archives.Open(path, null, default);
        Require(info.Entries.Count == 3, "Lost a solid member");
        var last = info.Entries.Single(e => e.Name == "last.txt");
        var start = info.Entries.Single(e => e.Name == "a.txt");
        var output = Combine(dir, "out");
        Expect<InvalidOperationException>(() => Archives.Extract(path, output, Array.Empty<int>(), true, null, null, default));
        Require(Archives.Preview(path, last.Index, null, Payload.Length, default).SequenceEqual(Payload),
            "Solid preview used an incorrect offset");
        var selected = Archives.Extract(path, output, new[] { last.Index, start.Index, last.Index },
            true, null, null, default);
        Require(Directory.GetFiles(selected).Length == 2, "Unexpected unselected output");
        CheckFile(Combine(selected, "a.txt"));
        CheckFile(Combine(selected, "last.txt"));
    }

    private static void EngineRoundTrip(string dir, string ext, PackLevel level)
    {
        // Cross every MOA block size, including the 8 MiB maximum. The uneven
        // tail and mixed neighbours expose incorrect offsets in selective reads.
        byte[] text = new byte[(8 << 20) + 317];
        for (int i = 0; i < text.Length; i += Payload.Length)
            Buffer.BlockCopy(Payload, 0, text, i, Math.Min(Payload.Length, text.Length - i));
        text[text.Length - 1] = 0x5a;
        byte[] raw = new byte[(2 << 20) + 13];
        new Random(123).NextBytes(raw);
        string binary = Combine(dir, "사진.bin");
        string report = Combine(dir, "보고서 📚.txt");
        File.WriteAllBytes(binary, raw);
        File.WriteAllBytes(report, text);
        string[] inputs = { binary, report, Write(dir, "끝.txt") };
        string path = Combine(dir, "혼합" + ext);
        Expect<IOException>(() => Archives.Pack(inputs, path, level, "unsupported", null, default));
        Require(!File.Exists(path), "Unsupported password request produced an unencrypted file");
        Archives.Pack(inputs, path, level, null, null, default);
        var info = Archives.Open(path, null, default);
        Require(info.UsesMoaEngine && info.Format == (ext == ".moa" ? "MOA" : "7Z"), "Incorrect engine or format");
        Require(info.PackedSize == new FileInfo(path).Length && info.Entries.Count == 3 &&
                info.UnpackedSize == text.Length + raw.Length + Payload.Length, "Mismatched byte or file count");
        if (level != PackLevel.Store) Require(info.PackedSize < text.Length, "Compressible data was stored raw");
        Archives.Test(path, null, null, default);
        int index = info.Entries.Single(x => x.Name == GetFileName(report)).Index;
        Expect<InvalidDataException>(() => Archives.Preview(path, index, null, text.Length - 1, default));
        Require(Archives.Preview(path, index, null, text.Length, default).SequenceEqual(text), "Cross-block preview mismatch");
        string output = Combine(dir, "out");
        var selected = Archives.Extract(path, output, new[] { index }, true, null, null, default);
        Require(Directory.GetFileSystemEntries(output).Single() == selected && GetFileName(selected) == GetFileName(report)
            && File.ReadAllBytes(selected).SequenceEqual(text), "Selected cross-block file was not isolated or changed");
        var all = Archives.Extract(path, output, null, true, null, null, default);
        Require(File.ReadAllBytes(Combine(all, GetFileName(binary))).SequenceEqual(raw), "Random payload mismatch");
        CheckFile(Combine(all, "끝.txt"));
    }

    private static void EngineEmpty(string dir, string ext, PackLevel level)
    {
        var source = Combine(dir, "자료");
        Directory.CreateDirectory(Combine(source, "빈 폴더"));
        File.WriteAllBytes(Combine(source, "empty.bin"), Array.Empty<byte>());
        string path = Archives.Pack(new[] { source }, Combine(dir, "empty" + ext), level, null, null, default);
        var info = Archives.Open(path, null, default);
        Require(info.UsesMoaEngine && info.UnpackedSize == 0, "Wrong empty archive reader or size");
        Archives.Test(path, null, null, default);
        var entry = info.Entries.Single(e => !e.IsDirectory);
        Require(Archives.Preview(path, entry.Index, null, 1, default).Length == 0, "Nonempty preview");
        var result = Archives.Extract(path, Combine(dir, "out"), null, true, null, null, default);
        Require(Directory.Exists(Combine(result, "빈 폴더")) && new FileInfo(Combine(result, "empty.bin")).Length == 0,
            "Empty members lost");
    }

    private static void RangeVerification(string dir)
    {
        // Store a raw block, then corrupt its payload without touching metadata.
        var bytes = new byte[(2 << 20) + 131072];
        new Random(481).NextBytes(bytes);
        string path = Combine(dir, "payload.dat");
        File.WriteAllBytes(path, bytes);
        foreach (string extension in new[] { ".moa", ".7z" })
        {
            var level = extension == ".moa" ? PackLevel.Store : PackLevel.Turbo;
            string archive = Archives.Pack(new[] { path }, Combine(dir, "bad" + extension), level,
                null, null, default);
            using (var output = new FileStream(archive, FileMode.Open, FileAccess.ReadWrite))
            {
                output.Position = 900000;
                int value = output.ReadByte();
                Require(value >= 0, "Stored block not present");
                output.Position--;
                output.WriteByte((byte)(value ^ 8));
            }
            string folder = Directory.CreateDirectory(Combine(dir, "out")).FullName;
            Expect<InvalidDataException>(() => Archives.Extract(archive, folder, null, true, null, null, default));
            Empty(folder);
            Expect<InvalidDataException>(() => Archives.Test(archive, null, null, default));
        }
    }

    private static void ReadBack(string dir)
    {
        // Change exactly one stored bit through a second view of the staging
        // handle. The checked output must detect it even with intact RAM input.
        string path = Combine(dir, "staging.bin");
        using var output = MoaEngine.VerifiedOutput.Open(path, FileMode.CreateNew, default);
        var data = new byte[750000];
        output.Write(data, 0, data.Length);
        output.Flush(true);
        using (var map = MemoryMappedFile.CreateFromFile(output, null, 0, MemoryMappedFileAccess.ReadWrite,
            HandleInheritability.None, true))
        using (var view = map.CreateViewAccessor())
        {
            view.Write(702473, (byte)4);
            view.Flush();
        }
        Expect<InvalidDataException>(() => output.Dispose());
        Require(File.ReadAllBytes(path)[702473] == 4, "Write fault was not injected");
    }

    private static void StreamedTurbo(string dir)
    {
        string input = Combine(dir, "large.bin");
        byte[] chunk = new byte[1 << 20];
        new Random(72).NextBytes(chunk);
        using (var file = File.Create(input))
        {
            for (int i = 0; i < 34; i++)
            {
                file.Write(chunk, 0, chunk.Length / 2);
                file.Write(new byte[chunk.Length / 2], 0, chunk.Length / 2);
            }
        }
        string path = Archives.Pack(new[] { input }, Combine(dir, "stream.7z"), PackLevel.Turbo, null, null, default);
        Require(Archives.Open(path, null, default).UsesMoaEngine, "Wrong streaming reader");
        var result = Archives.Extract(path, Combine(dir, "out"), null, true, null, null, default);
        using var sha = System.Security.Cryptography.SHA256.Create();
        using var before = File.OpenRead(input);
        using var after = File.OpenRead(result);
        Require(sha.ComputeHash(before).SequenceEqual(sha.ComputeHash(after)), "Streamed payload changed");
    }

    private static void DuplicateBlocks(string dir)
    {
        var block = new byte[1 << 20];
        new Random(456).NextBytes(block);
        var inputs = new[] { Combine(dir, "original.bin"), Combine(dir, "copy.bin") };
        foreach (var input in inputs) File.WriteAllBytes(input, block);
        var path = Archives.Pack(inputs, Combine(dir, "duplicates.moa"), PackLevel.Maximum, null, null, default);
        var info = Archives.Open(path, null, default);
        Require(info.UsesMoaEngine && info.UnpackedSize == block.Length * 2 &&
            info.PackedSize < block.Length + 4096, "Identical random blocks were stored twice");
        Archives.Test(path, null, null, default);
        int copy = info.Entries.Single(e => e.Name == "copy.bin").Index;
        var selected = Archives.Extract(path, Combine(dir, "out"), new[] { copy }, true, null, null, default);
        Require(GetFileName(selected) == "copy.bin" && File.ReadAllBytes(selected).SequenceEqual(block),
            "A reused block must be readable without extracting the original file");
    }

    private static void EngineDamage(string dir, string ext, PackLevel level)
    {
        var source = Write(dir, "file.bin");
        var path = Archives.Pack(new[] { source }, Combine(dir, "broken" + ext), level, null, null, default);
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        var data = File.ReadAllBytes(path);
        // The payload follows the 8-byte MOA magic or 32-byte 7z start header.
        int start = ext == ".moa" ? 8 : 32;
        data[start] ^= 0x33;
        File.WriteAllBytes(path, data);
        Require(Archives.Open(path, null, default).UsesMoaEngine, "A payload error should not corrupt the index");
        Expect<InvalidDataException>(() => Archives.Test(path, null, null, default));
        Expect<InvalidDataException>(() => Archives.Preview(path, 0, null, 1024, default));
        Expect<InvalidDataException>(() => Archives.Extract(path, output, null, true, null, null, default));
        Empty(output);
        data[start] ^= 0x33;
        // Damage the last index byte, leaving the MOA footer intact.
        data[data.Length - (ext == ".moa" ? 17 : 1)] ^= 1;
        File.WriteAllBytes(path, data);
        Expect<InvalidDataException>(() => Archives.Open(path, null, default));
        Expect<InvalidDataException>(() => Archives.Extract(path, output, null, true, null, null, default));
        Empty(output);
    }

    private static void Smart(string dir, string ext)
    {
        var source = Write(dir, "원본.txt");
        var path = Archives.Pack(new[] { source }, Combine(dir, "묶음" + ext), PackLevel.Store, null, null, default);
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        var first = Archives.Extract(path, output, null, true, null, null, default);
        Require(first == Combine(output, "원본.txt"), "Unexpected wrapper folder");
        File.WriteAllText(first, "preserve");
        var next = Archives.Extract(path, output, null, true, null, null, default);
        Require(first != next && File.ReadAllText(first) == "preserve", "Existing file replaced");
        CheckFile(next);
        var wrapped = Archives.Extract(path, output, null, false, null, null, default);
        Require(wrapped == Combine(output, "묶음"), "Missing wrapper");
        CheckFile(Combine(wrapped, "원본.txt"));
        var another = Archives.Extract(path, output, null, false, null, null, default);
        Require(another != wrapped, "Existing folder reused");
        CheckFile(Combine(another, "원본.txt"));
    }

    private static void PackCollisions(string dir)
    {
        var first = Write(dir, "A/report.txt");
        var second = Write(dir, "B/REPORT.txt");
        var dest = Combine(dir, "archive.zip");
        Expect<IOException>(() => Archives.Pack(new[] { first, second }, dest, PackLevel.Fast, null, null, default));
        Require(!File.Exists(dest), "Conflicting inputs produced a partial archive");
        File.WriteAllText(dest, "preserve");
        Expect<IOException>(() => Archives.Pack(new[] { first }, dest, PackLevel.Fast, null, null, default));
        Require(File.ReadAllText(dest) == "preserve", "Existing archive overwritten");
    }

    private static void SplitVolumes(string dir, string extension)
    {
        var file = Write(dir, "원본.txt");
        var path = Archives.Pack(new[] { file }, Combine(dir, "분할" + extension), PackLevel.Fast, null, null, default);
        var data = File.ReadAllBytes(path);
        File.Delete(path);
        int chunk = (data.Length + 2) / 3;
        for (int i = 0; i < 3; i++)
            File.WriteAllBytes($"{path}.{i + 1:000}", data.Skip(i * chunk).Take(chunk).ToArray());

        string first = path + ".001";
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        Require(Archives.Open(first, null, default).Entries.Single().Name == GetFileName(file),
            "Volume listing did not expose the original member");
        var result = Archives.Extract(first, output, null, true, null, null, default);
        CheckFile(result);
        File.Delete(result);
        File.Delete(path + ".003");
        Expect<InvalidDataException>(() => Archives.Extract(first, output, null, true, null, null, default));
        Empty(output);
    }

    private static void WriteVolumes(string dir, string extension, PackLevel level = PackLevel.Store)
    {
        const int chunk = 1024 * 1024;
        var payload = new byte[chunk * 5 / 2];
        new Random(42).NextBytes(payload);
        var input = Combine(dir, "큰 파일.bin");
        File.WriteAllBytes(input, payload);
        string volumes = Directory.CreateDirectory(Combine(dir, "volumes")).FullName;
        string path = Combine(volumes, "나눔" + extension);
        string Pack() => Archives.Pack(new[] { input }, path, level, null, null, default, chunk);

        foreach (string number in new[] { ".001", ".002", ".009" })
        {
            string existing = path + number;
            File.WriteAllText(existing, "preserve");
            Expect<IOException>(() => Pack());
            Require(Directory.GetFileSystemEntries(volumes).Single() == existing &&
                File.ReadAllText(existing) == "preserve", "Part collision overwrote a file or left partial output");
            File.Delete(existing);
        }

        bool independent = extension == ".moa" || level == PackLevel.Turbo;
        if (independent)
        {
            using var stop = new CancellationTokenSource();
            Expect<OperationCanceledException>(() => Archives.Pack(new[] { input }, path, level, null,
                new CancelAfterStart(stop), stop.Token, chunk));
            Empty(volumes);
        }

        string first = Pack();
        Require(first == path + ".001" && Directory.GetFileSystemEntries(volumes).Length == 3,
            "Wrong volume count or first part");
        Require(new FileInfo(first).Length == chunk && new FileInfo(path + ".002").Length == chunk,
            "Full volumes do not match requested split size");
        long last = new FileInfo(path + ".003").Length;
        Require(last > chunk / 2 && last <= chunk, "Incorrect last volume size");
        Archives.Test(first, null, null, default);
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        if (independent)
        {
            var info = Archives.Open(first, null, default);
            Require(info.UsesMoaEngine && info.PackedSize == 2 * chunk + last, "Wrong split reader or byte count");
            using var stop = new CancellationTokenSource();
            Expect<OperationCanceledException>(() => Archives.Extract(first, output, null, true, null,
                new CancelAfterStart(stop), stop.Token));
            Empty(output);
        }
        string result = Archives.Extract(first, output, null, true, null, null, default);
        Require(File.ReadAllBytes(result).SequenceEqual(payload), "Reassembled contents differ");
    }

    private static void Span(string dir, string extension, string? password = null)
    {
        const int chunk = 65536;
        var payload = new byte[16 * chunk + 123];
        new Random(27).NextBytes(payload);
        string first = Write(dir, "문서 📁.txt"), middle = Combine(dir, "다중 조각.bin"), tail = Write(dir, "마지막.txt");
        File.WriteAllBytes(middle, payload);
        string[] inputs = { first, middle, tail };
        string target = Directory.CreateDirectory(Combine(dir, "결과")).FullName;
        string path = Combine(target, "부분 압축" + extension);
        bool zip = extension == ".zip";
        string Part(int index) => ChangeExtension(path, zip ? ".z" + index.ToString("D2") : $".vol{index}.egg");
        using (var stop = new CancellationTokenSource())
            Expect<OperationCanceledException>(() => Archives.Pack(inputs, path, PackLevel.Normal, password,
                new CancelAfterStart(stop), stop.Token, chunk, zip));
        Empty(target);
        string created = Archives.Pack(inputs, path, PackLevel.Normal, password, null, default, chunk, zip);
        Require(created == (zip ? path : Part(1)), "Entry point for a spanned archive");
        string[] parts = Directory.GetFiles(target);
        Require(parts.Length == 17 && parts.All(f => new FileInfo(f).Length <= chunk), "Part capacity");
        var output = Directory.CreateDirectory(Combine(dir, "풀기")).FullName;
        if (password != null)
        {
            Expect<PasswordRequiredException>(() => Archives.Test(Part(2), "wrong", null, default));
            Expect<PasswordRequiredException>(() => Archives.Extract(Part(10), output, null, true, null, null, default));
            Empty(output);
        }
        Archives.Test(Part(1), password, null, default);
        var archive = Archives.Open(Part(10), password, default);
        Require(archive.Entries.Count == 3 && archive.UnpackedSize == payload.Length + 2 * Payload.Length,
            "List middle part");
        var end = archive.Entries.Single(item => item.Name == GetFileName(tail));
        Require(Archives.Preview(Part(2), end.Index, password, Payload.Length, default).SequenceEqual(Payload),
            "Preview from a different part");
        CheckFile(Archives.Extract(Part(10), output, new[] { end.Index }, true, password, null, default));
        Require(Directory.GetFiles(output).Single() == Combine(output, GetFileName(tail)), "Selected extraction");
        File.Delete(Combine(output, GetFileName(tail)));
        using (var stop = new CancellationTokenSource())
            Expect<OperationCanceledException>(() => Archives.Extract(Part(10), output, null, true, password,
                new CancelAfterStart(stop), stop.Token));
        Empty(output);
        string folder = Archives.Extract(Part(2), output, null, true, password, null, default);
        Require(folder == Combine(output, "부분 압축") &&
            File.ReadAllBytes(Combine(folder, GetFileName(middle))).SequenceEqual(payload), "Reassembled payload and name");
        foreach (var part in parts) File.Delete(part);
        Empty(target);
    }

    // One USTAR header, one padded data block and two end blocks. Compute the
    // checksum as if its field contained eight spaces, per the USTAR format.
    private static byte[] BuildTar()
    {
        byte[] tar = new byte[4 * 512];
        void Put(int offset, string value) => Encoding.ASCII.GetBytes(value).CopyTo(tar, offset);
        Put(0, "note.txt");
        Put(100, "0000644");
        Put(108, "0000000");
        Put(116, "0000000");
        Put(124, Convert.ToString(Payload.Length, 8).PadLeft(11, '0'));
        Put(136, "14400000000");
        Put(148, "        ");
        Put(156, "0");
        Put(257, "ustar");
        Put(263, "00");
        int sum = tar.Take(512).Sum(b => (int)b);
        Put(148, Convert.ToString(sum, 8).PadLeft(6, '0') + "\0 ");
        Payload.CopyTo(tar, 512);
        return tar;
    }

    private static void CompressedTar(string dir, string extension)
    {
        string path = Combine(dir, "묶음" + extension);
        var tar = BuildTar();
        void Compress()
        {
            using var gzip = new GZipStream(File.Create(path), CompressionMode.Compress);
            gzip.Write(tar, 0, tar.Length);
        }
        Compress();
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        var inner = extension == ".tgz"
            ? Archives.Extract(path, output, null, true, null, null, default, false)
            : Archives.Extract(path, output, null, true, null, null, default);
        Require(GetFileName(inner) == "묶음.tar" && File.ReadAllBytes(inner).SequenceEqual(tar),
            "Single-layer mode did not preserve the TAR");
        File.Delete(inner);

        var result = Archives.Extract(path, output, null, true, null, null, default, true);
        Require(result == Combine(output, "note.txt") && Directory.GetFileSystemEntries(output).Single() == result,
            "Nested extraction did not publish only the inner contents");
        CheckFile(result);
        File.Delete(result);

        var wrapped = Archives.Extract(path, output, null, false, null, null, default, true);
        Require(wrapped == Combine(output, "묶음"), "Unexpected extension in nested output folder");
        CheckFile(Combine(wrapped, "note.txt"));
        Directory.Delete(wrapped, true);

        tar[0] ^= 1; // Invalidate the TAR checksum while leaving the outer GZip valid.
        Compress();
        Expect<InvalidDataException>(() => Archives.Extract(path, output, null, true, null, null, default, true));
        Empty(output);
    }

    private static void PackRollback(string dir)
    {
        var source = Write(dir, "data.txt");
        var dest = Combine(dir, "inside.zip");
        using (File.Open(source, FileMode.Open, FileAccess.Read, FileShare.None))
            Expect<IOException>(() => Archives.Pack(new[] { dir }, dest, PackLevel.Fast, null, null, default));
        Require(Directory.GetFileSystemEntries(dir).Single() == source, "Temporary output was not removed");

        File.WriteAllBytes(Combine(dir, "empty.txt"), Array.Empty<byte>());
        Archives.Pack(new[] { dir }, dest, PackLevel.Fast, null, null, default);
        var files = Archives.Open(dest, null, default).Entries.Where(x => !x.IsDirectory).ToArray();
        Require(files.Length == 2 && files.Any(x => x.Name == "data.txt") &&
            files.Any(x => x.Name == "empty.txt" && x.Size == 0), "Output included itself or lost an input");
    }

    private static void LongPaths(string dir)
    {
        var source = Combine(dir, "source");
        var nested = Combine(Enumerable.Repeat(new string('가', 48), 7).ToArray());
        Write(Extended(source), Combine(nested, "내용.txt"));
        var path = Archives.Pack(new[] { source }, Combine(dir, "long.7z"), PackLevel.Fast, null, null, default);
        var result = Archives.Extract(path, Combine(dir, "out"), null, true, null, null, default);
        CheckFile(Combine(Extended(result), nested, "내용.txt"));
    }

    private static void AesCrypt(string dir)
    {
        // Independent pyAesCrypt 6.1.1 fixture, UTF-16LE password and UTF-8 content.
        var bytes = Convert.FromBase64String(
            "QUVTAgAAG0NSRUFURURfQlkAcHlBZXNDcnlwdCA2LjEuMQCAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAMwcO1R7TTrXpOZbaTUbzB0ug0G0hF5UbtOb4FofGwUn" +
            "qnvbeB3Kg+vs/dVW0uUCnC+imd5vyvfWRoaAANvcgyxyR07hWbrzYwK3ezhZ0zfz28+bf1YLzmFODGyA4sPMrPBN" +
            "fvsNXsoGmT71skUeMpkJ/Df0VLa2Swo3ipnm51yqp3XUhlu4Ky7hCsRrJR3I1bU=");
        const string password = "서울!2026";
        string path = Combine(dir, "문서.txt.aes");
        string output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        File.WriteAllBytes(path, bytes);
        var entry = Archives.Open(path, null, default).Entries.Single();
        Require(entry.Encrypted && entry.Name == "문서.txt", "Encrypted filename");
        Expect<PasswordRequiredException>(() => Archives.Extract(path, output, null, true, "wrong", null, default));
        Empty(output);
        Archives.Test(path, password, null, default);
        string result = Archives.Extract(path, output, null, true, password, null, default);
        Require(File.ReadAllText(result) == "검사 ok", "Decrypted contents");
        File.Delete(result);
        bytes[bytes.Length - 1] ^= 1;
        File.WriteAllBytes(path, bytes);
        Expect<PasswordRequiredException>(() => Archives.Extract(path, output, null, true, password, null, default));
        Empty(output);
    }

    private static void LegacyKorean(string dir)
    {
        var path = Combine(dir, "legacy.zip");
        using (var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create, false, Encoding.GetEncoding(949)))
        using (var stream = zip.CreateEntry("한글.txt").Open())
            stream.Write(Payload, 0, Payload.Length);
        var data = File.ReadAllBytes(path);
        data[CentralDirectory(data) + 5] = 3; // Unix origin, legacy bytes with no UTF-8 flag
        File.WriteAllBytes(path, data);
        var result = Archives.Extract(path, dir, null, true, null, null, default);
        Require(GetFileName(result) == "한글.txt", "Failed to decode CP949 ZIP entry");
        CheckFile(result);
    }

    private static void Cancelled(string dir)
    {
        var file = Write(dir, "input.txt");
        var path = Combine(dir, "archive.zip");
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        var token = new CancellationToken(true);
        Expect<OperationCanceledException>(() => Archives.Pack(new[] { file }, path, PackLevel.Fast, null, null, token));
        Require(!File.Exists(path), "Cancelled pack published a result");
        Zip(path, "input.txt");
        Expect<OperationCanceledException>(() => Archives.Open(path, null, token));
        Expect<OperationCanceledException>(() => Archives.Test(path, null, null, token));
        Expect<OperationCanceledException>(() => Archives.Preview(path, 0, null, 1024, token));
        Expect<OperationCanceledException>(() => Archives.Extract(path, output, null, true, null, null, token));
        Empty(output);
    }

    // Inline progress avoids timing dependencies on a synchronization context or a timer.
    private sealed class CancelAfterStart(CancellationTokenSource stop) : IProgress<JobProgress>
    {
        public void Report(JobProgress job)
        {
            if (job.Percent is > 0 and < 100) stop.Cancel();
        }
    }

    private static void CancelDuringExtract(string dir, bool singleFile)
    {
        string path = Combine(dir, "cancel.zip");
        if (singleFile)
        {
            using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
            using var stream = zip.CreateEntry("large.bin").Open();
            var chunk = new byte[65536];
            for (int i = 0; i < 128; i++) stream.Write(chunk, 0, chunk.Length);
        }
        else Zip(path, Enumerable.Range(0, 100).Select(i => $"input{i}.txt").ToArray());
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        using var stop = new CancellationTokenSource();
        Expect<OperationCanceledException>(() => Archives.Extract(path, output, null, true, null,
            new CancelAfterStart(stop), stop.Token));
        Require(stop.IsCancellationRequested, "Extraction stopped without progress");
        Empty(output);
    }

    // Build external fixtures through the framework ZIP implementation, bypassing Archives.Pack.
    private static void Zip(string path, params string[] names)
    {
        using var zip = new ZipArchive(File.Create(path), ZipArchiveMode.Create);
        foreach (var name in names)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(Payload, 0, Payload.Length);
        }
    }

    private static void UnsafePaths(string dir)
    {
        string path = Combine(dir, "untrusted.zip");
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        var sentinel = Combine(dir, "keep.txt");
        File.WriteAllText(sentinel, "preserve");
        foreach (var name in new[]
        {
            "../keep.txt", @"sub\..\keep.txt", sentinel, "data.txt:stream", "CON.txt",
            "trailing./file", "trailing ", "GOOD.TXT", "good.txt/nested"
        })
        {
            Zip(path, "good.txt", name);
            try { Expect<InvalidDataException>(() => Archives.Extract(path, output, null, true, null, null, default)); }
            catch (Exception ex) { throw new InvalidOperationException($"Unsafe entry '{name}'", ex); }
            Empty(output);
            Require(File.ReadAllText(sentinel) == "preserve", "File outside destination replaced");
        }
    }

    // The generated ZIPs have no comments. Read the central directory offset from EOCD.
    private static int CentralDirectory(byte[] data) => BitConverter.ToInt32(data, data.Length - 22 + 16);

    private static void SymbolicLink(string dir)
    {
        string path = Combine(dir, "link.zip");
        Zip(path, "link");
        // Set the Unix creator ID and symlink mode 0120777.
        var data = File.ReadAllBytes(path);
        int central = CentralDirectory(data);
        data[central + 5] = 3;
        BitConverter.GetBytes(0xa1ff0000u).CopyTo(data, central + 38);
        File.WriteAllBytes(path, data);
        Expect<InvalidDataException>(() => Archives.Open(path, null, default));
    }

    private static void Corrupt(string dir)
    {
        string path = Combine(dir, "broken.zip");
        var output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        Zip(path, "file.txt");
        // Damage the first compressed byte without altering the ZIP directory.
        var data = File.ReadAllBytes(path);
        int offset = 30 + BitConverter.ToUInt16(data, 26) + BitConverter.ToUInt16(data, 28);
        data[offset] ^= 0x7f;
        File.WriteAllBytes(path, data);
        Expect<InvalidDataException>(() => Archives.Test(path, null, null, default));
        Expect<InvalidDataException>(() => Archives.Extract(path, output, null, true, null, null, default));
        Empty(output);
    }
}
