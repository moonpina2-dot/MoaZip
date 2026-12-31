using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace MoaEngine;

/// <summary>Creates unencrypted, directly seekable 7z archives.</summary>
public static partial class SevenZipWriter
{
    internal static readonly byte[] Signature = { 0x37, 0x7A, 0xBC, 0xAF, 0x27, 0x1C, 0, 4 };
    private const int BatchBytes = 32 * 1024 * 1024;
    private const int IoBytes = 1024 * 1024;
    // Keep archives readable without a compatibility DLL. Match SevenZipReader.
    private const int MaxItems = 1_000_000;
    private const int MaxHeader = 64 << 20;
    private const string HeaderTooLarge = "7Z 초고속 모드의 파일 목록은 64 MiB까지 지원합니다. 압축할 항목을 나눠 주세요.";

    private struct Packed
    {
        public int Offset;
        public long Size;
        public uint Crc;
        public bool Deflated;
    }

    /// <summary>
    /// Writes one 7z folder (independent compressed stream) per nonempty file.
    /// The caller owns the seekable output and publishes it only after success.
    /// </summary>
    public static void Write(Stream output, IReadOnlyList<SourceItem> items, Action<int, string>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!output.CanSeek || !output.CanWrite)
            throw new ArgumentException("압축 파일을 쓸 수 있는 탐색 가능한 스트림이 필요합니다.", nameof(output));
        if (items.Count > MaxItems)
            throw new IOException("7Z 초고속 모드는 최대 100만 개 항목을 지원합니다. 압축할 항목을 나눠 주세요.");
        long total = 0, minimumHeader = 0;
        int capacity = 0;
        bool large = false;
        foreach (var item in items)
        {
            token.ThrowIfCancellationRequested();
            if (item.Size < 0 || (item.IsDirectory && item.Size != 0) || string.IsNullOrEmpty(item.Name)
                || item.Name.IndexOf('\0') >= 0 || (item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("압축할 수 없는 항목입니다. " + item.Name);
            // UTF-16 name and terminator, timestamp, attributes. A nonempty
            // file also needs at least two sizes, a Copy folder and its CRC.
            minimumHeader += 2L * item.Name.Length + 14 + (item.Size == 0 ? 0 : 9);
            if (minimumHeader > MaxHeader) throw new IOException(HeaderTooLarge);
            total = checked(total + item.Size);
            if (item.Size > BatchBytes) large = true;
            else capacity = Math.Min(BatchBytes, capacity + (int)item.Size);
        }

        long start = output.Position;
        output.Write(new byte[32], 0, 32);
        var data = new Packed[items.Count];
        using (var batch = new Batch(items, data, capacity, large, token))
        {
            long done = 0;
            int lastPercent = -1;
            void Advance(long bytes, string name)
            {
                done += bytes;
                int percent = (int)Math.Min(99, 100.0 * done / Math.Max(total, 1));
                if (percent <= lastPercent) return;
                progress?.Invoke(percent, name);
                lastPercent = percent;
            }

            for (int first = 0; first < items.Count;)
            {
                token.ThrowIfCancellationRequested();
                if (items[first].Size > BatchBytes)
                {
                    data[first] = batch.StreamFile(output, items[first], Advance);
                    first++;
                    continue;
                }
                int end = batch.Prepare(first);
                for (int i = first; i < end; i++)
                {
                    token.ThrowIfCancellationRequested();
                    if (items[i].Size == 0) continue;
                    batch.WriteFile(output, data[i]);
                    Advance(items[i].Size, items[i].Name);
                }
                first = end;
            }
        }
        token.ThrowIfCancellationRequested();
        WriteHeader(output, start, items, data, token);
        token.ThrowIfCancellationRequested();
    }

    // Two fixed-size windows hold the raw bytes and candidate compressed bytes.
    // No job waits for an output lock. The caller flushes completed windows in
    // input order, so worker timing never changes entry order.
    private sealed class Batch : IDisposable
    {
        private readonly IReadOnlyList<SourceItem> items;
        private readonly Packed[] packed;
        private readonly byte[] raw, compressed;
        private readonly IntPtr[] compressors;
        private readonly CancellationToken token;

        internal Batch(IReadOnlyList<SourceItem> items, Packed[] packed, int capacity, bool large, CancellationToken token)
        {
            this.items = items;
            this.packed = packed;
            this.token = token;
            raw = new byte[Math.Max(capacity, large ? IoBytes : 0)];
            compressed = new byte[Math.Max(capacity, large ? 65536 : 0)];
            compressors = new IntPtr[Math.Min(8, Math.Min(Environment.ProcessorCount, items.Count))];
        }

        private IntPtr Compressor(int worker)
        {
            if (compressors[worker] == IntPtr.Zero) compressors[worker] = Deflate.NewCompressor();
            return compressors[worker];
        }

        internal int Prepare(int first)
        {
            int end = first, offset = 0;
            while (end < items.Count && end - first < 2048 && items[end].Size <= raw.Length - offset)
            {
                packed[end].Offset = offset;
                offset += (int)items[end++].Size;
            }
            int next = first - 1;
            int workers = Math.Min(compressors.Length, end - first);
            void Process(int worker)
            {
                for (int i; (i = Interlocked.Increment(ref next)) < end;)
                {
                    token.ThrowIfCancellationRequested();
                    var entry = items[i];
                    if (entry.IsDirectory) continue;
                    int count = (int)entry.Size, start = packed[i].Offset;
                    using (var file = entry.OpenRead())
                        ReadExactly(file, start, count);
                    if (count == 0) continue;
                    packed[i].Crc = Deflate.Crc32(0, raw, start, count);
                    int size = Deflate.Compress(Compressor(worker), raw, compressed, start, count);
                    packed[i].Deflated = size > 0;
                    packed[i].Size = size > 0 ? size : count;
                }
            }

            if (workers == 1 || (end - first < 4 && offset < 128 * 1024)) Process(0);
            else
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token };
                try { Parallel.For(0, workers, options, Process); }
                catch (AggregateException e)
                {
                    token.ThrowIfCancellationRequested();
                    ExceptionDispatchInfo.Capture(e.Flatten().InnerExceptions[0]).Throw();
                }
            }
            return end;
        }

