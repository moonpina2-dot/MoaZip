using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace MoaEngine;

/// <summary>
/// Reads standard 7z 0.4 archives with inline headers and one Copy or Deflate
/// stream per nonempty file. Other layouts are left to the compatibility reader.
/// </summary>
public sealed class SevenZipReader : IArchiveReader
{
    private const int MaxHeader = 64 << 20;
    private const int MaxItems = 1_000_000;
    private const int BufferedLimit = 32 << 20;
    private const int Chunk = 1 << 20;
    private readonly Stream source;
    private readonly Folder[] folders;
    private readonly int[] folderIndex;
    public IReadOnlyList<ArchiveItem> Entries { get; }

    // A "folder" in 7z is a coder graph, independent of filesystem directories.
    private struct Folder
    {
        public long Offset, Packed, Size;
        public uint Crc;
        public bool Deflated;
    }

    private SevenZipReader(Stream source, Folder[] folders, int[] folderIndex, ArchiveItem[] entries)
    {
        this.source = source;
        this.folders = folders;
        this.folderIndex = folderIndex;
        Entries = entries;
    }

    private sealed class Unsupported : Exception { }
    private static InvalidDataException Invalid() => new("7Z 헤더가 손상되었거나 일부 데이터가 없습니다.");

    /// <summary>Returns null for a different format or an unsupported 7z layout.</summary>
    public static SevenZipReader? TryOpen(Stream source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (source.Length < 32) return null;
        source.Position = 0;
        var start = new byte[32];
        ReadBytes(source, start, start.Length, token);
        for (int i = 0; i < SevenZipWriter.Signature.Length; i++)
            if (start[i] != SevenZipWriter.Signature[i]) return null;

        uint startCrc = BitConverter.ToUInt32(start, 8);
        long offset = BitConverter.ToInt64(start, 12);
        long length = BitConverter.ToInt64(start, 20);
        uint headerCrc = BitConverter.ToUInt32(start, 28);
        Buffer.BlockCopy(start, 12, start, 0, 20);
        if (Deflate.Crc32(0, start, 20) != startCrc || offset < 0 || length < 0 ||
            offset > source.Length - 32 || length > source.Length - 32 - offset) throw Invalid();
        if (length > MaxHeader || length != source.Length - 32 - offset) return null;
        if (length == 0)
        {
            if (offset != 0 || headerCrc != 0) throw Invalid();
            return new SevenZipReader(source, Array.Empty<Folder>(), Array.Empty<int>(), Array.Empty<ArchiveItem>());
        }

        source.Position = 32 + offset;
        if (source.ReadByte() != 1) return null; // Encoded header, including password-protected names.
        var header = new byte[(int)length];
        source.Position = 32 + offset;
        ReadBytes(source, header, header.Length, token);
        if (Deflate.Crc32(0, header, header.Length) != headerCrc) throw Invalid();
        try { return new Header(header, token).Parse(source, offset); }
        catch (Unsupported) { return null; }
        catch (DecoderFallbackException) { throw Invalid(); }
    }

    private static void ReadBytes(Stream stream, byte[] bytes, int count, CancellationToken token)
    {
        int done = 0;
        while (done < count)
        {
            token.ThrowIfCancellationRequested();
            int read = stream.Read(bytes, done, Math.Min(Chunk, count - done));
            if (read <= 0) throw Invalid();
            done += read;
        }
    }

    private sealed class Header(byte[] bytes, CancellationToken token)
    {
        private static readonly Encoding Utf16 = new UnicodeEncoding(false, false, true);
        private int position;
        private int Remaining => bytes.Length - position;
        private byte Next => Remaining > 0 ? bytes[position] : throw Invalid();
        private byte Take() => Remaining > 0 ? bytes[position++] : throw Invalid();
        private void Require(byte expected) { if (Take() != expected) throw Invalid(); }
        private void Support(byte expected) { if (Take() != expected) throw new Unsupported(); }

        private uint UInt32()
        {
            if (Remaining < 4) throw Invalid();
            position += 4;
            return BitConverter.ToUInt32(bytes, position - 4);
        }

        // Leading one bits count the little-endian bytes that follow. The
        // remaining bits in the first byte hold the upper part of the number.
        private long Number()
        {
            int first = Take(), mask = 128;
            long value = 0;
            for (int shift = 0; shift < 64; shift += 8, mask >>= 1)
            {
                if ((first & mask) == 0) return value | ((long)(first & (mask - 1)) << shift);
                value |= (long)Take() << shift;
            }
            return value >= 0 ? value : throw Invalid();
        }

        private int Count()
        {
            long count = Number();
            if (count > Remaining) throw Invalid();
            if (count > MaxItems) throw new Unsupported();
            return (int)count;
        }

