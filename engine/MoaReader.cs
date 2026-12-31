using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using static MoaEngine.MoaCodec;

namespace MoaEngine;

/// <summary>Seekable MOA reader. Validates the entire index before accepting an archive.</summary>
public sealed class MoaReader : IArchiveReader
{
    private readonly Stream source;
    private readonly Block[] blocks;
    private readonly long[] offsets;
    private readonly int bufferSize;
    private readonly bool turbo;
    public IReadOnlyList<ArchiveItem> Entries { get; }

    private readonly struct Block(long start, long position, int raw, int size, uint crc, bool reference)
    {
        internal readonly long Start = start, Position = position;
        internal readonly int Raw = raw, Size = size;
        internal readonly uint Crc = crc;
        internal readonly bool Reference = reference;
    }

    private static InvalidDataException Invalid() => new("MOA 파일 목록이 손상되었거나 지원 범위를 벗어났습니다.");

    public static MoaReader? TryOpen(Stream source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        source.Position = 0;
        if (source.Length < Magic.Length) return null;
        bool turbo = false;
        for (int i = 0; i < Magic.Length; i++)
        {
            int b = source.ReadByte();
            if (i == 4 && b == TurboMagic[i]) { turbo = true; continue; }
            if (b == Magic[i]) continue;
            source.Position = 0;
            if (i >= 4) throw new InvalidDataException("지원하지 않는 MOA 버전이거나 파일이 손상되었습니다.");
            return null;
        }
        if (source.Length < Magic.Length + 16) throw Invalid();
        source.Position = source.Length - 16;
        using var footer = new BinaryReader(source, Utf8, true);
        int length = footer.ReadInt32(), packed = footer.ReadInt32();
        uint crc = footer.ReadUInt32();
        long indexStart = source.Length - 16 - packed;
        if (footer.ReadUInt32() != End || length is < 8 or > MaxIndex ||
            packed < 1 || packed > length || indexStart < Magic.Length) throw Invalid();
        source.Position = indexStart;
        byte[] index = new byte[length];
        Decode(source, packed == length ? index : new byte[packed], index, packed, length, crc, turbo, token);
        using var input = new BinaryReader(new MemoryStream(index, false), Utf8);
        return new MoaReader(source, input, indexStart, turbo, token);
    }

    private MoaReader(Stream source, BinaryReader input, long indexStart, bool turbo, CancellationToken token)
    {
        this.source = source;
        this.turbo = turbo;
        int fileCount = input.ReadInt32(), count = input.ReadInt32();
        var stream = input.BaseStream;
        if (fileCount is < 1 or > MaxFiles || count is < 0 or > MaxBlocks ||
            8L + 22L * fileCount + 12L * count > stream.Length) throw Invalid();
        blocks = new Block[count];
        long physical = Magic.Length, logical = 0;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            int raw = input.ReadInt32(), size = input.ReadInt32();
            uint crc = input.ReadUInt32();
            if (raw is < 1 or > MaxBlock || size == 0 || size > raw) throw Invalid();
            if (size < 0)
            {
                if (~size >= i) throw Invalid();
                var original = blocks[~size];
                if (original.Reference || original.Raw != raw || original.Crc != crc) throw Invalid();
                blocks[i] = new Block(logical, original.Position, raw, original.Size, crc, true);
            }
            else
            {
                blocks[i] = new Block(logical, physical, raw, size, crc, false);
                physical += size;
            }
            logical += raw;
            bufferSize = Math.Max(bufferSize, raw);
        }
        if (physical != indexStart) throw Invalid();

        var entries = new ArchiveItem[fileCount];
        Entries = entries;
        offsets = new long[fileCount];
        long offset = 0;
        int block = 0;
        for (int i = 0; i < entries.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            if (stream.Length - stream.Position < 22) throw Invalid();
            byte kind = input.ReadByte();
            long size = input.ReadInt64(), modified = input.ReadInt64();
            int length = input.ReadInt32();
            if (kind > 1 || size < 0 || size > logical - offset || (kind == 1 && size != 0) ||
                length is < 1 or > MaxName || length > stream.Length - stream.Position) throw Invalid();
            DateTime time;
            string name;
            try
            {
                time = DateTime.FromFileTimeUtc(modified).ToLocalTime();
                name = Utf8.GetString(input.ReadBytes(length));
            }
            catch (ArgumentException) { throw Invalid(); }

            offsets[i] = offset;
            offset += size;
            // Attribute each shared block proportionally. References use no new payload bytes.
            long packed = 0;
            while (block < count && blocks[block].Start < offset)
            {
                var part = blocks[block];
                long end = Math.Min(offset - part.Start, part.Raw);
                long start = Math.Max(offsets[i] - part.Start, 0);
                if (!part.Reference)
                    packed += (end * part.Size / part.Raw) - (start * part.Size / part.Raw);
                if (end < part.Raw) break;
                block++;
            }
            entries[i] = new ArchiveItem
            {
                Path = name, Size = size, PackedSize = packed, IsDirectory = kind == 1, Modified = time
            };
        }
        if (offset != logical || stream.Position != stream.Length) throw Invalid();
    }

    private int FindBlock(long offset)
    {
        int lo = 0, hi = blocks.Length;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            if (blocks[mid].Start + blocks[mid].Raw <= offset) lo = mid + 1;
            else hi = mid;
        }
        return lo;
    }

    public void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int count = indexes?.Length ?? Entries.Count;
        long total = 0, written = 0;
        for (int i = 0; i < count; i++)
            total = checked(total + Entries[indexes?[i] ?? i].Size);
        var raw = new byte[bufferSize];
        var packed = new byte[bufferSize];
        int previous = -1;
        long cached = -1;
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            int index = indexes?[i] ?? i;
            using var output = create?.Invoke(index);
            long position = offsets[index], left = Entries[index].Size;
            int next = FindBlock(position);
            while (left > 0)
            {
                token.ThrowIfCancellationRequested();
                var part = blocks[next++];
                int start = (int)(position - part.Start);
                int n = (int)Math.Min(left, part.Raw - start);
                bool readBack = n == part.Raw && VerifiedOutput.Expect(output, n, part.Crc);
                if (cached != part.Position)
                {
                    if (source.Position != part.Position) source.Position = part.Position;
                    Decode(source, packed, raw, part.Size, part.Raw, part.Crc, turbo, token, readBack);
                    cached = part.Position;
                }
                output?.Write(raw, start, n);
                position += n;
                left -= n;
                written += n;
                int percent = (int)(written * 99d / total);
                if (percent != previous) progress?.Invoke(percent, index);
                previous = percent;
            }
        }
    }
}
