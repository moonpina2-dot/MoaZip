using System;
using System.IO;
using System.Text;
using System.Threading;
using Codec = SharpCompress.Compressors;

namespace MoaZip.Core;

// A PKZIP disk number is zero based. A local header offset is relative to
// that disk, including the 4-byte spanning signature on the first disk.
// Present a conventional ZIP to both codecs without copying file payloads.
internal static class ZipVolumes
{
    private const uint End = 0x06054b50, Locator = 0x07064b50, End64 = 0x06064b50;
    internal const uint Marker = 0x08074b50;
    private const long MaxDirectory = 256L << 20;
    private static InvalidDataException Invalid() =>
        new("분할 ZIP의 조각 순서나 디렉터리 정보가 올바르지 않습니다. 같은 압축 파일의 조각을 모두 모아 주세요.");
    private static int U16(byte[] data, int i) => BitConverter.ToUInt16(data, i);
    private static uint U32(byte[] data, int i) => BitConverter.ToUInt32(data, i);
    private static void Put(byte[] data, int i, long number, int size)
    {
        for (int n = 0; n < size; ++n, number >>= 8) data[i + n] = (byte)number;
    }

    private static byte[] Read(Stream input, int count)
    {
        var result = new byte[count];
        for (int i = 0; i < count;)
        {
            int n = input.Read(result, i, count - i);
            if (n == 0) throw Invalid();
            i += n;
        }
        return result;
    }

    // The bundled ZIP reader only accepts 128/256-bit AES and UTF-8
    // passwords. Read the WinZip envelope directly for 192-bit archives
    // and legacy localized passwords. Check both headers before passing
    // the authenticated payload to the regular stream decompressors.
    internal static Stream OpenAes(Stream input, ICSharpCode.SharpZipLib.Zip.ZipEntry entry,
        string password, Encoding? legacy, CancellationToken token)
    {
        static InvalidDataException InvalidAes() => new("암호화된 ZIP 항목의 정보가 올바르지 않습니다.");
        if (entry.Offset < 0 || entry.Offset > input.Length - 30) throw InvalidAes();
        input.Position = entry.Offset;
        byte[] header = Read(input, 30);
        if (U32(header, 0) != 0x04034b50 || (U16(header, 6) & 1) == 0 || U16(header, 8) != 99)
            throw InvalidAes();
        int method = (int)entry.CompressionMethod;
        int saltSize = entry.AESKeySize / 16;
        int nameLength = U16(header, 26), extraSize = U16(header, 28);
        if (nameLength + extraSize > input.Length - input.Position) throw InvalidAes();
        input.Position += nameLength;
        byte[] extra = Read(input, extraSize);
        bool found = false;
        for (int i = 0; i <= extra.Length - 4;)
        {
            int n = U16(extra, i + 2);
            if (n > extra.Length - i - 4) throw InvalidAes();
            if (U16(extra, i) == 0x9901)
            {
                if (found || n != 7 || U16(extra, i + 4) is not (1 or 2) || U16(extra, i + 6) != 0x4541 ||
                    extra[i + 8] * 64 + 64 != entry.AESKeySize || U16(extra, i + 9) != method) throw InvalidAes();
                found = true;
            }
            i += 4 + n;
        }
        if (!found || entry.CompressedSize < saltSize + 12 || entry.CompressedSize > input.Length - input.Position)
            throw InvalidAes();
        long length = entry.CompressedSize - saltSize - 12;
        byte[] metadata = new byte[saltSize + 12];
        Read(input, saltSize + 2).CopyTo(metadata, 0);
        var slice = new ReadVolumes();
        if (length > 0) slice.Append(input, input.Position, length, borrowed: true);
        input.Position += length;
        Read(input, 10).CopyTo(metadata, saltSize + 2);
        var payload = ArchiveCipher.Open(slice, metadata, saltSize, false, password, token, legacy);
        try
        {
            if (method == 0) return payload;
            Stream decoded = method switch
            {
                8 => new ICSharpCode.SharpZipLib.Zip.Compression.Streams.InflaterInputStream(payload,
                    new ICSharpCode.SharpZipLib.Zip.Compression.Inflater(true), 65536),
                9 => new Codec.Deflate64.Deflate64Stream(payload, Codec.CompressionMode.Decompress),
                12 => new ICSharpCode.SharpZipLib.BZip2.BZip2InputStream(payload),
                14 => Lzma(),
                20 or 93 => new Codec.ZStandard.DecompressionStream(payload),
                95 => new Codec.Xz.XZStream(payload),
                98 => Codec.PPMd.PpmdStream.Create(new Codec.PPMd.PpmdProperties(Read(payload, 2)), payload, false),
                _ => throw new NotSupportedException()
            };
            return new DecodedPayload(decoded, payload);
        }
        catch { payload.Dispose(); throw; }

        Stream Lzma()
        {
            byte[] version = Read(payload, 4);
            if (U16(version, 2) != 5) throw InvalidAes();
            byte[] props = Read(payload, 5);
            if (props[0] >= 225 || U32(props, 1) > (512U << 20)) throw InvalidAes();
            return Codec.LZMA.LzmaStream.Create(props, payload, length - 9, (entry.Flags & 2) == 0 ? entry.Size : -1);
        }
    }

