using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MoaEngine;
using static MoaZip.Core.ZpaqCodec;

namespace MoaZip.Core;

// In a journal, "c" starts a transaction, "d" holds file fragments, "h"
// records their hashes and sizes, and "i" updates the current directory.
// Read only the metadata for browsing. Decode a data block when first used.
internal sealed class ZpaqArchive : IArchiveReader
{
    private sealed class Block(string name, long start, long size)
    {
        internal readonly string Name = name;
        internal readonly long Start = start, Size = size;
        internal long Packed;
        internal readonly List<Fragment> Parts = new();
    }

    private sealed class Fragment(Block block, long offset, int size, byte[] hash)
    {
        internal readonly Block Block = block;
        internal readonly long Offset = offset;
        internal readonly int Size = size;
        internal readonly byte[] Hash = hash;
    }

    private readonly Stream source;
    private readonly int codePage;
    private readonly Dictionary<int, Block> blocks = new();
    private readonly List<ArchiveItem> entries = new();
    private readonly List<int[]> pointers = new();
    private readonly Dictionary<int, Fragment> fragments = new();
    private readonly List<(int File, long Length)> segments = new();
    public IReadOnlyList<ArchiveItem> Entries => entries;

    private static DateTime? Date(string value) =>
        DateTime.TryParseExact(value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date) ? date.ToLocalTime() : null;

