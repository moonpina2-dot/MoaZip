using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace MoaZip.Core;

// DiscUtils handles the WIM directory and ordinary XPRESS/LZX resources.
// For LZMS, give it a seekable view with a private copy of the lookup table
// and lazy, uncompressed resources. Even a solid ESD uses just one cached
// block across all files. No file image is written back or mounted.
internal sealed class WimResources : Stream
{
    private const long SizeMask = 0x00ffffffffffffff;
    private const int MaxChunks = 4194304;
    private readonly Stream source;
    private readonly long start, packed;
    private readonly int blockSize, count, width;
    private readonly long[]? offsets;
    private readonly Cache cache;
    private long position;
    public override long Length { get; }

    private sealed class Cache(CancellationToken token)
    {
        internal readonly CancellationToken Token = token;
        internal byte[] Bytes = Array.Empty<byte>();
        internal long Position = -1;
    }

    [DllImport("cabinet.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CreateDecompressor(uint algorithm, IntPtr allocator, out IntPtr handle);

    [DllImport("cabinet.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool Decompress(IntPtr handle, byte[] src, UIntPtr size, [Out] byte[] dst,
        UIntPtr capacity, out UIntPtr actual);

    [DllImport("cabinet.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseDecompressor(IntPtr handle);

    private static InvalidDataException Invalid() =>
        new("WIM 또는 ESD 데이터 블록의 위치나 크기가 올바르지 않습니다.");

    private static void Put(byte[] data, int offset, long value) =>
        Buffer.BlockCopy(BitConverter.GetBytes(value), 0, data, offset, 8);

    internal static ReadVolumes Map(Stream input, CancellationToken token)
    {
        var cache = new Cache(token);
        var view = new ReadVolumes();
        input.Position = 0;
        using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, true);
        byte[] header = reader.ReadBytes(208);
        int chunk = BitConverter.ToInt32(header, 20);
        long packed = BitConverter.ToInt64(header, 48), offset = BitConverter.ToInt64(header, 56);
        long size = BitConverter.ToInt64(header, 64);
        if ((packed & SizeMask) != size || size <= 0 || size > 256L << 20 || size % 50 != 0 ||
            offset < 208 || offset > input.Length - size) throw Invalid();
        input.Position = offset;
        byte[] records = reader.ReadBytes((int)size);
        if (records.Length != size) throw Invalid();
        Put(header, 56, input.Length);
        view.Append(new MemoryStream(header, false), 0, header.Length);
        view.Append(input, header.Length, input.Length - header.Length, true);
        view.Append(new MemoryStream(records, false), 0, size);
        long solid = -1, solidBytes = 0;
        for (int i = 0; i < records.Length; i += 50)
        {
            token.ThrowIfCancellationRequested();
            int flags = records[i + 7];
            if ((flags & 8) != 0) throw new InvalidDataException("분할 WIM은 지원하지 않습니다.");
            long bytes = BitConverter.ToInt64(records, i) & SizeMask;
            long location = BitConverter.ToInt64(records, i + 8);
            long length = BitConverter.ToInt64(records, i + 16);
            if ((flags & 16) != 0 && length != 1L << 32)
            {
                if (solid < 0 || location < 0 || length != 0 || location > solidBytes - bytes) throw Invalid();
                Put(records, i, bytes);
                Put(records, i + 8, checked(solid + location));
                Put(records, i + 16, bytes);
                continue;
            }
            if (location < 0 || location > input.Length - bytes || length < 0 || length > SizeMask) throw Invalid();
            if ((flags & 16) != 0)
            {
                if (bytes < 20) throw Invalid();
                input.Position = location;
                long total = reader.ReadInt64();
                int step = reader.ReadInt32(), codec = reader.ReadInt32();
                if (codec != 3) throw new InvalidDataException("이 ESD 솔리드 압축 방식은 지원하지 않습니다.");
                if (solid < 0) solid = view.Length;
                if (solid + solidBytes != view.Length) throw Invalid();
                var block = new WimResources(input, location + 16, bytes - 16, total, step, true, cache);
                view.Append(block, 0, total);
                solidBytes = checked(solidBytes + total);
                Array.Clear(records, i, 24);
            }
            else if ((flags & 4) != 0)
            {
                var block = new WimResources(input, location, bytes, length, chunk, false, cache);
                Put(records, i, length | ((long)(flags & ~4) << 56));
                Put(records, i + 8, view.Length);
                view.Append(block, 0, length);
            }
        }
        return view;
    }

    private WimResources(Stream input, long offset, long bytes, long length, int step, bool solid, Cache cache)
    {
        if (step is < 4096 or > (1 << 27) || (step & (step - 1)) != 0 || length <= 0 ||
            length > (long)MaxChunks * step) throw Invalid();
        this.cache = cache;
        source = input;
        Length = length;
        blockSize = step;
        count = (int)((length + step - 1) / step);
        width = !solid && length > uint.MaxValue ? 8 : 4;
        start = offset;
        packed = bytes;
        if (solid)
        {
            if (count * 4 >= bytes) throw Invalid();
            offsets = new long[count + 1];
            offsets[0] = count * 4;
            source.Position = offset;
            using var reader = new BinaryReader(input, System.Text.Encoding.UTF8, true);
            for (int i = 0; i < count; ++i)
            {
                if ((i & 4095) == 0) cache.Token.ThrowIfCancellationRequested();
                offsets[i + 1] = offsets[i] + reader.ReadUInt32();
            }
            if (offsets[count] != bytes) throw Invalid();
        }
    }

    private long Offset(int n)
    {
        if (offsets != null) return offsets[n];
        if (n == count) return packed;
        long table = (count - 1) * width;
        if (n == 0) return table;
        if (table >= packed) throw Invalid();
        source.Position = start + (n - 1) * width;
        using var reader = new BinaryReader(source, System.Text.Encoding.UTF8, true);
        return checked(table + (width == 8 ? reader.ReadInt64() : reader.ReadUInt32()));
    }

    private byte[] Load(int index)
    {
        cache.Token.ThrowIfCancellationRequested();
        long left = Offset(index), right = Offset(index + 1);
        int size = (int)Math.Min(Length - (long)index * blockSize, blockSize);
        if (left < 0 || right <= left || right > packed || right - left > size) throw Invalid();
        long address = start + left;
        if (cache.Position == address && cache.Bytes.Length == size) return cache.Bytes;
        source.Position = address;
        using var reader = new BinaryReader(source, System.Text.Encoding.UTF8, true);
        byte[] data = reader.ReadBytes((int)(right - left));
        if (data.Length != right - left) throw Invalid();
        if (size != data.Length)
        {
            // COMPRESS_ALGORITHM_LZMS | COMPRESS_RAW
            if (!CreateDecompressor(0x20000005, IntPtr.Zero, out var handle)) throw Invalid();
            try
            {
                byte[] decoded = new byte[size];
                if (!Decompress(handle, data, (UIntPtr)data.Length, decoded, (UIntPtr)size, out var actual) ||
                    actual.ToUInt64() != (ulong)size) throw Invalid();
                data = decoded;
            }
            finally { CloseDecompressor(handle); }
        }
        cache.Position = address;
        return cache.Bytes = data;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (offset < 0 || count < 0 || count > buffer.Length - offset) throw new ArgumentOutOfRangeException();
        if (position >= Length || count == 0) return 0;
        byte[] data = Load((int)(position / blockSize));
        int at = (int)(position % blockSize), n = Math.Min(count, data.Length - at);
        Buffer.BlockCopy(data, at, buffer, offset, n);
        position += n;
        return n;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        long next = checked(offset + (origin switch
        {
            SeekOrigin.Begin => 0, SeekOrigin.Current => position, SeekOrigin.End => Length, _ => throw Invalid()
        }));
        if (next < 0) throw Invalid();
        return position = next;
    }

    public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
