using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace MoaZip.Core;

// 7-Zip's numbered .001 files are byte ranges of one logical archive. Retain
// read-only handles while decoding so a part can't change between seeks.
internal sealed class ReadVolumes : Stream
{
    private readonly List<FileStream> parts = new();
    private readonly List<long> starts = new();
    private readonly long length;
    private long position;
    private int current;

    internal static bool IsSplit(string path) => path.EndsWith(".7z.001", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".moa.001", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".zip.001", StringComparison.OrdinalIgnoreCase);

    internal static Stream Open(string path, CancellationToken token) =>
        IsSplit(path) ? new ReadVolumes(path, token) : OpenFile(path);

    private static FileStream OpenFile(string path) =>
        new(Native.ExtendedPath(path), FileMode.Open, FileAccess.Read, FileShare.Read, 65536);

    private ReadVolumes(string path, CancellationToken token)
    {
        try
        {
            string prefix = path.Substring(0, path.Length - 3);
            for (int i = 1; ; i++)
            {
                token.ThrowIfCancellationRequested();
                string name = prefix + i.ToString("D3", CultureInfo.InvariantCulture);
                if (i > 1 && !File.Exists(Native.ExtendedPath(name))) break;
                if ((File.GetAttributes(Native.ExtendedPath(name)) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("분할 압축 파일의 원본을 같은 폴더에 모아 주세요.");
                var stream = OpenFile(name);
                parts.Add(stream);
                if (stream.Length == 0) throw new InvalidDataException($"비어 있는 분할 압축 파일입니다. {name}");
                starts.Add(length);
                length = checked(length + stream.Length);
            }
        }
        catch { Dispose(); throw; }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        int bytes = 0;
        while (bytes < count && position < length)
        {
            if (current + 1 < parts.Count && position == starts[current + 1]) current++;
            var part = parts[current];
            long local = position - starts[current];
            if (part.Position != local) part.Position = local;
            int read = part.Read(buffer, offset + bytes, count - bytes);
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
        if (disposing) foreach (var part in parts) part.Dispose();
        base.Dispose(disposing);
    }
}
