using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace MoaZip.Core;

// A seekable, read-only view of the relevant range of each part. Files stay
// open without write sharing. Neither the input nor a merged copy is edited.
internal sealed class ReadVolumes : Stream
{
    private readonly List<(Stream Source, long Offset, bool Borrowed)> parts = new();
    private readonly List<long> starts = new();
    private long length;
    private long position;
    private int current;

    internal long? OriginalSize { get; set; }
    internal bool IsRarSet { get; private set; }
    internal Stream[] RarParts()
    {
        if (!IsRarSet) throw new InvalidOperationException();
        foreach (var part in parts) part.Source.Position = 0;
        return parts.Select(p => p.Source).ToArray();
    }
    internal int Count => parts.Count;
    internal long Start(int disk) => (uint)disk < starts.Count ? starts[disk] :
        throw new InvalidDataException("분할 압축 파일의 조각 번호가 올바르지 않습니다.");
    internal long DiskLength(int disk) => (disk + 1 == Count ? Length : Start(disk + 1)) - Start(disk);

    internal static Stream Open(string path, CancellationToken token)
    {
        if (VolumeNames.AcePart(path) || path.EndsWith(".ace", StringComparison.OrdinalIgnoreCase))
        {
            var parts = new ReadVolumes();
            parts.AppendPart(VolumeNames.First(path));
            return parts;
        }
        if (path.EndsWith(".pea", StringComparison.OrdinalIgnoreCase))
            return PeaReader.OpenVolumes(path, token);
        if (path.EndsWith(".egg", StringComparison.OrdinalIgnoreCase))
            return BlockArchive.OpenVolumes(path, true, token);
        if (path.EndsWith(".arj", StringComparison.OrdinalIgnoreCase) ||
            VolumeNames.AlzPart(path) && VolumeNames.First(path).EndsWith(".arj", StringComparison.OrdinalIgnoreCase))
            return OpenArj(path, token);
        if (VolumeNames.AlzPart(path) || path.EndsWith(".alz", StringComparison.OrdinalIgnoreCase))
            return BlockArchive.OpenVolumes(path, false, token);
        if (VolumeNames.RarPart(path) || (path.EndsWith(".rar", StringComparison.OrdinalIgnoreCase) &&
            VolumeNames.Exists(VolumeNames.RarVolume(path, 2)))) return OpenRar(path, token);
        if (VolumeNames.ZipPart(path) || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".zipx", StringComparison.OrdinalIgnoreCase))
            return ZipVolumes.Open(path, token);
        if (!VolumeNames.Numbered(path)) return OpenFile(path);
        var volumes = new ReadVolumes();
        try
        {
            string first = VolumeNames.First(path);
            int minimum = Math.Max(1, VolumeNames.Ordinal(path));
            for (int i = 1; ; i++)
            {
                token.ThrowIfCancellationRequested();
                string name = VolumeNames.NumberedPart(first, i);
                if (!VolumeNames.Exists(name))
                {
                    if (i <= minimum || VolumeNames.Exists(VolumeNames.NumberedPart(first, i + 1)))
                        throw VolumeNames.Missing(name);
                    break;
                }
                volumes.AppendPart(name);
            }
            return volumes;
        }
        catch { volumes.Dispose(); throw; }
    }

    private static Stream OpenArj(string path, CancellationToken token)
    {
        string first = VolumeNames.First(path);
        var parts = new ReadVolumes();
        try
        {
            for (int i = 0; i <= 99; ++i)
            {
                token.ThrowIfCancellationRequested();
                var name = i == 0 ? first : VolumeNames.AlzVolume(first, i + 2);
                parts.AppendPart(name);
                parts.Position = parts.Start(i);
                using var r = new BinaryReader(parts, System.Text.Encoding.UTF8, true);
                if (parts.DiskLength(i) < 15 || r.ReadUInt16() != 0xea60 || r.ReadUInt16() < 30)
                    throw new InvalidDataException("ARJ 조각의 헤더가 올바르지 않습니다.");
                parts.Position += 4;
                if ((r.ReadByte() & 4) != 0) continue;
                if (i < VolumeNames.Ordinal(path)) throw new InvalidDataException("ARJ 조각의 순서가 올바르지 않습니다.");
                parts.Position = 0;
                return parts;
            }
            throw new InvalidDataException("ARJ 조각 수를 확인해 주세요.");
        }
        catch { parts.Dispose(); throw; }
    }

    private static Stream OpenRar(string path, CancellationToken token)
    {
        var volumes = new ReadVolumes { IsRarSet = true };
        string first = VolumeNames.First(path);
        int ordinal = VolumeNames.Ordinal(path);
        bool named = VolumeNames.RarPart(first);
        int required = named ? ordinal : ordinal < 0 ? 1 : ordinal + 2;
        try
        {
            volumes.AppendPart(first);
            for (int i = 2; i <= (named ? 99999 : 901); ++i)
            {
                token.ThrowIfCancellationRequested();
                string name = VolumeNames.RarVolume(first, i);
                if (!VolumeNames.Exists(name))
                {
                    if (i <= required || VolumeNames.Exists(VolumeNames.RarVolume(first, i + 1)))
                        throw VolumeNames.Missing(name);
                    break;
                }
                volumes.AppendPart(name);
            }
            return volumes;
        }
        catch { volumes.Dispose(); throw; }
    }

    internal static FileStream OpenFile(string path, bool part = false)
    {
        string absolute = Native.ExtendedPath(path);
        if (part && !File.Exists(absolute)) throw VolumeNames.Missing(path);
        if ((File.GetAttributes(absolute) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("연결된 파일은 열 수 없습니다. " + Path.GetFileName(path));
        return new FileStream(absolute, FileMode.Open, FileAccess.Read, FileShare.Read, 65536);
    }

    internal void AppendPart(string path)
    {
        var stream = OpenFile(path, true);
        try { Append(stream, 0, stream.Length); }
        catch { stream.Dispose(); throw; }
    }

    // Takes ownership on success unless the caller retains the backing stream.
    internal void Append(Stream source, long offset, long count, bool borrowed = false)
    {
        if (offset < 0 || count <= 0 || offset > source.Length - count || count > long.MaxValue - length)
            throw new InvalidDataException("분할 압축 파일의 조각이 비었거나 크기가 올바르지 않습니다.");
        starts.Add(length);
        parts.Add((source, offset, borrowed));
        length += count;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (buffer == null) throw new ArgumentNullException(nameof(buffer));
        if (offset < 0 || count < 0 || count > buffer.Length - offset) throw new ArgumentOutOfRangeException();
        int bytes = 0;
        while (bytes < count && position < length)
        {
            if (current + 1 < parts.Count && position == starts[current + 1]) current++;
            var part = parts[current];
            long local = position - starts[current];
            if (part.Source.Position != part.Offset + local) part.Source.Position = part.Offset + local;
            int n = (int)Math.Min(count - bytes, DiskLength(current) - local);
            int read = part.Source.Read(buffer, offset + bytes, n);
            if (read == 0) throw new EndOfStreamException("분할 압축 파일의 일부를 읽을 수 없습니다.");
            position += read;
            bytes += read;
        }
        return bytes;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long target = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0, SeekOrigin.Current => position, SeekOrigin.End => length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        }));
        if (target < 0) throw new IOException("분할 압축 파일의 범위를 벗어났습니다.");
        int index = starts.BinarySearch(target);
        current = index >= 0 ? index : ~index - 1;
        return position = target;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => length;
    public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            foreach (var part in parts) if (!part.Borrowed) part.Source.Dispose();
            parts.Clear();
        }
        base.Dispose(disposing);
    }
}
