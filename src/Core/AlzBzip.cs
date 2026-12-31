using System;
using System.IO;
using System.Threading;

namespace MoaZip.Core;

internal sealed partial class BlockArchive
{
    // ALZ method 1 uses the ordinary BWT, move-to-front and run coding of
    // bzip2, with bit-aligned DLZ markers instead of a bzip2 stream header,
    // block CRC and randomization flag. The ALZ member CRC is checked by Decoded.
    private sealed class AlzBzip : DecoderStream
    {
        private const int Capacity = 900000;
        private readonly Stream source;
        private readonly CancellationToken token;
        private readonly byte[] input = new byte[32768];
        private int offset, available, bitCount;
        private uint bits;
        // One byte of last-column data and a 20-bit row index per position.
        private readonly int[] rows = new int[Capacity];
        private int row, remaining, last, run, repeat;
        private bool finished;

        internal AlzBzip(Stream source, CancellationToken token)
        {
            this.source = source;
            this.token = token;
        }

        private int Take(int count)
        {
            while (bitCount < count)
            {
                if (offset == available)
                {
                    token.ThrowIfCancellationRequested();
                    available = source.Read(input, 0, input.Length);
                    if (available == 0) throw Invalid();
                    offset = 0;
                }
                bits = bits << 8 | input[offset++];
                bitCount += 8;
            }
            bitCount -= count;
            return (int)(bits >> bitCount) & ((1 << count) - 1);
        }

        private sealed class Codes
        {
            private const int MaxLength = 20;
            private readonly int[] start = new int[MaxLength + 1];
            private readonly int[] counts = new int[MaxLength + 1];
            private readonly int[] indexes = new int[MaxLength + 1];
            private readonly int[] symbols;
            private readonly int shortest;

            internal Codes(AlzBzip reader, int size)
            {
                var widths = new int[size];
                int width = reader.Take(5);
                shortest = MaxLength;
                for (int i = 0; i < size; ++i)
                {
                    for (;;)
                    {
                        if (width is < 1 or > MaxLength) throw Invalid();
                        if (reader.Take(1) == 0) break;
                        width += reader.Take(1) == 0 ? 1 : -1;
                    }
                    ++counts[width];
                    shortest = Math.Min(shortest, width);
                    widths[i] = width;
                }
                symbols = new int[size];
                int next = 0;
                for (int w = 1; w <= MaxLength; ++w)
                {
                    start[w] = (start[w - 1] + counts[w - 1]) << 1;
                    if (start[w] + counts[w] > 1 << w) throw Invalid();
                    indexes[w] = next;
                    for (int i = 0; i < size; ++i)
                        if (widths[i] == w) symbols[next++] = i;
                }
            }

            internal int Read(AlzBzip reader)
            {
                int code = reader.Take(shortest);
                for (int width = shortest; ; ++width)
                {
                    int index = code - start[width];
                    if ((uint)index < counts[width]) return symbols[indexes[width] + index];
                    if (width == MaxLength) throw Invalid();
                    code = code * 2 + reader.Take(1);
                }
            }
        }

        private static byte Move(byte[] list, int at)
        {
            byte item = list[at];
            if (at > 0)
            {
                Array.Copy(list, 0, list, 1, at);
                list[0] = item;
            }
            return item;
        }

        private void DecodeBlock()
        {
            token.ThrowIfCancellationRequested();
            if (Take(24) != 0x444c5a) throw Invalid();
            int kind = Take(8);
            if (kind == 2)
            {
                if (offset != available || source.ReadByte() != -1) throw Invalid();
                finished = true;
                return;
            }
            if (kind != 1) throw Invalid();
            int original = Take(24);
            int mask = Take(16), alphabet = 0;
            var bytes = new byte[256];
            for (int i = 0; i < 16; ++i)
                if ((mask & (0x8000 >> i)) != 0)
                    for (int j = 0; j < 16; ++j)
                        if (Take(1) != 0) bytes[alphabet++] = (byte)(i * 16 + j);
            int tables = Take(3), changes = Take(15);
            if (alphabet == 0 || tables is < 2 or > 6 || changes is < 1 or > 18002) throw Invalid();
            byte[] order = { 0, 1, 2, 3, 4, 5 };
            var selectors = new byte[changes];
            for (int i = 0; i < changes; ++i)
            {
                int at = 0;
                while (Take(1) == 1) if (++at == tables) throw Invalid();
                selectors[i] = Move(order, at);
            }
            var codes = new Codes[tables];
            for (int i = 0; i < tables; ++i) codes[i] = new Codes(this, alphabet + 2);

            int count = 0, step = 1;
            var positions = new int[257];
            Codes selected = codes[0];
            for (int i = 0; ; ++i)
            {
                if (i % 50 == 0)
                {
                    if (i / 50 >= changes) throw Invalid();
                    selected = codes[selectors[i / 50]];
                }
                int symbol = selected.Read(this);
                if (symbol == alphabet + 1) break;
                int copies = 1;
                byte value;
                if (symbol < 2)
                {
                    value = bytes[0];
                    copies = (symbol + 1) * step;
                    step *= 2;
                }
                else
                {
                    value = Move(bytes, symbol - 1);
                    step = 1;
                }
                if (copies > Capacity - count) throw Invalid();
                positions[value + 1] += copies;
                while (copies-- > 0) rows[count++] = value;
            }
            if (original >= count) throw Invalid();
            for (int i = 1; i < positions.Length; ++i) positions[i] += positions[i - 1];
            for (int i = 0; i < count; ++i) rows[positions[rows[i] & 255]++] |= i << 8;
            row = rows[original] >> 8;
            remaining = count;
            last = -1;
            run = 0;
        }

        public override int Read(byte[] buffer, int start, int count)
        {
            int written = 0;
            while (written < count && !finished)
            {
                if (repeat > 0)
                {
                    --repeat;
                    buffer[start + written++] = (byte)last;
                    continue;
                }
                if (remaining == 0)
                {
                    if (run == 4) throw Invalid();
                    DecodeBlock();
                    continue;
                }
                int item = rows[row];
                row = item >> 8;
                --remaining;
                int value = item & 255;
                if (run == 4)
                {
                    repeat = value;
                    run = 0;
                    continue;
                }
                run = value == last ? run + 1 : 1;
                last = value;
                buffer[start + written++] = (byte)value;
            }
            return written;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) source.Dispose();
            base.Dispose(disposing);
        }
    }
}