        internal void WriteFile(Stream output, Packed entry)
        {
            var buffer = entry.Deflated ? compressed : raw;
            int remaining = checked((int)entry.Size), offset = entry.Offset;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int n = Math.Min(remaining, IoBytes);
                output.Write(buffer, offset, n);
                remaining -= n;
                offset += n;
            }
        }

        private void ReadExactly(FileStream file, int offset, int count)
        {
            while (count > 0)
            {
                token.ThrowIfCancellationRequested();
                int n = file.Read(raw, offset, Math.Min(count, IoBytes));
                if (n == 0) throw new EndOfStreamException("원본 파일이 잘렸습니다. " + file.Name);
                offset += n;
                count -= n;
            }
        }

        // Large files stay in a single standards-compatible raw DEFLATE stream.
        // Sample multiple positions so a file with a compressed body and a
        // short compressible preamble doesn't unnecessarily hit the slow path.
        private bool Compressible(FileStream file)
        {
            const int sample = 64 * 1024;
            for (int i = 0; i < 5; i++)
            {
                file.Position = ((file.Length - sample) / 4) * i;
                ReadExactly(file, 0, sample);
                int size = Deflate.Compress(Compressor(0), raw, compressed, 0, sample);
                if (size > 0 && size <= sample * 0.98) return true;
            }
            return false;
        }

        internal Packed StreamFile(Stream output, SourceItem source, Action<long, string> advance)
        {
            using var file = source.OpenRead();
            bool deflate = Compressible(file);
            file.Position = 0;
            long start = output.Position;
            uint crc = 0;
            using (var encoder = deflate ? new DeflateStream(output, CompressionLevel.Fastest, true) : null)
            {
                long remaining = source.Size;
                while (remaining != 0)
                {
                    int count = (int)Math.Min(IoBytes, remaining);
                    ReadExactly(file, 0, count);
                    crc = Deflate.Crc32(crc, raw, count);
                    (encoder ?? output).Write(raw, 0, count);
                    advance(count, source.Name);
                    remaining -= count;
                }
            }
            return new Packed { Size = output.Position - start, Deflated = deflate, Crc = crc };
        }

        public void Dispose()
        {
            foreach (IntPtr compressor in compressors)
                if (compressor != IntPtr.Zero) Deflate.libdeflate_free_compressor(compressor);
        }
    }
}
