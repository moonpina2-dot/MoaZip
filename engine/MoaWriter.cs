using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using static MoaEngine.MoaCodec;

namespace MoaEngine;

/// <summary>Writes a MOA archive. Level 0 stores raw data. Level 19 also deduplicates blocks.</summary>
public static class MoaWriter
{
    private sealed class Block(int size)
    {
        internal readonly byte[] Input = new byte[size];
        internal readonly byte[] Output = BufferFor(size);
        internal int Length, Packed;
        internal uint Crc, StoredCrc;
        internal string? Identity;
        internal Task Job = Task.CompletedTask;
        internal string Name = "";
    }

    public static void Write(Stream output, IReadOnlyList<SourceItem> items, int level,
        Action<int, string>? progress, CancellationToken token)
    {
        if (level < 0 || level > 19) throw new ArgumentOutOfRangeException(nameof(level));
        if (items.Count is < 1 or > MaxFiles) throw new IOException("MOA는 최대 100만 개 항목을 지원합니다.");
        token.ThrowIfCancellationRequested();
        long total = items.Sum(x => x.Size), complete = 0;
        bool deduplicate = level == 19;
        int size = level <= 3 ? 2 << 20 : deduplicate ? MaxBlock : 4 << 20;
        int workers = Math.Max(1, Math.Min(Environment.ProcessorCount - 1, level >= 16 ? 2 : level >= 7 ? 4 : 8));
        var pending = new Queue<Block>();
        var known = new Dictionary<string, int>(StringComparer.Ordinal);
        var blocks = new List<(int Raw, int Stored, uint Crc)>();
        int lastPercent = -1;
        output.Write(level == 1 ? TurboMagic : Magic, 0, Magic.Length);

        Block Publish()
        {
            var block = pending.Dequeue();
            block.Job.GetAwaiter().GetResult();
            token.ThrowIfCancellationRequested();
            if (blocks.Count >= MaxBlocks) throw new IOException("MOA 블록 수 한도를 초과했습니다.");
            int stored = block.Packed;
            if (block.Identity != null && known.TryGetValue(block.Identity, out int earlier))
                stored = ~earlier;
            else
            {
                if (block.Identity != null) known.Add(block.Identity, blocks.Count);
                VerifiedOutput.Expect(output, stored, block.StoredCrc);
                output.Write(stored == block.Length ? block.Input : block.Output, 0, stored);
            }
            blocks.Add((block.Length, stored, block.Crc));
            complete += block.Length;
            int percent = (int)Math.Min(99, complete * 100d / Math.Max(1, total));
            if (percent > lastPercent)
            {
                progress?.Invoke(percent, block.Name);
                lastPercent = percent;
            }
            block.Length = 0;
            block.Identity = null;
            return block;
        }

        // At most one buffer pair per active compressor. Publish in source order.
        Block? filling = null;
        void QueueBlock()
        {
            if (filling == null || filling.Length == 0) return;
            var block = filling;
            filling = null;
            if (deduplicate)
            {
                using var hash = new SHA256Cng();
                block.Identity = Convert.ToBase64String(hash.ComputeHash(block.Input, 0, block.Length));
                if (known.TryGetValue(block.Identity, out int prior))
                {
                    block.Crc = blocks[prior].Crc;
                    block.Job = Task.CompletedTask;
                    pending.Enqueue(block);
                    return;
                }
            }
            block.Job = Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                block.Crc = Deflate.Crc32(0, block.Input, block.Length);
                block.Packed = Encode(block.Input, block.Length, block.Output, level);
                block.StoredCrc = block.Packed == block.Length ? block.Crc : Deflate.Crc32(0, block.Output, block.Packed);
            }, token);
            pending.Enqueue(block);
        }

        try
        {
            foreach (var item in items)
            {
                token.ThrowIfCancellationRequested();
                if (item.IsDirectory) continue;
                // Align larger files to block boundaries for random access and duplicate detection.
                bool separate = item.Size >= (deduplicate ? 64 << 10 : size / 2);
                if (separate) QueueBlock();
                using var stream = item.OpenRead();
                long left = item.Size;
                while (left > 0)
                {
                    token.ThrowIfCancellationRequested();
                    filling ??= pending.Count >= workers ? Publish() : new Block(size);
                    int n = stream.Read(filling.Input, filling.Length, (int)Math.Min(left, size - filling.Length));
                    if (n <= 0) throw new IOException("원본을 끝까지 읽지 못했습니다. " + item.Name);
                    filling.Name = item.Name;
                    filling.Length += n;
                    left -= n;
                    if (filling.Length == size) QueueBlock();
                }
                if (separate) QueueBlock();
            }
            QueueBlock();
            while (pending.Count > 0) Publish();
        }
        finally
        {
            // A source error must not leave compressors running past the caller's cancellation.
            foreach (var block in pending)
                try { block.Job.Wait(); } catch (AggregateException) { /* Original failure is propagated. */ }
        }

        token.ThrowIfCancellationRequested();
        using var index = new MemoryStream();
        using var writer = new BinaryWriter(index, Utf8, true);
        writer.Write(items.Count);
        writer.Write(blocks.Count);
        foreach (var block in blocks)
        {
            writer.Write(block.Raw);
            writer.Write(block.Stored);
            writer.Write(block.Crc);
        }
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            byte[] name = Utf8.GetBytes(item.Name.Replace('\\', '/'));
            if (name.Length is < 1 or > MaxName || index.Length + name.Length + 21 > MaxIndex)
                throw new IOException("MOA 파일 목록의 크기 한도를 초과했습니다.");
            writer.Write((byte)(item.IsDirectory ? 1 : 0));
            writer.Write(item.Size);
            writer.Write(item.Modified.ToFileTimeUtc());
            writer.Write(name.Length);
            writer.Write(name);
        }
        writer.Flush();
        int length = checked((int)index.Length);
        byte[] raw = index.GetBuffer(), compressed = BufferFor(length);
        int packed = Encode(raw, length, compressed, level == 1 ? 1 : 5);
        token.ThrowIfCancellationRequested();
        output.Write(packed == length ? raw : compressed, 0, packed);
        using var footer = new BinaryWriter(output, Utf8, true);
        footer.Write(length);
        footer.Write(packed);
        footer.Write(Deflate.Crc32(0, raw, length));
        footer.Write(End);
    }
}
