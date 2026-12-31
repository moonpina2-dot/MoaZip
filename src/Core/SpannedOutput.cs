using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace MoaZip.Core;

// PKZIP and EGG have format-level volume headers and links. Keep a seekable
// view for local-header backpatching, storing just the part boundaries and
// central directory in memory. The entry point is published last.
internal sealed class SpannedOutput : Stream
{
    private readonly string target, prefix;
    private readonly long capacity;
    private readonly CancellationToken token;
    private readonly bool egg;
    private readonly List<long> starts = new();
    private readonly List<(int Disk, long Offset)> headers = new();
    private readonly List<string> temporary = new();
    private readonly HashSet<uint> volumeIds = new();
    private FileStream? file;
    private int current = -1;
    private long position, length;
    private MemoryStream? directory;
    private uint id;

    internal SpannedOutput(string target, long capacity, CancellationToken token, bool egg)
    {
        this.target = target;
        this.capacity = capacity;
        this.token = token;
        this.egg = egg;
        if (capacity < 65536) throw new IOException("표준 ZIP 및 EGG 분할 크기는 64 KB 이상으로 지정해 주세요.");
        prefix = Path.Combine(Path.GetDirectoryName(target)!, $".moazip-{Guid.NewGuid():N}.tmp-");
        CheckNames();
    }

    private int Disk => starts.Count - 1;
    private long Local => position - starts[Disk];
    private string Name(int index) => egg ? VolumeNames.EggVolume(target, index + 1) :
        index == Disk ? target : VolumeNames.ZipVolume(target, index + 1);

    private void CheckNames()
    {
        string folder = Path.GetDirectoryName(target)!;
        string stem = Path.GetFileNameWithoutExtension(target);
        foreach (string path in Directory.EnumerateFileSystemEntries(folder, stem + ".*"))
        {
            token.ThrowIfCancellationRequested();
            if (string.Equals(path, target, StringComparison.OrdinalIgnoreCase) ||
                (egg ? VolumeNames.EggPart(path) : VolumeNames.ZipPart(path) &&
                    VolumeNames.First(path).Equals(target, StringComparison.OrdinalIgnoreCase)) &&
                VolumeNames.BaseName(path).Equals(stem, StringComparison.OrdinalIgnoreCase))
                throw new IOException("같은 이름의 분할 파일이 있습니다. 다른 이름을 지정해 주세요. " + Path.GetFileName(path));
        }
    }

    internal void Begin()
    {
        NextDisk();
        if (!egg)
        {
            byte[] signature = BitConverter.GetBytes(ZipVolumes.Marker);
            Write(signature, 0, signature.Length);
        }
    }

    private void NextDisk()
    {
        token.ThrowIfCancellationRequested();
        if (Disk >= 99998) throw new IOException("조각이 너무 많습니다. 분할 크기를 늘려 주세요.");
        uint next = 0;
        if (egg)
        {
            do { next = BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0); }
            while (next == 0 || !volumeIds.Add(next));
            if (Disk >= 0)
            {
                Select(Disk);
                file!.Position = 25;
                file.Write(BitConverter.GetBytes(next), 0, 4);
            }
        }
        ClosePart();
        string name = prefix + temporary.Count;
        file = new FileStream(name, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
        temporary.Add(name);
        File.SetAttributes(name, FileAttributes.Hidden);
        starts.Add(length);
        current = Disk;
        if (egg)
        {
            Archives.WriteEggPrefix(file, next, id, split: true);
            id = next;
            position = length = length + file.Position;
        }
    }

    private void ClosePart()
    {
        if (file == null) return;
        using var last = file;
        file = null;
        current = -1;
        last.Flush(true);
    }

    private void Select(int index)
    {
        if (current == index) return;
        ClosePart();
        file = new FileStream(temporary[index], FileMode.Open, FileAccess.Write, FileShare.None, 65536);
        current = index;
    }

    internal void Reserve(int count)
    {
        if (position != length) throw new InvalidOperationException();
        if (count > capacity - (egg ? 33 : 0)) throw new IOException("파일 이름이 분할 크기보다 깁니다. 분할 크기를 늘려 주세요.");
        if (capacity - Local < count) NextDisk();
    }

    internal void BeginEntry(string name)
    {
        Reserve(Encoding.UTF8.GetByteCount(name) + 160);
        headers.Add((Disk, Local));
    }

    internal void BeginDirectory() => directory = new MemoryStream();

    internal void FinishZip()
    {
        using var index = directory!;
        directory = null;
        index.Position = 0;
        long start = 0, size = 0, here = 0;
        int startDisk = -1, lastDisk = -1;
        foreach (var header in headers)
        {
            token.ThrowIfCancellationRequested();
            var entry = new ZipVolumes.Record(index);
            entry.Move(header.Disk, header.Offset);
            Reserve(entry.Length);
            if (startDisk == -1) { startDisk = Disk; start = Local; }
            if (lastDisk != Disk) here = 0;
            lastDisk = Disk;
            ++here;
            size += entry.Length;
            entry.Write(this);
        }
        if (startDisk == -1) throw new InvalidOperationException();
        Reserve(98);
        ZipVolumes.WriteEnd(this, Disk, startDisk, lastDisk == Disk ? here : 0, headers.Count, size, start, Local);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (directory != null)
        {
            token.ThrowIfCancellationRequested();
            if (count > (256L << 20) - directory.Length) throw new IOException("분할 ZIP 목록이 너무 큽니다.");
            directory.Write(buffer, offset, count);
            return;
        }
        while (count > 0)
        {
            token.ThrowIfCancellationRequested();
            if (position == length && Local == capacity) NextDisk();
            int disk = Disk;
            if (position < starts[disk])
            {
                disk = starts.BinarySearch(position);
                if (disk < 0) disk = ~disk - 1;
            }
            Select(disk);
            long offsetOnDisk = position - starts[disk];
            long room = disk == Disk ? capacity - offsetOnDisk : starts[disk + 1] - position;
            int n = (int)Math.Min(count, room);
            if (file!.Position != offsetOnDisk) file.Position = offsetOnDisk;
            file.Write(buffer, offset, n);
            position += n;
            offset += n;
            count -= n;
            length = Math.Max(position, length);
        }
    }

    internal void Publish()
    {
        ClosePart();
        CheckNames();
        var published = new List<string>();
        try
        {
            for (int i = 0; i <= Disk; ++i)
            {
                token.ThrowIfCancellationRequested();
                int part = egg ? Disk - i : i;
                string dest = Name(part);
                File.SetAttributes(temporary[part], FileAttributes.Archive);
                Native.MoveFresh(temporary[part], dest, token);
                temporary[part] = "";
                published.Add(dest);
            }
        }
        catch
        {
            foreach (string name in published) File.Delete(name);
            throw;
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long next = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0, SeekOrigin.Current => position, SeekOrigin.End => length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        }));
        if (egg || directory != null || next < 0 || next > length) throw new IOException("압축 파일의 범위를 벗어났습니다.");
        return position = next;
    }

    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override bool CanSeek => !egg;
    public override long Length => length + (directory?.Length ?? 0);
    public override long Position { get => position + (directory?.Position ?? 0); set => Seek(value, SeekOrigin.Begin); }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() => file?.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            directory?.Dispose();
            try { file?.Dispose(); }
            finally { foreach (string name in temporary) if (name.Length > 0) File.Delete(name); }
        }
        base.Dispose(disposing);
    }
}
