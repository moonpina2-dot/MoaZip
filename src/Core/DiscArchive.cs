using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using DiscUtils;
using DiscUtils.Iso9660;
using DiscUtils.Udf;
using DiscUtils.Wim;
using MoaEngine;

namespace MoaZip.Core;

// Read a disk image as a read-only file system. No mounting, drive letters,
// administrator privileges or file system paths from the image are required.
internal sealed class DiscArchive : IArchiveReader, IDisposable
{
    private readonly ReadVolumes? resources;
    private readonly List<DiscFileSystem> images = new();
    private readonly List<ArchiveItem> entries = new();
    private readonly List<(DiscFileSystem Image, string Path)> files = new();
    public IReadOnlyList<ArchiveItem> Entries => entries;
    internal string Format { get; private set; }

    internal DiscArchive(Stream source, string extension, CancellationToken token)
    {
        Format = extension.Substring(1).ToUpperInvariant();
        source.Position = 0;
        try
        {
            if (extension is ".wim" or ".esd")
            {
                using var r = new BinaryReader(source, System.Text.Encoding.UTF8, true);
                if (source.Length < 512 || r.ReadUInt64() != 0x4d4957534d) throw Invalid();
                source.Position = 16;
                if ((r.ReadUInt32() & 0x80000) != 0)
                    resources = WimResources.Map(source, token);
                source.Position = 42;
                if (r.ReadUInt16() != 1) throw new InvalidDataException("분할 WIM은 지원하지 않습니다.");
                if (r.ReadUInt32() is 0 or > 65535) throw Invalid();
                source.Position = 0;
                var wim = new WimFile(resources ?? source);
                for (int i = 0; i < wim.ImageCount; ++i)
                {
                    token.ThrowIfCancellationRequested();
                    var image = wim.GetImage(i);
                    images.Add(image);
                    string root = wim.ImageCount == 1 ? "" : (i + 1).ToString(CultureInfo.InvariantCulture);
                    Scan(image, root, token);
                }
            }
            else
            {
                bool udf = UdfReader.Detect(source);
                source.Position = 0;
                if (extension == ".udf" && !udf) throw Invalid();
                DiscFileSystem image = udf ? new UdfReader(source) : new CDReader(source, true, true);
                Format = udf ? "UDF" : "ISO";
                images.Add(image);
                Scan(image, "", token);
            }
        }
        catch (Exception ex)
        {
            Dispose();
            if (ex is OperationCanceledException or InvalidDataException or OutOfMemoryException) throw;
            throw Invalid(ex);
        }
    }

    private InvalidDataException Invalid(Exception? inner = null) =>
        new($"{Format} 이미지가 손상되었거나 이 이미지의 저장 방식을 지원하지 않습니다.", inner);

    private void Scan(DiscFileSystem image, string root, CancellationToken token)
    {
        var pending = new Stack<(string Path, int Depth)>();
        var paths = new ReadPaths();
        if (root.Length != 0)
        {
            entries.Add(new ArchiveItem { Path = root, IsDirectory = true });
            files.Add((image, ""));
        }
        pending.Push((@"\", 0));
        while (pending.Count != 0)
        {
            var (dir, depth) = pending.Pop();
            if (depth > 512) throw Invalid();
            token.ThrowIfCancellationRequested();
            foreach (var path in image.GetFileSystemEntries(dir))
            {
                token.ThrowIfCancellationRequested();
                FileAttributes attrs = image.GetAttributes(path);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException($"이미지 안의 링크는 풀 수 없습니다. {path}");
                bool folder = (attrs & FileAttributes.Directory) != 0;
                string name = paths.Add(path.TrimStart('\\'), folder);
                var item = new ArchiveItem
                {
                    IsDirectory = folder, Path = root.Length == 0 ? name : root + "\\" + name
                };
                if (folder) pending.Push((path, depth + 1));
                else if (image is WimFileSystem)
                {
                    // The WIM directory record's length is the metadata length.
                    // Take the size of the actual data resource instead.
                    using var stream = image.OpenFile(path, FileMode.Open, FileAccess.Read);
                    item.Size = stream.Length;
                }
                else item.Size = image.GetFileLength(path);
                var stamp = image.GetLastWriteTimeUtc(path);
                if (stamp.Year > 1601) item.Modified = stamp.ToLocalTime();
                entries.Add(item);
                files.Add((image, path));
            }
        }
    }

    public void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token)
    {
        var selected = indexes ?? Enumerable.Range(0, entries.Count).ToArray();
        long total = selected.Sum(i => entries[i].Size), done = 0;
        int last = -1;
        var buffer = new byte[131072];
        foreach (int i in selected)
        {
            token.ThrowIfCancellationRequested();
            using var output = create?.Invoke(i);
            if (entries[i].IsDirectory) continue;
            var (image, path) = files[i];
            using var input = image.OpenFile(path, FileMode.Open, FileAccess.Read);
            long left = entries[i].Size;
            using var hash = image is WimFileSystem && left > 0 ? SHA1.Create() : null;
            while (left > 0)
            {
                token.ThrowIfCancellationRequested();
                int n = input.Read(buffer, 0, (int)Math.Min(left, buffer.Length));
                if (n <= 0) throw Invalid();
                hash?.TransformBlock(buffer, 0, n, null, 0);
                output?.Write(buffer, 0, n);
                left -= n;
                done += n;
                int percent = (int)(99.0 * done / total);
                if (percent > last) progress?.Invoke(last = percent, i);
            }
            if (input.ReadByte() != -1) throw Invalid();
            if (hash != null)
            {
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                if (!hash.Hash.SequenceEqual(((WimFileSystem)image).GetFileHash(path))) throw Invalid();
            }
        }
    }

    public void Dispose()
    {
        foreach (var image in images) image.Dispose();
        images.Clear();
        resources?.Dispose();
    }
}