    // Some decompressors borrow their stream and others take ownership.
    // Dispose the cipher in both cases, including on a cancelled preview.
    private sealed class DecodedPayload(Stream decoded, ArchiveCipher payload) : DecoderStream
    {
        public override int Read(byte[] buffer, int offset, int count) => decoded.Read(buffer, offset, count);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { decoded.Dispose(); }
                finally { payload.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }

    // A comment may itself contain a complete 22-byte PK0506 record. Prefer
    // a record whose directory actually ends here over a signature in text.
    internal static int FindEnd(byte[] tail, long start)
    {
        int fallback = -1;
        for (int i = tail.Length - 22; i >= 0; --i)
        {
            if (tail[i] != 0x50 || U32(tail, i) != End || i + 22 + U16(tail, i + 20) != tail.Length) continue;
            if (fallback == -1) fallback = i;
            if (i >= 20 && U32(tail, i - 20) == Locator) return i;
            int disk = U16(tail, i + 4), first = U16(tail, i + 6);
            long size = U32(tail, i + 12), offset = U32(tail, i + 16);
            if (first > disk || U16(tail, i + 10) > size / 46) continue;
            if (first < disk && size > 0) return i;
            if (offset + size == start + i && (size == 0 || offset < start ||
                (size >= 46 && U32(tail, (int)(offset - start)) == 0x02014b50))) return i;
        }
        return fallback;
    }

    private static int Width(string last, string selected)
    {
        int padding = VolumeNames.ZipPadding(selected);
        if (padding != 0) return padding;
        for (int width = 2; width <= 8; ++width)
            if (VolumeNames.Exists(VolumeNames.ZipVolume(last, 1, width))) return width;
        return 0;
    }

    // Some utilities simply slice an ordinary byte stream. Even the end
    // record or its comment may straddle the boundary before the last byte.
    private static Stream Sliced(string path, string last, int width, FileStream final, CancellationToken token)
    {
        var parts = new ReadVolumes();
        try
        {
            int required = VolumeNames.Ordinal(path);
            for (int i = 1; i <= 99999; ++i)
            {
                token.ThrowIfCancellationRequested();
                string name = VolumeNames.ZipVolume(last, i, width);
                if (!VolumeNames.Exists(name))
                {
                    if (i <= required || VolumeNames.Exists(VolumeNames.ZipVolume(last, i + 1, width)))
                        throw VolumeNames.Missing(name);
                    break;
                }
                parts.AppendPart(name);
            }
            parts.Append(final, 0, final.Length);
            int count = (int)Math.Min(65557 + 20, parts.Length);
            long start = parts.Length - count;
            parts.Position = start;
            byte[] tail = Read(parts, count);
            int end = FindEnd(tail, start);
            if (end < 0 || U32(tail, end + 4) != 0) throw Invalid();
            if (end >= 20 && U32(tail, end - 20) == Locator)
            {
                long at = BitConverter.ToInt64(tail, end - 12);
                if (U32(tail, end - 16) != 0 || U32(tail, end - 4) > 1 || at < 0 || at > start + end - 76)
                    throw Invalid();
                parts.Position = at;
                if (U32(Read(parts, 4), 0) != End64) throw Invalid();
            }
            else if ((long)U32(tail, end + 16) + U32(tail, end + 12) != start + end) throw Invalid();
            parts.Position = 0;
            return parts;
        }
        catch { parts.Dispose(); throw; }
    }