        internal SevenZipReader Parse(Stream source, long packedSize)
        {
            Require(1); // Header
            Folder[] folders = Next == 4 ? Streams(packedSize) : Array.Empty<Folder>();
            Support(5); // FilesInfo
            int count = Count();
            if (count < folders.Length || count > Remaining / 2 || (folders.Length == 0 && packedSize != 0))
                throw Invalid();
            var items = new ArchiveItem[count];
            for (int i = 0; i < count; i++) items[i] = new ArchiveItem();
            int emptyStream = 0, emptyFile = 0;
            uint seen = 0;
            while (Next != 0)
            {
                token.ThrowIfCancellationRequested();
                byte id = Take();
                long length = Number();
                if (length > Remaining) throw Invalid();
                int end = position + (int)length;
                if (id != 0x19)
                {
                    if (id >= 32) throw new Unsupported();
                    if ((seen & (1u << id)) != 0) throw Invalid();
                    seen |= 1u << id;
                }
                switch (id)
                {
                    case 0x0E: // EmptyStream
                        emptyStream = Bits(count, end);
                        break;
                    case 0x0F: // EmptyFile is indexed over EmptyStream members only.
                        if (emptyStream == 0) throw Invalid();
                        emptyFile = Bits(count - folders.Length, end);
                        break;
                    case 0x11: // Name
                        Support(0);
                        for (int i = 0; i < count; i++)
                        {
                            token.ThrowIfCancellationRequested();
                            int start = position;
                            while (position <= end - 2 && (bytes[position] | bytes[position + 1]) != 0)
                                position += 2;
                            if (position > end - 2 || position <= start || position - start >= 65534)
                                throw Invalid();
                            items[i].Path = Utf16.GetString(bytes, start, position - start);
                            position += 2;
                        }
                        break;
                    case 0x14: // MTime, all defined and inline
                        Support(1);
                        Support(0);
                        if (end - position != count * 8) throw Invalid();
                        foreach (var item in items)
                        {
                            long time = BitConverter.ToInt64(bytes, position);
                            if (time < 0 || time > 2650467743999999999L) throw Invalid();
                            item.Modified = DateTime.FromFileTime(time);
                            position += 8;
                        }
                        break;
                    case 0x15: // WinAttributes
                        Support(1);
                        Support(0);
                        if (end - position != count * 4) throw Invalid();
                        foreach (var item in items) item.Attributes = UInt32();
                        break;
                    case 0x19: // Optional alignment
                        while (position < end) Require(0);
                        break;
                    default: throw new Unsupported();
                }
                if (position != end) throw Invalid();
            }
            Require(0); // FilesInfo end
            Require(0); // Header end
            if (Remaining != 0 || (count > 0 && (seen & (1u << 0x11)) == 0)) throw Invalid();
            var mapping = new int[count];
            int empty = 0, nonempty = 0;
            for (int i = 0; i < count; i++)
            {
                token.ThrowIfCancellationRequested();
                var item = items[i];
                if (Bit(emptyStream, i))
                {
                    if (empty == count - folders.Length) throw Invalid();
                    mapping[i] = -1;
                    item.IsDirectory = !Bit(emptyFile, empty++);
                }
                else
                {
                    if (nonempty >= folders.Length) throw Invalid();
                    mapping[i] = nonempty;
                    item.Size = folders[nonempty].Size;
                    item.PackedSize = folders[nonempty++].Packed;
                }
            }
            if (nonempty != folders.Length) throw Invalid();
            return new SevenZipReader(source, folders, mapping, items);
        }

        private int Bits(int count, int end)
        {
            int start = position;
            if (end - start != (count + 7) / 8) throw Invalid();
            if (count % 8 != 0 && (bytes[end - 1] & (255 >> (count % 8))) != 0) throw Invalid();
            position = end;
            return start;
        }

        private bool Bit(int start, int index) =>
            start != 0 && (bytes[start + index / 8] & (128 >> (index % 8))) != 0;

        private Folder[] Streams(long packedSize)
        {
            Require(4); // MainStreamsInfo
            Support(6); // PackInfo
            if (Number() != 0) throw new Unsupported();
            int count = Count();
            if (count == 0 || count > Remaining / 5) throw Invalid();
            Require(9); // Size
            var folders = new Folder[count];
            long packed = 0;
            for (int i = 0; i < count; ++i)
            {
                token.ThrowIfCancellationRequested();
                long size = Number();
                if (size <= 0 || size > packedSize - packed) throw Invalid();
                folders[i].Offset = 32 + packed;
                folders[i].Packed = size;
                packed += size;
            }
            if (packed != packedSize) throw Invalid();
            Support(0); // No separate packed CRCs
            Require(7); // UnpackInfo
            Require(11); // Folder
            if (Number() != count) throw new Unsupported();
            Support(0); // Inline
            for (int i = 0; i < count; i++)
            {
                if (Number() != 1) throw new Unsupported();
                byte flags = Take();
                if (flags == 1 && Take() == 0) continue; // Copy
                if (flags != 3 || Take() != 4 || Take() != 1 || Take() != 8) throw new Unsupported();
                folders[i].Deflated = true;
            }
            Require(12); // CodersUnpackSize
            long unpacked = 0;
            for (int i = 0; i < count; i++)
            {
                long size = Number();
                if (size > long.MaxValue - unpacked || (!folders[i].Deflated && size != folders[i].Packed)) throw Invalid();
                if (size == 0) throw new Unsupported();
                folders[i].Size = size;
                unpacked += size;
            }
            // Some 7z writers store these under SubStreamsInfo instead. The
            // two representations agree when every folder has a single file.
            bool digests = Next == 10;
            if (digests) Checksums(folders);
            Require(0);
            if (Next == 8)
            {
                Take();
                if (!digests && Next == 10) { Checksums(folders); digests = true; }
                Support(0); // Multiple substreams (solid) need the compatibility reader.
            }
            if (!digests) throw new Unsupported();
            Require(0);
            return folders;
        }

