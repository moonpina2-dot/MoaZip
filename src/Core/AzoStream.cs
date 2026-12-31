using System;
using System.IO;
using System.Threading;

namespace MoaZip.Core;

internal abstract class DecoderStream : Stream
{
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
}

internal sealed partial class BlockArchive
{
    // AZO has its own big-endian sub-blocks. Bound every allocation before
    // invoking the range decoder and honor the optional executable filter,
    // whose address origin resets at each sub-block.
    private sealed class AzoStream : DecoderStream
    {
        private readonly Stream input;
        private readonly CancellationToken token;
        private readonly bool filtered;
        private long remaining;
        private byte[] decoded = Array.Empty<byte>();
        private int index;
        private bool end;

        internal AzoStream(Stream input, long size, CancellationToken token)
        {
            this.input = input;
            this.token = token;
            remaining = size;
            if (input.ReadByte() != 0x31) throw Invalid();
            int flags = input.ReadByte();
            if (flags is not (0 or 1)) throw Invalid();
            filtered = flags == 1;
        }

        private static int Big(byte[] b, int p) => b[p] << 24 | b[p + 1] << 16 | b[p + 2] << 8 | b[p + 3];

        private static void Fill(Stream stream, byte[] bytes)
        {
            for (int p = 0; p < bytes.Length;)
            {
                int count = stream.Read(bytes, p, bytes.Length - p);
                if (count <= 0) throw Invalid();
                p += count;
            }
        }

        private bool Next()
        {
            if (end) return false;
            token.ThrowIfCancellationRequested();
            long start = input.Position;
            byte[] header = new byte[12];
            Fill(input, header);
            int size = Big(header, 0), packed = Big(header, 4);
            if ((size ^ packed) != Big(header, 8) || size > remaining || packed > input.Length - input.Position)
                throw Invalid();
            if (size == 0 && packed == 0)
            {
                if (remaining != 0 || input.Position != input.Length) throw Invalid();
                end = true;
                return false;
            }
            if (packed <= 0 || packed > size || size > (32 << 20)) throw Invalid();
            decoded = new byte[size];
            if (size == packed) Fill(input, decoded);
            else
            {
                var view = new ReadVolumes();
                view.Append(new MemoryStream(new byte[] { 0x31, 0 }), 0, 2);
                view.Append(input, start, packed + 12, borrowed: true);
                view.Append(new MemoryStream(new byte[12]), 0, 12);
                try
                {
                    using var decoder = EggCodec.Open(view, new Block { Method = 3, Hint = 1 }, size, null, null);
                    Fill(decoder, decoded);
                }
                catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
                {
                    throw new InvalidDataException("EGG 안의 AZO 압축 데이터가 올바르지 않습니다.", ex);
                }
                input.Position = start + packed + 12;
            }
            if (filtered)
            {
                for (int i = 0; i + 4 < size;)
                {
                    if (decoded[i] is not (0xe8 or 0xe9)) { ++i; continue; }
                    if (decoded[i + 4] is 0 or 255)
                    {
                        int displacement = unchecked(BitConverter.ToInt32(decoded, i + 1) - i);
                        decoded[i + 1] = (byte)displacement;
                        decoded[i + 2] = (byte)(displacement >> 8);
                        decoded[i + 3] = (byte)(displacement >> 16);
                        decoded[i + 4] = (byte)(-((displacement >> 24) & 1));
                    }
                    i += 5;
                }
            }
            index = 0;
            remaining -= size;
            return true;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (count == 0 || (index == decoded.Length && !Next())) return 0;
            int n = Math.Min(count, decoded.Length - index);
            Buffer.BlockCopy(decoded, index, buffer, offset, n);
            index += n;
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) input.Dispose();
            base.Dispose(disposing);
        }
    }
}
