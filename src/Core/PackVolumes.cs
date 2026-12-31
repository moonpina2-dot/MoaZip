using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace MoaZip.Core;

// Expose numbered volumes as one seekable output. The 7-Zip writer can revisit
// earlier headers even after writing the payload to later parts.
internal sealed class PackVolumes : Stream
{
    private readonly string target;
    private readonly string staging;
    private readonly long capacity;
    private readonly CancellationToken token;
    private readonly bool verify;
    private FileStream? current;
    private long currentIndex;
    private long length, position, parts;

    internal PackVolumes(string target, long capacity, CancellationToken token, bool verify)
    {
        this.target = target;
        this.capacity = capacity;
        this.token = token;
        this.verify = verify;
        staging = Path.Combine(Path.GetDirectoryName(target)!, $".moazip-{Guid.NewGuid():N}.tmp");
        CheckNames();
    }

    private static string Part(string path, long index) =>
        path + "." + (index + 1).ToString("D3", CultureInfo.InvariantCulture);

    private void CheckNames()
    {
        // An orphaned .004 would silently append old data to a three-part archive.
        string prefix = Path.GetFileName(target) + ".";
        foreach (string path in Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(target)!, prefix + "*"))
        {
            token.ThrowIfCancellationRequested();
            string name = Path.GetFileName(path);
            if (name.Length >= prefix.Length + 3 && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && name.Skip(prefix.Length).All(c => c >= '0' && c <= '9'))
                throw new IOException("같은 이름의 분할 파일이 있습니다. 다른 이름을 지정해 주세요. " + name);
        }
    }

    // Only one part needs an open handle at a time, regardless of archive size.
    private FileStream Select(long index)
    {
        token.ThrowIfCancellationRequested();
        if (current != null && currentIndex == index) return current;
        ClosePart();
        string path = Part(staging, index);
        bool create = index == parts;
        var mode = create ? FileMode.CreateNew : FileMode.Open;
        current = verify ? MoaEngine.VerifiedOutput.Open(path, mode, token)
            : new FileStream(path, mode, FileAccess.Write, FileShare.None, 65536);
        currentIndex = index;
        if (create)
        {
            parts++;
            File.SetAttributes(path, FileAttributes.Hidden);
        }
        return current;
    }

    private void ClosePart()
    {
        if (current == null) return;
        using var part = current;
        current = null;
        part.Flush(true);
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (position > length && count > 0) SetLength(position);
        while (count > 0)
        {
            FileStream part = Select(position / capacity);
            long local = position % capacity;
            if (part.Position != local) part.Position = local;
            int bytes = (int)Math.Min(count, capacity - local);
            part.Write(buffer, offset, bytes);
            position += bytes;
            offset += bytes;
            count -= bytes;
            length = Math.Max(length, position);
        }
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long next = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0, SeekOrigin.Current => position, SeekOrigin.End => length,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        }));
        if (next < 0) throw new IOException("분할 압축 파일의 범위를 벗어났습니다.");
        return position = next;
    }

    public override void SetLength(long value)
    {
        if (value < 0) throw new ArgumentOutOfRangeException(nameof(value));
        if (value < length)
        {
            ClosePart();
            long keep = value == 0 ? 0 : 1 + (value - 1) / capacity;
            while (parts > keep)
            {
                token.ThrowIfCancellationRequested();
                File.Delete(Part(staging, parts - 1));
                parts--;
            }
            if (value % capacity != 0) Select(keep - 1).SetLength(value % capacity);
            length = value;
            position = Math.Min(position, length);
        }
        while (length < value)
        {
            long local = length % capacity;
            long bytes = Math.Min(value - length, capacity - local);
            Select(length / capacity).SetLength(local + bytes);
            length += bytes;
        }
    }

    internal void Publish()
    {
        ClosePart();
        if (length == 0) throw new IOException("분할 압축 파일에 저장할 데이터가 없습니다.");
        CheckNames();
        long count = parts;
        try
        {
            // Publish .001 last so readers never see an incomplete set.
            while (parts > 0)
            {
                token.ThrowIfCancellationRequested();
                string path = Part(staging, parts - 1);
                File.SetAttributes(path, FileAttributes.Archive);
                Native.MoveFresh(path, Part(target, parts - 1), token);
                parts--;
            }
        }
        catch
        {
            // Only remove files successfully published by this job.
            for (long index = parts; index < count; index++) File.Delete(Part(target, index));
            throw;
        }
    }

    public override bool CanRead => false;
    public override bool CanWrite => true;
    public override bool CanSeek => true;
    public override long Length => length;
    public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
    public override void Flush() => current?.Flush();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            try { current?.Dispose(); }
            finally
            {
                for (long index = 0; index < parts; index++) File.Delete(Part(staging, index));
                parts = 0;
            }
        }
        base.Dispose(disposing);
    }
}
