using System;
using System.IO;
using System.Threading;
using static MoaZip.Core.AceArchive;

namespace MoaZip.Core;

// ACE stores MSB-first Huffman codes inside little-endian 32-bit words.
// Its on-disk symbol order depends on the exact partitioning of equal lengths.
// Reference for bit layout and filters: https://github.com/droe/acefile
internal sealed partial class AceDecoder(CancellationToken token)
{
    private sealed class Bits(Stream stream, CancellationToken cancel)
    {
        private readonly byte[] data = new byte[32768];
        private int count, pos, left;
        private ulong value;
        internal int Peek(int n)
        {
            if (left < n)
            {
                if (pos == count)
                {
                    cancel.ThrowIfCancellationRequested();
                    pos = 0;
                    count = stream.Read(data, 0, data.Length);
                    if ((count & 3) != 0) throw Invalid();
                    if (count == 0) return (int)((value << (n - left)) & ((1u << n) - 1));
                }
                value = (value << 32) | BitConverter.ToUInt32(data, pos);
                left += 32;
                pos += 4;
            }
            return (int)((value >> (left - n)) & ((1u << n) - 1));
        }

        internal int Take(int n)
        {
            int result = Peek(n);
            Skip(n);
            return result;
        }

        internal void Skip(int n)
        {
            if (n > left) throw Invalid();
            left -= n;
        }
    }

    private sealed class Codes
    {
        private readonly int[] table;
        private readonly int max;

        private static void Partition(int[] order, int[] size, int l, int r)
        {
            int i = l, j = r, pivot = size[order[r]];
            do
            {
                while (size[order[i]] > pivot) ++i;
                while (size[order[j]] < pivot) --j;
                if (i <= j)
                {
                    (order[i], order[j]) = (order[j], order[i]);
                    ++i;
                    --j;
                }
            } while (i < j);
            if (j - l > 1) Partition(order, size, l, j);
            else if (j > l && size[order[j]] > size[order[l]]) (order[l], order[j]) = (order[j], order[l]);
            if (r - i > 1) Partition(order, size, i, r);
            else if (r > i && size[order[r]] > size[order[i]]) (order[i], order[r]) = (order[r], order[i]);
        }

        private Codes(int[] width, int max)
        {
            this.max = max;
            table = new int[1 << max];
            var order = new int[width.Length];
            for (int i = 0; i < order.Length; ++i) order[i] = i;
            Partition(order, width, 0, order.Length - 1);
            int used = order.Length;
            while (used > 1 && width[order[used - 1]] == 0) --used;
            int position = 0;
            for (int i = used - 1; i >= 0; --i)
            {
                int id = order[i], n = width[id];
                if (n > max) throw Invalid();
                int end = position + (1 << (max - n));
                if (end > table.Length) throw Invalid();
                int code = (id << 4) | (used == 1 ? 1 : n);
                while (position < end) table[position++] = code;
            }
        }

        internal int Next(Bits bits)
        {
            int code = table[bits.Peek(max)];
            if ((code & 15) == 0) throw Invalid();
            bits.Skip(code & 15);
            return code >> 4;
        }

        internal static Codes Read(Bits bits, int maxWidth, int maxSymbol)
        {
            int count = Math.Min(maxSymbol, bits.Take(9)) + 1;
            int low = bits.Take(4), high = bits.Take(4);
            var prefix = new int[high + 1];
            for (int i = 0; i <= high; ++i) prefix[i] = bits.Take(3);
            var widths = new Codes(prefix, 7);
            var size = new int[count];
            for (int i = 0; i < count;)
            {
                int code = widths.Next(bits);
                if (code == high) i += bits.Take(4) + 4;
                else size[i++] = code;
            }
            int current = 0;
            if (high != 0)
                for (int i = 0; i < count; ++i)
                {
                    current = (current + size[i]) % high;
                    size[i] = current == 0 ? 0 : current + low;
                }
            return new Codes(size, maxWidth);
        }
    }

    // The solid history contains bytes *before* the delta and x86 filters.
    private const int Mask = (1 << 22) - 1;
    private readonly byte[] window = new byte[Mask + 1];
    private int cursor, available;
    private readonly byte[] buffer = new byte[65536];
    private long produced, length;
    private int used;
    private uint crc;
    private Stream? output;
    private Action<int> advance = null!;

    private void Remember(byte b)
    {
        window[cursor] = b;
        cursor = (cursor + 1) & Mask;
        if (available < window.Length) ++available;
    }

    private void Flush()
    {
        if (used == 0) return;
        token.ThrowIfCancellationRequested();
        crc = MoaEngine.Deflate.Crc32(crc, buffer, used);
        output?.Write(buffer, 0, used);
        advance(used);
        used = 0;
    }

    private void Write(byte b)
    {
        if (produced >= length) throw Invalid();
        ++produced;
        buffer[used++] = b;
        if (used == buffer.Length) Flush();
    }