    internal static Stream Open(string path, CancellationToken token)
    {
        string lastName = VolumeNames.First(path);
        bool byPart = VolumeNames.ZipPart(path);
        FileStream? last = ReadVolumes.OpenFile(lastName, byPart);
        ReadVolumes? all = null;
        try
        {
            int n = (int)Math.Min(65557 + 20, last.Length);
            last.Position = last.Length - n;
            byte[] tail = Read(last, n);
            int end = FindEnd(tail, last.Length - n);
            bool wide = end >= 20 && U32(tail, end - 20) == Locator;
            long disk = end < 0 ? 0 : wide && U32(tail, end - 4) != 0 ? U32(tail, end - 4) - 1L : U16(tail, end + 4);
            if (disk < 0 || disk > 99999) throw Invalid();
            long endPosition = last.Length - n + end;
            bool marker = false;
            if (disk == 0)
            {
                last.Position = 0;
                marker = last.Length >= 8 && U32(Read(last, 4), 0) == Marker;
                if (!marker)
                {
                    bool sliced = end < 0 || (!wide && U16(tail, end + 10) == 0 && U32(tail, end + 12) == 0) ||
                        (wide ? BitConverter.ToInt64(tail, end - 12) > endPosition - 76 :
                        U32(tail, end + 16) + (long)U32(tail, end + 12) > endPosition);
                    if (sliced)
                    {
                        int digits = Width(lastName, path);
                        if (digits != 0)
                        {
                            var joined = Sliced(path, lastName, digits, last, token);
                            last = null;
                            return joined;
                        }
                        if (byPart) throw VolumeNames.Missing(VolumeNames.ZipVolume(lastName, 1));
                    }
                    if (byPart) throw Invalid();
                    last.Position = 0;
                    var single = last;
                    last = null;
                    return single;
                }
            }
            if (end < 0 || (byPart && (VolumeNames.Ordinal(path) <= 0 || VolumeNames.Ordinal(path) > disk))) throw Invalid();
            all = new ReadVolumes();
            int width = disk == 0 ? 2 : Math.Max(2, Width(lastName, path));
            for (int k = 1; k <= disk; ++k)
            {
                token.ThrowIfCancellationRequested();
                all.AppendPart(VolumeNames.ZipVolume(lastName, k, width));
            }
            long directoryEnd = all.Length + endPosition;
            all.Append(last, 0, last.Length);
            last = null;
            long entries = U16(tail, end + 10), size = U32(tail, end + 12), offset = U32(tail, end + 16);
            int startDisk = U16(tail, end + 6);
            if (wide)
            {
                int locatorDisk = checked((int)U32(tail, end - 16));
                long wideEnd = Absolute(all, locatorDisk, BitConverter.ToInt64(tail, end - 12));
                if (wideEnd > directoryEnd - 76) throw Invalid();
                all.Position = wideEnd;
                var e = Read(all, 56);
                if (U32(e, 0) != End64 || U32(e, 16) != locatorDisk ||
                    BitConverter.ToInt64(e, 4) != directoryEnd - 32 - wideEnd) throw Invalid();
                startDisk = checked((int)U32(e, 20));
                entries = BitConverter.ToInt64(e, 32);
                size = BitConverter.ToInt64(e, 40);
                offset = BitConverter.ToInt64(e, 48);
                directoryEnd = wideEnd;
            }
            long directory = Absolute(all, startDisk, offset);
            if (size < 0 || size > MaxDirectory || entries < 0 || entries > size / 46 ||
                directoryEnd - directory != size) throw Invalid();
            all.Position = 0;
            int skip = U32(Read(all, 4), 0) == Marker ? 4 : 0;
            if (directory < skip) throw Invalid();
            all.Position = directory;
            var adjusted = new MemoryStream((int)size + 98);
            for (long i = 0; i < entries; ++i)
            {
                token.ThrowIfCancellationRequested();
                var record = new Record(all);
                long local = Absolute(all, record.Disk, record.Offset);
                if (local < skip || local > directory - 30) throw Invalid();
                record.Move(0, local - skip);
                record.Write(adjusted);
            }
            if (all.Position != directoryEnd) throw Invalid();
            var comment = new byte[n - end - 22];
            Buffer.BlockCopy(tail, end + 22, comment, 0, comment.Length);
            WriteEnd(adjusted, 0, 0, entries, entries, adjusted.Length, directory - skip,
                directory - skip + adjusted.Length, comment);
            var result = new ReadVolumes { OriginalSize = all.Length };
            if (directory > skip)
            {
                result.Append(all, skip, directory - skip);
                all = null;
            }
            result.Append(adjusted, 0, adjusted.Length);
            return result;
        }
        finally
        {
            all?.Dispose();
            last?.Dispose();
        }
    }

