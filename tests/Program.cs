using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using MoaZip.Core;
using static System.IO.Path;

namespace MoaZip.Tests;

// Each case has a fresh temporary directory. Never create fixtures in the source tree.
internal static class Program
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
        Run("nested .tar.gz and rollback", dir => CompressedTar(dir, ".tar.gz"));
        Run("nested .tgz and rollback", dir => CompressedTar(dir, ".tgz"));
        Run("duplicate source names and existing destination", PackCollisions);
        Run("locked input, rollback, self-inclusion", PackRollback);
        Run("long Windows paths", LongPaths);
        Run("legacy Korean ZIP filenames", LegacyKorean);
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
        var item = Archives.Open(path, secret, default).Entries.Single();
        Require(item.Encrypted, "File not marked encrypted");
        var preview = Archives.Preview(path, item.Index, secret, 1024, default);
        Require(preview.SequenceEqual(Payload), "Failed to preview encrypted file");
        CheckFile(Archives.Extract(path, output, null, true, secret, null, default));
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

    private static void WriteVolumes(string dir, string extension)
    {
        const int chunk = 1024 * 1024;
        var payload = new byte[chunk * 5 / 2];
        new Random(42).NextBytes(payload);
        var input = Combine(dir, "큰 파일.bin");
        File.WriteAllBytes(input, payload);
        string volumes = Directory.CreateDirectory(Combine(dir, "volumes")).FullName;
        string path = Combine(volumes, "나눔" + extension);
        string Pack() => Archives.Pack(new[] { input }, path, PackLevel.Store, null, null, default, chunk);

        foreach (string number in new[] { ".001", ".002", ".009" })
        {
            string existing = path + number;
            File.WriteAllText(existing, "preserve");
            Expect<IOException>(() => Pack());
            Require(Directory.GetFileSystemEntries(volumes).Single() == existing &&
                File.ReadAllText(existing) == "preserve", "Part collision overwrote a file or left partial output");
            File.Delete(existing);
        }

        string first = Pack();
        Require(first == path + ".001" && Directory.GetFileSystemEntries(volumes).Length == 3,
            "Wrong volume count or first part");
        Require(new FileInfo(first).Length == chunk && new FileInfo(path + ".002").Length == chunk,
            "Full volumes do not match requested split size");
        long last = new FileInfo(path + ".003").Length;
        Require(last > chunk / 2 && last <= chunk, "Incorrect last volume size");
        Archives.Test(first, null, null, default);
        string result = Archives.Extract(first, Combine(dir, "out"), null, true, null, null, default);
        Require(File.ReadAllBytes(result).SequenceEqual(payload), "Reassembled contents differ");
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