    internal void Expand(Stream input, long size, byte method, bool solid, uint expected, Stream? sink, Action<int> report)
    {
        if (!solid) cursor = available = 0;
        output = sink;
        advance = report;
        length = size;
        produced = used = 0;
        crc = 0;
        if (method == 0)
        {
            while (produced < size)
            {
                used = input.Read(buffer, 0, buffer.Length);
                if (used == 0) throw Invalid();
                if (solid)
                {
                    int first = Math.Min(used, window.Length - cursor);
                    Buffer.BlockCopy(buffer, 0, window, cursor, first);
                    if (used > first) Buffer.BlockCopy(buffer, first, window, 0, used - first);
                    cursor = (cursor + used) & Mask;
                    available = Math.Min(window.Length, available + used);
                }
                produced += used;
                Flush();
            }
        }
        else if (method == 1 || method == 2)
        {
            if (length != 0) Decode(new Bits(input, token), method == 2);
        }
        else throw new InvalidDataException("이 ACE 압축 방식은 지원하지 않습니다.");
        Flush();
        if (produced != size || ~crc != expected) throw new InvalidDataException("ACE 파일의 크기 또는 CRC가 일치하지 않습니다.");
    }

    private void Decode(Bits bits, bool blocked)
    {
        int mode = 0, stride = 0, planeBytes = 0, delta = 0;
        bool call32 = false;
        var recent = new int[4];
        var filtered = new byte[1 << 17];
        Codes? symbols = null, lengths = null;
        int symbolsLeft = 0, pending = 0;
        var jump = new byte[5];
        int jumpCount = 0;

        void ChangeMode()
        {
            if (!blocked) throw Invalid();
            mode = bits.Take(8);
            if (mode == 1)
            {
                stride = bits.Take(8);
                planeBytes = bits.Take(17);
                if (stride == 0 || planeBytes < stride || planeBytes > length - produced) throw Invalid();
            }
            else if (mode == 2) call32 = bits.Take(8) != 0;
            else if (mode > 7) throw Invalid();
        }

        void Emit(byte b)
        {
            Remember(b);
            if (mode == 1)
            {
                filtered[pending++] = (byte)(delta = (delta + b) & 255);
                if (pending == planeBytes)
                {
                    int step = planeBytes / stride;
                    for (int i = 0; i < step; ++i)
                        for (int j = i; j < planeBytes; j += step) Write(filtered[j]);
                    pending = 0;
                }
            }
            else if (mode == 2 && (jumpCount != 0 || ((b == 0xe8 || b == 0xe9) && length - produced >= 5)))
            {
                jump[jumpCount++] = b;
                if (jumpCount < 5) return;
                int n = jump[0] == 0xe8 && call32 ? 4 : 2;
                uint offset = BitConverter.ToUInt32(jump, 1) - (uint)produced;
                Write(jump[0]);
                for (int i = 0; i < n; ++i) Write((byte)(offset >> (8 * i)));
                jumpCount = 0;
                if (n == 2)
                {
                    byte x = jump[3], y = jump[4];
                    if ((x == 0xe8 || x == 0xe9) && length - produced >= 5) jump[jumpCount++] = x;
                    else Write(x);
                    if (jumpCount > 0 || (y == 0xe8 || y == 0xe9) && length - produced >= 5) jump[jumpCount++] = y;
                    else Write(y);
                }
            }
            else Write(b);
        }

        while (produced < length)
        {
            if (mode is >= 3 and <= 6)
            {
                Sound(bits, mode - 3);
                if (produced < length) ChangeMode();
                continue;
            }
            if (mode == 7)
            {
                Picture(bits);
                if (produced < length) ChangeMode();
                continue;
            }
            if (symbolsLeft == 0)
            {
                token.ThrowIfCancellationRequested();
                symbols = Codes.Read(bits, 11, 284);
                lengths = Codes.Read(bits, 11, 255);
                symbolsLeft = bits.Take(15);
                if (symbolsLeft == 0) throw Invalid();
            }
            --symbolsLeft;
            int symbol = symbols!.Next(bits);
            if (symbol < 256)
            {
                Emit((byte)symbol);
                continue;
            }
            if (symbol == 283)
            {
                if (pending != 0) throw Invalid();
                for (int i = 0; i < jumpCount; ++i) Write(jump[i]);
                jumpCount = 0;
                ChangeMode();
                continue;
            }
            if (symbol > 283) throw Invalid();
            int distance, prefix;
            if (symbol < 260)
            {
                int index = symbol - 256;
                distance = recent[index];
                prefix = index > 1 ? 3 : 2;
                for (int i = index; i > 0; --i) recent[i] = recent[i - 1];
            }
            else
            {
                int width = symbol - 260;
                distance = width < 2 ? width : (1 << (width - 1)) | bits.Take(width - 1);
                prefix = distance <= 255 ? 2 : distance <= 8191 ? 3 : 4;
                for (int i = 3; i > 0; --i) recent[i] = recent[i - 1];
            }
            recent[0] = distance++;
            int size = prefix + lengths!.Next(bits);
            if (distance > available || size > length - produced - jumpCount - pending ||
                mode == 1 && size > planeBytes - pending) throw Invalid();
            while (size-- > 0) Emit(window[(cursor - distance) & Mask]);
        }
        if (pending + jumpCount != 0) throw Invalid();
    }
}