    private static long Absolute(ReadVolumes volumes, int disk, long offset)
    {
        if (offset < 0 || offset > volumes.DiskLength(disk)) throw Invalid();
        return volumes.Start(disk) + offset;
    }

    // Retain timestamp, encryption, language, comment and size fields. ZIP64
    // contributes only the fields whose classic counterparts are sentinels.
    internal sealed class Record
    {
        private readonly byte[] header;
        private readonly byte[] name;
        private readonly byte[] comment;
        private byte[] extra;
        private int wide = -1, wideSize, sizes;
        internal int Disk { get; }
        internal long Offset { get; }
        internal int Length => 46 + name.Length + extra.Length + comment.Length;

        internal Record(Stream input)
        {
            header = Read(input, 46);
            if (U32(header, 0) != 0x02014b50) throw Invalid();
            name = Read(input, U16(header, 28));
            extra = Read(input, U16(header, 30));
            comment = Read(input, U16(header, 32));
            Disk = U16(header, 34);
            Offset = U32(header, 42);
            sizes = (U32(header, 24) == uint.MaxValue ? 8 : 0) + (U32(header, 20) == uint.MaxValue ? 8 : 0);
            for (int p = 0; p <= extra.Length - 4;)
            {
                int size = U16(extra, p + 2);
                if (size > extra.Length - p - 4) throw Invalid();
                if (U16(extra, p) == 1)
                {
                    wide = p;
                    wideSize = size;
                    break;
                }
                p += size + 4;
            }
            int fields = sizes + (Offset == uint.MaxValue ? 8 : 0) + (Disk == ushort.MaxValue ? 4 : 0);
            if (fields > wideSize) throw Invalid();
            if (Offset == uint.MaxValue) Offset = BitConverter.ToInt64(extra, wide + 4 + sizes);
            if (Disk == ushort.MaxValue) Disk = checked((int)U32(extra, wide + fields));
        }

