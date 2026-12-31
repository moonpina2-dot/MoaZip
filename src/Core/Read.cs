using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MoaZip.Core;

public static partial class Archives
{
    public static ArchiveInfo Open(string path, string? password, CancellationToken token, int nameCodePage = 0)
    {
        if (nameCodePage == 0 && string.IsNullOrEmpty(password) && Accelerated.Open(path, token) is ArchiveInfo info)
            return info;
        using var session = new ReadSession(path, password, token, nameCodePage);
        return session.Info;
    }

    public static void Test(string path, string? password, IProgress<JobProgress>? progress, CancellationToken token, int nameCodePage = 0)
    {
        if (nameCodePage == 0 && string.IsNullOrEmpty(password) && Accelerated.Try(Accelerated.Operation.Test, path, progress, token) != null)
            return;
        using var session = new ReadSession(path, password, token, nameCodePage);
        session.Run(null, true, null, progress);
        progress?.Report(new JobProgress(100, Path.GetFileName(path)));
    }

    public static byte[] Preview(string path, int index, string? password, int maxBytes, CancellationToken token, int nameCodePage = 0)
    {
        if (nameCodePage == 0 && string.IsNullOrEmpty(password) && Accelerated.Preview(path, index, maxBytes, token) is byte[] data)
            return data;
        using var session = new ReadSession(path, password, token, nameCodePage);
        var entry = session.Info.Entries[index];
        if (entry.IsDirectory) throw new InvalidDataException("폴더는 미리 볼 수 없습니다.");
        if (entry.Size > maxBytes) throw new InvalidDataException("미리 보기 용량을 초과했습니다.");
        using var buffer = new PreviewBuffer(maxBytes);
        session.Run(new[] { index }, false, _ => buffer, null);
        return buffer.ToArray();
    }

    // Check every write, including for gzip and other formats with no stored size.
    private sealed class PreviewBuffer(int limit) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > limit - Length) throw new InvalidDataException("미리 보기 용량을 초과했습니다.");
            base.Write(buffer, offset, count);
        }
    }

    public static string Extract(string path, string folder, int[]? indexes, bool smart, string? password,
        IProgress<JobProgress>? progress, CancellationToken token) =>
        Extract(path, folder, indexes, smart, password, progress, token, false);

    public static bool IsCompressedTar(string path)
    {
        string file = Path.GetFileName(path).ToLowerInvariant();
        return Path.GetExtension(file) is ".tgz" or ".txz" or ".tbz" or ".tbz2" or ".tzst" or ".tlz" or ".tlz4" or ".tbr" or ".taz" ||
            (Path.GetExtension(Path.GetFileNameWithoutExtension(file)) == ".tar" &&
             Path.GetExtension(file) is ".gz" or ".xz" or ".bz2" or ".zst" or ".lzma" or ".lz" or
                 ".zstd" or ".gzip" or ".bzip2" or ".bz" or ".lz4" or ".br" or ".z");
    }

    public static string Extract(string path, string folder, int[]? indexes, bool smart, string? password,
        IProgress<JobProgress>? progress, CancellationToken token, bool unpackTar, int nameCodePage = 0)
    {
        token.ThrowIfCancellationRequested();
        var selected = indexes?.Distinct().OrderBy(i => i).ToArray();
        if (selected?.Length == 0) throw new InvalidOperationException("압축을 풀 항목을 선택하세요.");
        if (nameCodePage == 0 && string.IsNullOrEmpty(password) && Accelerated.Try(Accelerated.Operation.Extract, path, progress,
            token, folder: folder, smart: smart, selection: selected) is string extracted)
            return extracted;
        using var session = new ReadSession(path, password, token, nameCodePage);
        var info = session.Info;
        var entries = selected == null ? info.Entries : selected.Select(i => info.Entries[i]).ToArray();
        if (entries.Any(e => e.Encrypted) && string.IsNullOrEmpty(password))
            throw new PasswordRequiredException("암호가 필요한 압축 파일입니다.");
        folder = Path.GetFullPath(folder);
        CheckSpace(folder, entries);
        Directory.CreateDirectory(Native.ExtendedPath(folder));
        using var stage = new ReadStage(folder, info.FilePath, info.UsesMoaEngine ? token : null);
        if (unpackTar && IsCompressedTar(path) && info.Entries.Count == 1 && !entries[0].IsDirectory &&
            info.Format is "GZIP" or "BZIP2" or "XZ" or "ZSTD" or "LZMA" or "LZIP" or "LZ4" or "BROTLI" or "Z")
        {
            // Only unwrap one known TAR layer. The random staging directory and the
            // original archive's zone mark apply even if the inner header has a name.
            var tar = new Entry { Path = "intermediate.tar" };
            session.Run(selected, false, _ => stage.Open(tar), new Phase(progress, 0, "TAR 읽기"));
            using var inner = new ReadSession(stage.IntermediatePath(tar), null, token);
            if (inner.Info.Format != "TAR") throw new InvalidDataException("안쪽 파일이 TAR 형식이 아닙니다.");
            CheckSpace(folder, inner.Info.Entries);
            using var output = new ReadStage(folder, info.FilePath);
            inner.Run(null, false, output.Open, new Phase(progress, 50, "TAR 풀기"));
            string name = ReadPaths.DefaultName(ReadPaths.DefaultName(info.FilePath), container: true);
            string published = output.Commit(inner.Info.Entries, smart, token, name);
            progress?.Report(new JobProgress(100, Path.GetFileName(published)));
            return published;
        }
        session.Run(selected, false, stage.Open, progress);
        string result = stage.Commit(entries, smart, token);
        progress?.Report(new JobProgress(100, Path.GetFileName(result)));
        return result;
    }

    private sealed class Phase(IProgress<JobProgress>? progress, int offset, string name) : IProgress<JobProgress>
    {
        public void Report(JobProgress value) =>
            progress?.Report(new JobProgress(offset + value.Percent / 2, name + "    " + value.Detail));
    }

    private static void CheckSpace(string folder, IEnumerable<Entry> entries)
    {
        string drive = Path.GetPathRoot(folder);
        if (drive.Length > 1 && drive[1] == ':' &&
            new DriveInfo(drive).AvailableFreeSpace < entries.Where(e => e.SizeKnown).Sum(e => e.Size))
            throw new IOException("압축을 풀 드라이브에 여유 공간이 부족합니다.");
    }
}

