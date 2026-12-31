using System;
using System.IO;
using System.IO.Compression;

namespace MoaEngine;

internal static class Deflate
{
    // Slicing-by-eight for the reflected ZIP CRC-32 polynomial. Keep the
    // lookup tables together (8 KiB) and walk each caller-owned span once.
    private static readonly uint[] Lookup = CreateTable();

    private static uint[] CreateTable()
    {
        var table = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int slice = 0; slice < 8; slice++)
            {
                for (int bit = 0; bit < 8; bit++)
                    c = (c >> 1) ^ ((c & 1) != 0 ? 0xedb88320u : 0);
                table[slice * 256 + i] = c;
            }
        }
        return table;
    }

    internal static uint Crc32(uint crc, byte[] data, int count) => Crc32(crc, data, 0, count);

    internal static unsafe uint Crc32(uint crc, byte[] data, int offset, int count)
    {
        if (count < 0 || offset < 0 || offset > data.Length - count)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return crc;
        fixed (uint* table = Lookup)
        fixed (byte* first = &data[offset])
        {
            byte* p = first;
            crc = ~crc;
            while (count >= 8)
            {
                uint a = *(uint*)p ^ crc, b = *(uint*)(p + 4);
                crc = table[1792 + (byte)a] ^ table[1536 + (byte)(a >> 8)] ^
                      table[1280 + (byte)(a >> 16)] ^ table[1024 + (a >> 24)] ^
                      table[768 + (byte)b] ^ table[512 + (byte)(b >> 8)] ^
                      table[256 + (byte)(b >> 16)] ^ table[b >> 24];
                p += 8;
                count -= 8;
            }
            while (count-- > 0) crc = table[(byte)(crc ^ *p++)] ^ (crc >> 8);
            return ~crc;
        }
    }

    // Limit each job to its input-sized output region. For incompressible
    // data, keep the raw bytes without allocating a larger scratch buffer.
    internal static int Compress(byte[] source, byte[] destination, int offset, int count)
    {
        if (count < 8) return 0;
        using var sink = new Slice(destination, offset, count);
        using (var encoder = new DeflateStream(sink, CompressionLevel.Fastest, true))
            encoder.Write(source, offset, count);
        return sink.Used < count ? sink.Used : 0;
    }

    private sealed class Slice(byte[] destination, int start, int capacity) : Stream
    {
        internal int Used { get; private set; }
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count > capacity - Used) { Used = capacity; return; }
            Buffer.BlockCopy(buffer, offset, destination, start + Used, count);
            Used += count;
        }
        public override bool CanRead => false;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => Used;
        public override long Position { get => Used; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