    private static long Number(string field)
    {
        if (!long.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out long n)) throw Invalid();
        return n;
    }

    internal ZpaqArchive(Stream source, string path, int codePage, CancellationToken token)
    {
        this.source = source;
        this.codePage = codePage;
        source.Position = 0;
        var current = new Dictionary<string, (ArchiveItem Item, int[] Pointers)>(StringComparer.Ordinal);
        char kind = '\0';
        long expected = 0, pending = 0;
        int number = 0, transactions = 0;
        using var metadata = new MemoryStream();

        long Begin(string name, string comment, long offset, int ordinal)
        {
            token.ThrowIfCancellationRequested();
            if (!comment.EndsWith("jDC\x01", StringComparison.Ordinal))
            {
                if (transactions != 0) throw Invalid();
                kind = 's';
                if (name != "" || entries.Count == 0)
                {
                    var fields = comment.Split(' ');
                    entries.Add(new ArchiveItem
                    {
                        Path = name.Length == 0 ? ReadPaths.DefaultName(path) : name,
                        IsDirectory = name.EndsWith("/", StringComparison.Ordinal),
                        Modified = fields.Length >= 2 ? Date(fields[1]) : null
                    });
                }
                // Decoding all segments is necessary when an older solid
                // streaming block does not advertise its decoded lengths.
                expected = long.TryParse(comment.Split(' ')[0], NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : -1;
                return expected >= 0 ? expected : long.MaxValue;
            }
            if (ordinal != 0 || entries.Count != 0 || name.Length != 28 || !name.StartsWith("jDC", StringComparison.Ordinal)
                || Date(name.Substring(3, 14)) == null) throw Invalid();
            kind = name[17];
            if (transactions == 0 && kind != 'c') throw Invalid();
            number = checked((int)Number(name.Substring(18)));
            expected = Number(comment.Split(' ')[0]);
            if (kind == 'd')
            {
                if (number <= 0 || blocks.ContainsKey(number) || expected < 12 || expected > uint.MaxValue) throw Invalid();
                blocks.Add(number, new Block(name, offset, expected));
                return -1;
            }
            if (kind is not ('c' or 'i' or 'h') || expected > (128 << 20) || pending != 0) throw Invalid();
            metadata.SetLength(0);
            return expected;
        }

        void Finish(long size, long end)
        {
            if (kind == 'd')
            {
                var block = blocks[number];
                block.Packed = end + 1 - block.Start; // includes the FF end-of-block byte
                if (block.Packed <= 0 || block.Packed > pending) throw Invalid();
                pending -= block.Packed;
                return;
            }
            if (expected >= 0 && size != expected) throw Invalid();
            if (kind == 's')
            {
                segments.Add((entries.Count - 1, size));
                var item = entries[entries.Count - 1];
                item.Size = checked(item.Size + size);
                return;
            }
            metadata.Position = 0;
            using var reader = new BinaryReader(metadata, Encoding.UTF8, true);
            if (kind == 'c')
            {
                if (size != 8) throw Invalid();
                ++transactions;
                pending = reader.ReadInt64();
                if (pending < 0 || pending > source.Length - end - 1) throw Invalid();
            }
            else if (kind == 'h') ReadTable(reader, number, token);
            else ReadIndex(reader, current, token);
        }

        Scan(source, token, false, codePage, Begin, (bytes, n) =>
        {
            if (kind != 's') metadata.Write(bytes, 0, n);
        }, Finish);
        if (pending != 0 || blocks.Values.Any(b => b.Parts.Count == 0)) throw Invalid();
        foreach (var pair in current.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            entries.Add(pair.Value.Item);
            pointers.Add(pair.Value.Pointers);
        }
    }

    private void ReadTable(BinaryReader r, int number, CancellationToken token)
    {
        long length = r.BaseStream.Length;
        if (length % 24 != 4 || !blocks.TryGetValue(number, out var block) || block.Parts.Count != 0 ||
            r.ReadUInt32() != block.Packed) throw Invalid();
        long offset = 0;
        while (r.BaseStream.Position < length)
        {
            token.ThrowIfCancellationRequested();
            byte[] hash = r.ReadBytes(20);
            int size = r.ReadInt32();
            if (size < 0 || fragments.ContainsKey(number)) throw Invalid();
            var fragment = new Fragment(block, offset, size, hash);
            block.Parts.Add(fragment);
            fragments.Add(number, fragment);
            number = checked(number + 1);
            offset += size;
        }
        if (offset + 4L * block.Parts.Count + 8 != block.Size) throw Invalid();
    }

    private void ReadIndex(BinaryReader r, Dictionary<string, (ArchiveItem, int[])> current, CancellationToken token)
    {
        Stream stream = r.BaseStream;
        var buffer = new byte[65536];
        while (stream.Position < stream.Length)
        {
            token.ThrowIfCancellationRequested();
            long date = r.ReadInt64();
            int n = 0;
            for (byte c; (c = r.ReadByte()) != 0;)
            {
                if (n == buffer.Length) throw Invalid();
                buffer[n++] = c;
            }
            if (n == 0) throw Invalid();
            string path = ArchiveText.Name(buffer, 0, n, codePage);
            if (date == 0) { current.Remove(path); continue; }
            int count = r.ReadInt32();
            if ((uint)count > 65535) throw Invalid();
            byte[] attributes = r.ReadBytes(count);
            bool directory = path.EndsWith("/", StringComparison.Ordinal) || path.EndsWith("\\", StringComparison.Ordinal);
            if (attributes.Length >= 3)
            {
                int mode = BitConverter.ToUInt16(attributes, 1);
                if (attributes[0] == 'u' && (mode & 0xf000) is not (0 or 0x8000 or 0x4000) ||
                    attributes[0] == 'w' && (mode & 0x400) != 0) throw Invalid();
            }
            int parts = r.ReadInt32();
            if (parts < 0 || parts > (stream.Length - stream.Position) / 4) throw Invalid();
            var ids = new int[parts];
            long size = 0;
            for (int i = 0; i < parts; ++i)
            {
                if (!fragments.TryGetValue(ids[i] = r.ReadInt32(), out var fragment)) throw Invalid();
                size = checked(size + fragment.Size);
            }
            if (directory && size != 0) throw Invalid();
            current[path] = (new ArchiveItem
            {
                Path = path, IsDirectory = directory, Size = size,
                Modified = Date(date.ToString(CultureInfo.InvariantCulture)) ?? throw Invalid()
            }, ids);
        }
    }

    private Stream Load(Block block, byte[] buffer, CancellationToken token)
    {
        // Retain at most one block. Large blocks live in an exclusive scratch
        // file whose lifetime is tied to the open handle, including cancellation.
        Stream decoded = block.Size <= 32 << 20 ? new MemoryStream((int)block.Size) :
            new FileStream(Path.Combine(Path.GetTempPath(), "MoaZip-" + Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 131072, FileOptions.DeleteOnClose);
        try
        {
            source.Position = block.Start;
            Scan(source, token, true, codePage, (name, comment, offset, segment) =>
            {
                if (name != block.Name || segment != 0 || offset != block.Start) throw Invalid();
                return block.Size;
            }, (bytes, n) => decoded.Write(bytes, 0, n), (size, end) =>
            {
                if (size != block.Size || end + 1 - block.Start != block.Packed) throw Invalid();
            });
            if (decoded.Length != block.Size) throw Invalid();
            decoded.Position = 0;
            using var hash = SHA1.Create();
            foreach (var part in block.Parts)
            {
                int remaining = part.Size;
                while (remaining != 0)
                {
                    token.ThrowIfCancellationRequested();
                    int n = decoded.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                    if (n == 0) throw Invalid();
                    hash.TransformBlock(buffer, 0, n, null, 0);
                    remaining -= n;
                }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                if (!hash.Hash!.SequenceEqual(part.Hash)) throw Invalid();
                hash.Initialize();
            }
            using var reader = new BinaryReader(decoded, Encoding.UTF8, true);
            foreach (var part in block.Parts) if (reader.ReadInt32() != part.Size) throw Invalid();
            reader.ReadInt32(); // optional first fragment number
            if (reader.ReadInt32() != block.Parts.Count) throw Invalid();
            return decoded;
        }
        catch { decoded.Dispose(); throw; }
    }

    public void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token)
    {
        if (segments.Count > 0) { StreamFiles(indexes, create, progress, token); return; }
        byte[] buffer = new byte[131072];
        if (indexes == null && create == null)
        {
            int n = 0;
            foreach (var block in blocks.Values)
            {
                progress?.Invoke(99 * n++ / blocks.Count, -1);
                using var verified = Load(block, buffer, token);
            }
            return;
        }
        Block? loaded = null;
        Stream? input = null;
        try
        {
            int[] selected = indexes ?? Enumerable.Range(0, entries.Count).ToArray();
            long total = selected.Sum(i => entries[i].Size), done = 0;
            int last = -1;
            foreach (int index in selected)
            {
                token.ThrowIfCancellationRequested();
                using var output = create?.Invoke(index);
                foreach (int id in pointers[index])
                {
                    var part = fragments[id];
                    if (loaded != part.Block)
                    {
                        input?.Dispose();
                        input = Load(part.Block, buffer, token);
                        loaded = part.Block;
                    }
                    input!.Position = part.Offset;
                    int remaining = part.Size;
                    while (remaining > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        int n = input.Read(buffer, 0, Math.Min(buffer.Length, remaining));
                        if (n == 0) throw Invalid();
                        output?.Write(buffer, 0, n);
                        remaining -= n;
                        done += n;
                        int percent = (int)(99.0 * done / total);
                        if (percent > last) progress?.Invoke(last = percent, index);
                    }
                }
            }
        }
        finally { input?.Dispose(); }
    }

    private void StreamFiles(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token)
    {
        var selected = indexes == null ? null : new HashSet<int>(indexes);
        Stream? output = null;
        int position = 0, file = -1;
        source.Position = 0;
        try
        {
            Scan(source, token, false, codePage, (_, _, _, _) =>
            {
                if (position >= segments.Count) throw Invalid();
                var segment = segments[position];
                if (file != segment.File)
                {
                    output?.Dispose();
                    file = segment.File;
                    output = selected == null || selected.Contains(file) ? create?.Invoke(file) : null;
                }
                progress?.Invoke((int)(99.0 * position / segments.Count), file);
                return segment.Length;
            }, (bytes, n) => output?.Write(bytes, 0, n), (size, _) =>
            {
                if (size != segments[position++].Length) throw Invalid();
            });
            if (position != segments.Count) throw Invalid();
        }
        finally { output?.Dispose(); }
    }
}