        // Some producers leave a stale Unicode Path extra field after a
        // rename. Its CRC must match the original central-directory bytes.
        // A user-selected legacy code page takes precedence over guesses.
        internal string? OverrideName(int codePage)
        {
            if (codePage == ArchiveText.RepairUtf8)
                return ArchiveText.Restore(OverrideName(0) ?? ArchiveText.Name(name, 0, name.Length));
            bool utf8 = (U16(header, 8) & 0x800) != 0;
            if (utf8)
            {
                try { return ArchiveText.Utf8.GetString(name); }
                catch (DecoderFallbackException) { /* Broken UTF-8 flag. */ }
            }
            if (codePage != 0) return ArchiveText.Name(name, 0, name.Length, codePage);
            for (int p = 0; p <= extra.Length - 4;)
            {
                int count = U16(extra, p + 2);
                if (count > extra.Length - p - 4) break;
                if (U16(extra, p) == 0x7075 && count > 5 && extra[p + 4] == 1 &&
                    U32(extra, p + 5) == MoaEngine.Deflate.Crc32(0, name, name.Length))
                {
                    try { return ArchiveText.Utf8.GetString(extra, p + 9, count - 5); }
                    catch (DecoderFallbackException) { return null; }
                }
                p += 4 + count;
            }
            return null;
        }

        internal void Move(int disk, long offset)
        {
            if (disk < 0 || offset < 0) throw Invalid();
            Put(header, 34, Math.Min(ushort.MaxValue, disk), 2);
            Put(header, 42, Math.Min(uint.MaxValue, offset), 4);
            bool large = offset >= uint.MaxValue, many = disk >= ushort.MaxValue;
            if (wide < 0 && !large && !many) return;
            int size = sizes + (large ? 8 : 0) + (many ? 4 : 0);
            int start = wide < 0 ? extra.Length : wide;
            int end = wide < 0 ? start : start + wideSize + 4;
            int length = size > 0 ? size + 4 : 0;
            int newSize = extra.Length - end + start + length;
            if (newSize > ushort.MaxValue) throw Invalid();
            var bytes = new byte[newSize];
            Buffer.BlockCopy(extra, 0, bytes, 0, start);
            Buffer.BlockCopy(extra, end, bytes, start + length, extra.Length - end);
            if (size > 0)
            {
                Put(header, 6, Math.Max(U16(header, 6), 45), 2);
                Put(bytes, start, 1, 2);
                Put(bytes, start + 2, size, 2);
                if (sizes > 0) Buffer.BlockCopy(extra, wide + 4, bytes, start + 4, sizes);
                if (large) Put(bytes, start + 4 + sizes, offset, 8);
                if (many) Put(bytes, start + size, disk, 4);
            }
            extra = bytes;
            Put(header, 30, bytes.Length, 2);
        }

        internal void Write(Stream output)
        {
            output.Write(header, 0, header.Length);
            output.Write(name, 0, name.Length);
            output.Write(extra, 0, extra.Length);
            output.Write(comment, 0, comment.Length);
        }
    }

    internal static void WriteEnd(Stream output, int disk, int startDisk, long countHere, long count,
        long size, long offset, long end, byte[]? comment = null)
    {
        using var w = new BinaryWriter(output, Encoding.UTF8, true);
        if (disk >= ushort.MaxValue || count >= ushort.MaxValue || size >= uint.MaxValue || offset >= uint.MaxValue)
        {
            w.Write(End64);
            w.Write(44L);
            w.Write((ushort)45);
            w.Write((ushort)45);
            w.Write(disk);
            w.Write(startDisk);
            w.Write(countHere);
            w.Write(count);
            w.Write(size);
            w.Write(offset);
            w.Write(Locator);
            w.Write(disk);
            w.Write(end);
            w.Write(disk + 1);
        }
        w.Write(End);
        w.Write((ushort)Math.Min(disk, ushort.MaxValue));
        w.Write((ushort)Math.Min(startDisk, ushort.MaxValue));
        w.Write((ushort)Math.Min(countHere, ushort.MaxValue));
        w.Write((ushort)Math.Min(count, ushort.MaxValue));
        w.Write((uint)Math.Min(size, uint.MaxValue));
        w.Write((uint)Math.Min(offset, uint.MaxValue));
        w.Write((ushort)(comment?.Length ?? 0));
        if (comment != null) w.Write(comment);
    }
}