        private void Checksums(Folder[] folders)
        {
            Require(10);
            Support(1); // All defined
            for (int i = 0; i < folders.Length; i++) folders[i].Crc = UInt32();
        }
    }

    public void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int count = indexes?.Length ?? Entries.Count;
        long total = 0, done = 0;
        for (int i = 0; i < count; i++)
        {
            int index = indexes?[i] ?? i;
            if ((uint)index >= folderIndex.Length) throw new ArgumentOutOfRangeException(nameof(indexes));
            int folder = folderIndex[index];
            if (folder >= 0) total = checked(total + folders[folder].Size);
        }
        int previous = -1;
        byte[] packed = Array.Empty<byte>(), output = Array.Empty<byte>();
        using var decoder = new Inflate();
        for (int i = 0; i < count; i++)
        {
            token.ThrowIfCancellationRequested();
            int index = indexes?[i] ?? i;
            using Stream? destination = create?.Invoke(index);

            void Report(int bytes)
            {
                done += bytes;
                int percent = total > 0 ? (int)(99d * done / total) : (int)(99d * (i + 1) / count);
                if (percent > previous)
                {
                    previous = percent;
                    progress?.Invoke(percent, index);
                    token.ThrowIfCancellationRequested();
                }
            }

            int number = folderIndex[index];
            if (number < 0) { Report(0); continue; }
            Folder folder = folders[number];
            if (source.Position != folder.Offset) source.Position = folder.Offset;
            uint crc;
            if (folder.Deflated && folder.Packed <= BufferedLimit && folder.Size <= BufferedLimit)
            {
                int size = (int)folder.Size;
                Ensure(ref packed, (int)folder.Packed);
                Ensure(ref output, size);
                ReadBytes(source, packed, (int)folder.Packed, token);
                decoder.Decompress(packed, (int)folder.Packed, output, size);
                crc = Deflate.Crc32(0, output, size);
                for (int offset = 0; offset < size; offset += Chunk)
                {
                    token.ThrowIfCancellationRequested();
                    int length = Math.Min(Chunk, size - offset);
                    destination?.Write(output, offset, length);
                    Report(length);
                }
            }
            else
            {
                Ensure(ref output, (int)Math.Min(Chunk, folder.Size));
                using var slice = new PackedStream(source, folder.Packed, token);
                using var zip = folder.Deflated ? new DeflateStream(slice, CompressionMode.Decompress, true) : null;
                Stream data = zip ?? (Stream)slice;
                long left = folder.Size;
                crc = 0;
                while (left > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int read = data.Read(output, 0, (int)Math.Min(Chunk, left));
                    if (read <= 0) throw Invalid();
                    crc = Deflate.Crc32(crc, output, read);
                    destination?.Write(output, 0, read);
                    left -= read;
                    Report(read);
                }
                if ((zip != null && zip.ReadByte() >= 0) || slice.Remaining != 0) throw Invalid();
            }
            if (crc != folder.Crc) throw new InvalidDataException($"압축 데이터의 CRC가 일치하지 않습니다. {Entries[index].Path}");
        }
    }

    private static void Ensure(ref byte[] buffer, int size)
    {
        if (buffer.Length >= size) return;
        int capacity = 4096;
        while (capacity < size) capacity *= 2;
        buffer = new byte[capacity];
    }

    // A decoder may read ahead. Keep each stream strictly inside its own
    // packed range and return the final byte separately to detect excess data.
    private sealed class PackedStream(Stream source, long length, CancellationToken token) : Stream
    {
        public long Remaining { get; private set; } = length;
        public override int Read(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            if (count == 0) return 0;
            if (Remaining == 0) throw Invalid(); // Missing end-of-stream marker.
            int read = source.Read(buffer, offset, (int)Math.Min(count, Math.Max(1, Remaining - 1)));
            if (read == 0) throw Invalid();
            Remaining -= read;
            return read;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length { get; } = length;
        public override long Position { get => Length - Remaining; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