// Validate the complete namespace before writing. A folder may be implicit in
// another entry's path, then appear explicitly later in the same archive.
internal sealed class ReadPaths
{
    private static readonly char[] Invalid = Path.GetInvalidFileNameChars();
    // Store each segment once. Keeping a full path for each ancestor would
    // make a single deeply nested member require quadratic memory.
    private sealed class Node(string name, bool directory, bool listed)
    {
        public readonly string Name = name;
        public readonly bool Directory = directory;
        public bool Listed = listed;
        public Dictionary<string, Node>? Children;
    }
    private readonly Node root = new("", true, false);

    public string Add(string value, bool directory)
    {
        string path = value.Replace('/', '\\');
        if (directory && path.EndsWith("\\", StringComparison.Ordinal)) path = path.Substring(0, path.Length - 1);
        int start = 0;
        while (start + 1 < path.Length && path[start] == '.' && path[start + 1] == '\\') start += 2;
        if (start > 0) path = path.Substring(start);
        if (directory && path == ".") return ".";
        if (path.Length >= 32767) throw new InvalidDataException("Windows 경로 길이 제한을 초과했습니다.");
        var parent = root;
        string[] components = path.Split('\\');
        // Recursive directory cleanup in .NET Framework cannot safely unwind
        // arbitrarily deep trees. Reject them before any directory is created.
        if (components.Length > 512) throw new InvalidDataException("폴더가 512단계보다 깊어 압축을 풀 수 없습니다.");
        for (int i = 0; i < components.Length; ++i)
        {
            var part = components[i];
            if (!ValidName(part)) throw new InvalidDataException($"Windows에서 안전하게 풀 수 없는 경로입니다. {value}");
            bool leaf = i == components.Length - 1;
            bool folder = !leaf || directory;
            var children = parent.Children ??= new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
            if (!children.TryGetValue(part, out var child))
                children.Add(part, child = new Node(part, folder, leaf));
            else if (part != child.Name || !child.Directory || !folder || (leaf && child.Listed))
                throw new InvalidDataException($"이름이 중복되거나 파일과 폴더가 충돌합니다. {path}");
            else if (leaf) child.Listed = true;
            parent = child;
        }
        return path;
    }

    private static bool ValidName(string part)
    {
        if (part.Length == 0 || part.Length > 255 || part.IndexOfAny(Invalid) >= 0 || part.IndexOf('\uF05C') >= 0 ||
            part[part.Length - 1] is ' ' or '.') return false;
        string stem = part.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "PRN" or "AUX" or "CON" or "NUL" or "CONIN$" or "CONOUT$" or "CLOCK$") return false;
        return stem.Length != 4 || "0123456789¹²³".IndexOf(stem[3]) < 0 ||
            !(stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal));
    }

    public static string DefaultName(string archive, bool container = false)
    {
        string name = VolumeNames.BaseName(archive);
        if (!ValidName(name)) name = "압축 해제";
        if (container) return name;
        string ext = Path.GetExtension(archive).ToLowerInvariant();
        return ext is ".tgz" or ".tbz" or ".tbz2" or ".txz" or ".tzst" or ".tlz" or ".tlz4" or ".tbr" or ".taz" ? name + ".tar" : name;
    }
}
