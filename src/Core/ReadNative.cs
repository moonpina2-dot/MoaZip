using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ICSharpCode.SharpZipLib.GZip;
using ICSharpCode.SharpZipLib.Zip;
using SharpCompress.Archives;
using SharpCompress.Readers;
using Mode = SharpCompress.Compressors.CompressionMode;
using Codec = SharpCompress.Compressors;
using SC = SharpCompress.Common;

namespace MoaZip.Core;

// Both readers supply bytes only. ReadPaths validates every entry before we
// create any output, and ReadStage owns publication and rollback.
internal sealed class ReadSession : IDisposable
{
    private Stream source;
    private long? commentPosition;
    private readonly CancellationToken token;
    private readonly string? password;
    private readonly int codePage;
    private readonly Dictionary<int, string> zipNames = new();
    private readonly MoaEngine.IArchiveReader? independent;
    private BlockArchive? blocks;
    private IArchive? archive;
    private ZipFile? encryptedZip;
    private Encoding? zipLegacyPassword;
    private readonly List<IArchiveEntry> members = new();
    private Func<Stream>? singleStream;

    public ArchiveInfo Info { get; } = new();

    public ReadSession(string path, string? password, CancellationToken token, int codePage = 0)
    {
        token.ThrowIfCancellationRequested();
        this.token = token;
        this.password = password;
        this.codePage = codePage;
        Info.FilePath = Path.GetFullPath(path);
        source = Stream.Null;
        try
        {
            source = ReadVolumes.Open(Info.FilePath, token);
            Info.PackedSize = (source as ReadVolumes)?.OriginalSize ?? source.Length;
            independent = MoaEngine.MoaReader.TryOpen(source, token);
            if (independent != null) Info.Format = "MOA";
            else
            {
                source.Position = 0;
                independent = MoaEngine.SevenZipReader.TryOpen(source, token);
                if (independent != null) Info.Format = "7Z";
                else
                {
                    string extension = Path.GetExtension(path).ToLowerInvariant();
                    independent = extension switch
                    {
                        ".uu" or ".uue" or ".xxe" => new EncodedArchive(source, extension == ".xxe", codePage, token),
                        ".iso" or ".udf" or ".wim" or ".esd" => new DiscArchive(source, extension, token),
                        ".chm" => new ChmArchive(source, codePage, token),
                        ".pea" => new PeaReader((ReadVolumes)source, codePage, token),
                        ".zpaq" => new ZpaqArchive(source, path, codePage, token),
                        _ => AceArchive.TryOpen(source, Info.FilePath, codePage, token) ??
                            (MoaEngine.IArchiveReader?)WindowsArchive.TryOpen(source, Info.FilePath, token)
                    };
                    if (independent is AceArchive)
                    {
                        Info.Format = "ACE";
                        Info.PackedSize = source.Length;
                    }
                    else if (independent is DiscArchive image) Info.Format = image.Format;
                    else if (independent != null) Info.Format = Path.GetExtension(Info.FilePath).TrimStart('.').ToUpperInvariant();
                }
            }
            if (independent != null)
            {
                Info.UsesMoaEngine = true;
                ListIndependentEntries(independent.Entries);
                return;
            }
            source.Position = 0;
            OpenStream();
            token.ThrowIfCancellationRequested();
        }
        catch (Exception ex) when (IsCodecError(ex)) { Dispose(); throw DecodeError(ex, false); }
        catch { Dispose(); throw; }
    }

    private static bool IsLink(uint attributes) =>
        (attributes & (uint)FileAttributes.ReparsePoint) != 0 || (attributes >> 28) == 10;

    private void ListIndependentEntries(IReadOnlyList<MoaEngine.ArchiveItem> items)
    {
        var paths = new ReadPaths();
        var entries = new Entry[items.Count];
        for (int i = 0; i < items.Count; ++i)
        {
            token.ThrowIfCancellationRequested();
            var item = items[i];
            if (IsLink(item.Attributes))
                throw new InvalidDataException($"링크나 특수 항목은 열 수 없습니다. {item.Path}");
            if (item.Size < 0 || item.PackedSize < 0 || item.Size > long.MaxValue - Info.UnpackedSize)
                throw new InvalidDataException("항목의 크기가 올바르지 않습니다.");
            entries[i] = new Entry
            {
                Index = i, Path = paths.Add(item.Path, item.IsDirectory), IsDirectory = item.IsDirectory,
                Size = item.Size, PackedSize = independent is WindowsArchive or EncodedArchive or ZpaqArchive or DiscArchive or ChmArchive ? null : item.PackedSize,
                Modified = item.Modified
            };
            Info.UnpackedSize += item.Size;
        }
        Info.Entries = entries;
    }

    private string DecodeName(byte[] bytes, int index, int count, SC.EncodingType type) =>
        ArchiveText.Name(bytes, index, count, type == SC.EncodingType.Default && Info.Format != "ZIP" ? codePage : 0);

    // A corrupt central directory can otherwise appear to end early, leaving
    // the caller with a plausible, incomplete list of files. Compare against
    // the count stored independently in the end record (including ZIP64).
    private long ZipEntryCount()
    {
        using var reader = new BinaryReader(source, Encoding.UTF8, leaveOpen: true);
        int length = (int)Math.Min(65535 + 22 + 20, source.Length);
        long start = source.Length - length;
        source.Position = start;
        var tail = reader.ReadBytes(length);
        int i = ZipVolumes.FindEnd(tail, start);
        if (i >= 0)
        {
            if (i + 22 != tail.Length) commentPosition = start + i + 20;
            int count = BitConverter.ToUInt16(tail, i + 10);
            if (i < 20 || BitConverter.ToUInt32(tail, i - 20) != 0x07064b50)
                return ReadZipNames(reader, count, BitConverter.ToUInt32(tail, i + 16), start + i);
            long offset = BitConverter.ToInt64(tail, i - 12);
            if (offset < 0 || offset > start + i - 76) throw FormatError();
            source.Position = offset;
            if (reader.ReadUInt32() != 0x06064b50) throw FormatError();
            source.Position = offset + 32;
            long total = reader.ReadInt64();
            reader.ReadInt64();
            return ReadZipNames(reader, total, reader.ReadInt64(), offset);
        }
        throw FormatError();
    }

    private long ReadZipNames(BinaryReader reader, long total, long start, long end)
    {
        if (total < 0 || total > int.MaxValue || total > source.Length / 46) throw FormatError();
        // Some older ZIP64 writers record inconsistent offsets. Leave those
        // to the codec's compatibility logic and still verify the entry count.
        if (total == 0 || start < 0 || start > end - 46) return total;
        source.Position = start;
        if (reader.ReadUInt32() != 0x02014b50) return total;
        source.Position = start;
        for (int n = 0; n < total; ++n)
        {
            token.ThrowIfCancellationRequested();
            string? name = new ZipVolumes.Record(source).OverrideName(codePage);
            if (name != null) zipNames.Add(n, name);
        }
        return total;
    }

    private void OpenArchive(bool zip)
    {
        if (zip) Info.Format = "ZIP";
        long? expected = zip ? ZipEntryCount() : null;
        if (commentPosition is long end)
        {
            // Downstream readers search backwards for PK0506 without
            // checking the comment length. Exclude the optional comment
            // from their view after locating the true end record.
            var body = new ReadVolumes();
            body.Append(source, 0, end);
            body.Append(new MemoryStream(new byte[2]), 0, 2);
            source = body;
        }
        source.Position = 0;
        var options = new ReaderOptions
        {
            LeaveStreamOpen = true, Password = password,
            ArchiveEncoding = new SC.ArchiveEncoding
            {
                Default = ArchiveText.Korean, Password = Encoding.UTF8, CustomDecoder = DecodeName,
                Forced = zip ? ArchiveText.Korean : null
            }
        };
        // A password check on the first local ZIP header can cause automatic
        // format detection to reject a perfectly valid encrypted directory.
        archive = zip ? SharpCompress.Archives.Zip.ZipArchive.OpenArchive(source, options)
            : source is ReadVolumes { IsRarSet: true } volumes
                ? SharpCompress.Archives.Rar.RarArchive.OpenArchive(volumes.RarParts(), options)
                : ArchiveFactory.OpenArchive(source, options);
        Info.Format = archive.Type switch
        {
            SC.ArchiveType.SevenZip => "7Z",
            SC.ArchiveType.Zip => "ZIP",
            SC.ArchiveType.Rar => "RAR",
            SC.ArchiveType.Tar => "TAR",
            _ => throw FormatError()
        };
        var entries = new List<Entry>();
        var paths = new ReadPaths();
        foreach (var member in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            if (!member.IsComplete) throw FormatError();
            string name = paths.Add(zipNames.TryGetValue(entries.Count, out string decoded) ?
                decoded : member.Key ?? "", member.IsDirectory);
            uint attributes = Info.Format == "TAR" ? 0 : unchecked((uint)(member.Attrib ?? 0));
            if (IsLink(attributes) || !string.IsNullOrEmpty(member.LinkTarget) ||
                member is SC.Rar.RarEntry rar && (rar.IsRedir || (attributes & 0xf000) == 0xa000) ||
                member is SC.SevenZip.SevenZipEntry seven && ((seven.ExtendedAttrib ?? 0) & 0xf000) == 0xa000)
                throw new InvalidDataException($"링크나 특수 항목은 열 수 없습니다. {name}");
            long size = member.Size;
            long packed = member.CompressedSize;
            if (size < 0 || packed < 0 || size > long.MaxValue - Info.UnpackedSize)
                throw FormatError();
            entries.Add(new Entry
            {
                Index = members.Count, Path = name, IsDirectory = member.IsDirectory,
                Size = size, PackedSize = Info.Format == "7Z" ? null : packed,
                Modified = member.LastModifiedTime is { Year: > 1601 } stamp ? stamp.ToLocalTime() : null,
                Encrypted = member.IsEncrypted
            });
            members.Add(member);
            Info.UnpackedSize += size;
        }
        if (!archive.IsComplete || (expected.HasValue && expected.Value != entries.Count)) throw FormatError();
        Info.Entries = entries;
    }

    // Raw compressors expose exactly one file even if its bytes form a TAR.
    // This keeps preview, single-layer extraction and explicit TAR unwrapping
    // consistent and avoids relying on an untrusted gzip ISIZE for allocation.
    private void OpenStream()
    {
        var header = new byte[14];
        int length = source.Read(header, 0, header.Length);
        source.Position = 0;
        bool Match(params byte[] prefix)
        {
            if (length < prefix.Length) return false;
            for (int i = 0; i < prefix.Length; ++i) if (prefix[i] != header[i]) return false;
            return true;
        }
        string ext = Path.GetExtension(Info.FilePath).ToLowerInvariant();
        if (ext == ".pma")
        {
            blocks = new BlockArchive(source, Info, "PMA", token, codePage);
            return;
        }
        bool egg = Match(0x45, 0x47, 0x47, 0x41);
        bool arj = Match(0x60, 0xea), arc = ext == ".arc" && Match(0x1a);
        bool bh = Match(0x42, 0x48, 0x05, 0x07);
        if (egg || arj || arc || bh || Match(0x41, 0x4c, 0x5a, 1))
        {
            blocks = new BlockArchive(source, Info, egg ? "EGG" : arj ? "ARJ" : arc ? "ARC" : bh ? "BH" : "ALZ", token, codePage);
            return;
        }
        string? name = null;
        long size = -1;
        if (ext == ".aes" && Match(0x41, 0x45, 0x53))
        {
            if (length < 5 || header[3] > 2) throw new InvalidDataException("AES Crypt 버전 0~2를 열 수 있습니다.");
            Info.Format = "AES Crypt";
            singleStream = () => new SharpAESCrypt.SharpAESCrypt(password!, source, SharpAESCrypt.OperationMode.Decrypt);
        }
        else if (Match(0x1f, 0x8b, 8))
        {
            Info.Format = "GZIP";
            name = ReadGzipName();
            singleStream = () => new GZipInputStream(source) { IsStreamOwner = false };
        }
        else if (Match(0x42, 0x5a, 0x68))
        {
            Info.Format = "BZIP2";
            singleStream = () => Codec.BZip2.BZip2Stream.Create(source, Mode.Decompress, true, leaveOpen: true);
        }
        else if (Match(0xfd, 0x37, 0x7a, 0x58, 0x5a, 0))
        {
            Info.Format = "XZ";
            singleStream = () => new Codec.Xz.XZStream(source);
        }
        else if (Match(0x28, 0xb5, 0x2f, 0xfd))
        {
            Info.Format = "ZSTD";
            singleStream = () => new Codec.ZStandard.DecompressionStream(source);
        }
        else if (Match(0x4c, 0x5a, 0x49, 0x50))
        {
            Info.Format = "LZIP";
            singleStream = () => Codec.LZMA.LZipStream.Create(source, Mode.Decompress, leaveOpen: true);
        }
        else if (Match(0x1f, 0x9d))
        {
            Info.Format = "Z";
            singleStream = () => new Codec.Lzw.LzwStream(source);
        }
        else if (Match(4, 0x22, 0x4d, 0x18))
        {
            Info.Format = "LZ4";
            singleStream = () => K4os.Compression.LZ4.Streams.LZ4Stream.Decode(source, leaveOpen: true);
        }
        else if (ext is ".br" or ".tbr")
        {
            Info.Format = "BROTLI";
            singleStream = () => new BrotliSharpLib.BrotliStream(new BrotliInput(source), System.IO.Compression.CompressionMode.Decompress, true);
        }
        else if (length >= 13 && ext is ".lzma" or ".tlz")
        {
            Info.Format = "LZMA";
            size = BitConverter.ToInt64(header, 5);
            if (size < -1 || header[0] >= 225) throw FormatError();
            singleStream = () =>
            {
                source.Position = 13;
                return Codec.LZMA.LzmaStream.Create(header.Take(5).ToArray(), source,
                    source.Length - 13, size, leaveOpen: true);
            };
        }
        else
        {
            OpenArchive(Match(0x50, 0x4b, 3, 4) || Match(0x50, 0x4b, 5, 6));
            return;
        }
        if (string.IsNullOrEmpty(name)) name = ReadPaths.DefaultName(Info.FilePath);
        Info.UnpackedSize = Math.Max(size, 0);
        Info.Entries = new[]
        {
            new Entry
            {
                Path = new ReadPaths().Add(name!, false), SizeKnown = size >= 0,
                Size = Info.UnpackedSize, PackedSize = Info.PackedSize, Encrypted = Info.Format == "AES Crypt"
            }
        };
    }

    // BrotliSharpLib fills its input buffer in a loop. A short final
    // buffer is valid, but asking for a fresh buffer after physical EOF
    // means the decoder never received the final meta-block.
    private sealed class BrotliInput(Stream backing) : DecoderStream
    {
        public override int Read(byte[] buffer, int offset, int count)
        {
            int n = backing.Read(buffer, offset, count);
            if (n == 0 && count != 0 && offset == 0)
                throw new InvalidDataException("Brotli 파일이 끝까지 저장되지 않았습니다.");
            return n;
        }
    }

    private string? ReadGzipName()
    {
        try
        {
            source.Position = 3;
            int flags = source.ReadByte();
            if ((flags & 8) == 0) return null;
            source.Position = 10;
            if ((flags & 4) != 0) source.Seek(source.ReadByte() | (source.ReadByte() << 8), SeekOrigin.Current);
            var bytes = new byte[4096];
            for (int i = 0; i < bytes.Length; i++)
            {
                int next = source.ReadByte();
                if (next < 0) break;
                if (next == 0) return DecodeName(bytes, 0, i, SC.EncodingType.Default);
                bytes[i] = (byte)next;
            }
            throw FormatError();
        }
        finally { source.Position = 0; }
    }

    private Stream OpenMember(int index)
    {
        if (singleStream != null) return singleStream();
        var member = members[index];
        if (Info.Format == "ZIP" && member.IsEncrypted)
        {
            // SharpZipLib handles AES entries whose local size is supplied by
            // a data descriptor. Keep the order and names of the checked index.
            if (encryptedZip == null)
            {
                source.Position = 0;
                zipLegacyPassword = ArchiveText.LegacyPasswordEncoding(password!, useSystemDefault: true);
                encryptedZip = new ZipFile(source, true) { ZipCryptoEncoding = ArchiveText.Utf8, Password = password };
                if (encryptedZip.Count != members.Count) throw FormatError();
            }
            var entry = encryptedZip[index];
            if (entry.Size != member.Size || !entry.IsCrypted || entry.IsDirectory) throw FormatError();
            int method = (int)entry.CompressionMethod;
            if (entry.AESKeySize > 0 && method is 0 or 8 or 9 or 12 or 14 or 20 or 93 or 95 or 98 &&
                (method == 14 || entry.AESKeySize == 192 || zipLegacyPassword != null))
                return ZipVolumes.OpenAes(source, entry, password!, zipLegacyPassword, token);
            if (entry.CanDecompress)
            {
                try { return encryptedZip.GetInputStream(index); }
                catch (ZipException error) when (entry.AESKeySize == 0 && zipLegacyPassword != null &&
                    error.Message.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    token.ThrowIfCancellationRequested();
                    encryptedZip.ZipCryptoEncoding = encryptedZip.ZipCryptoEncoding.CodePage == 65001
                        ? zipLegacyPassword : ArchiveText.Utf8;
                    encryptedZip.Password = password;
                    return encryptedZip.GetInputStream(index);
                }
            }
        }
        return member.OpenEntryStream();
    }

    public void Run(int[]? indexes, bool test, Func<Entry, Stream?>? openStream, IProgress<JobProgress>? reporter)
    {
        token.ThrowIfCancellationRequested();
        if (blocks != null)
        {
            blocks.Run(indexes, test ? null : openStream, password, reporter);
            return;
        }
        if (independent != null)
        {
            try
            {
                independent.Extract(indexes, test ? null : index => openStream!(Info.Entries[index]),
                    reporter == null ? null : (percent, index) => reporter.Report(new JobProgress(percent,
                        (uint)index < Info.Entries.Count ? Info.Entries[index].Path : Path.GetFileName(Info.FilePath))),
                    token);
            }
            catch (Exception ex) when (IsCodecError(ex)) { throw DecodeError(ex, false); }
            token.ThrowIfCancellationRequested();
            return;
        }
        var selected = indexes == null ? null : new HashSet<int>(indexes);
        long total = indexes == null ? Info.UnpackedSize : indexes.Sum(i => Info.Entries[i].Size);
        long written = 0;
        int previous = -1;
        var buffer = new byte[65536];

        void Progress(Entry item)
        {
            int percent = !item.SizeKnown ? (int)(99.0 * source.Position / source.Length)
                : total == 0 ? 0 : (int)(99.0 * written / total);
            if (percent <= previous) return;
            previous = percent;
            reporter?.Report(new JobProgress(percent, item.Path));
            token.ThrowIfCancellationRequested();
        }

        void Extract(int index, IReader? reader = null)
        {
            token.ThrowIfCancellationRequested();
            var item = Info.Entries[index];
            bool include = selected == null || selected.Contains(index);
            if (include) Progress(item);
            if (item.Encrypted && string.IsNullOrEmpty(password))
                throw new PasswordRequiredException("암호가 필요한 압축 파일입니다.");
            using Stream? output = test || !include ? null : openStream!(item);
            if (item.IsDirectory) return;
            try
            {
                using Stream input = reader != null ? reader.OpenEntryStream() : OpenMember(index);
                try
                {
                    // Raw ZIP and 7z streams do not always validate member CRCs.
                    // AE-2 ZIP uses its own authentication code instead of a CRC.
                    uint expected = Info.Format is "ZIP" or "7Z" ? (uint)members[index].Crc : 0;
                    bool checkCrc = expected != 0 ||
                        (Info.Format == "ZIP" && (!item.Encrypted || encryptedZip![index].AESKeySize == 0));
                    uint crc = 0;
                    long count = 0;
                    for (;;)
                    {
                        token.ThrowIfCancellationRequested();
                        int n = input.Read(buffer, 0, buffer.Length);
                        if (n == 0) break;
                        if (item.SizeKnown && n > item.Size - count) throw FormatError();
                        count = checked(count + n);
                        if (checkCrc) crc = MoaEngine.Deflate.Crc32(crc, buffer, n);
                        output?.Write(buffer, 0, n);
                        if (include)
                        {
                            written = checked(written + n);
                            Progress(item);
                        }
                    }
                    if ((item.SizeKnown && count != item.Size) || (checkCrc && crc != expected))
                        throw DecodeError(null, item.Encrypted);
                }
                catch
                {
                    // EntryStream otherwise drains the rest of a solid member
                    // on Dispose, including after cancellation or a write error.
                    reader?.Cancel();
                    throw;
                }
            }
            catch (Exception ex) when (IsCodecError(ex)) { throw DecodeError(ex, item.Encrypted); }
        }

        if (archive?.IsSolid == true)
        {
            // Some readers emit directories first. Match by validated key and
            // decode preceding members to advance the shared history only once.
            var byName = new Dictionary<string, int>(members.Count, StringComparer.Ordinal);
            for (int i = 0; i < members.Count; ++i)
            {
                token.ThrowIfCancellationRequested();
                if (byName.ContainsKey(members[i].Key!)) throw FormatError();
                byName.Add(members[i].Key!, i);
            }
            int remaining = selected?.Count ?? members.Count;
            using var reader = archive.ExtractAllEntries();
            while (remaining != 0 && reader.MoveToNextEntry())
            {
                if (!byName.TryGetValue(reader.Entry.Key ?? "", out int index)) throw FormatError();
                byName.Remove(reader.Entry.Key!);
                Extract(index, reader);
                if (selected == null || selected.Contains(index)) remaining--;
            }
            if (remaining != 0) throw FormatError();
        }
        else
        {
            foreach (int index in indexes ?? Enumerable.Range(0, Info.Entries.Count))
                Extract(index);
        }
        token.ThrowIfCancellationRequested();
    }

    private static bool IsCodecError(Exception ex) => ex is SC.SharpCompressException or
        ICSharpCode.SharpZipLib.SharpZipBaseException or EndOfStreamException or
        System.Security.Cryptography.CryptographicException or DecoderFallbackException or OverflowException or
        NotSupportedException or IndexOutOfRangeException or ArgumentOutOfRangeException;

    private Exception DecodeError(Exception? ex, bool encrypted)
    {
        token.ThrowIfCancellationRequested();
        if (ex is NotSupportedException)
            return new InvalidDataException("이 파일의 압축 방식은 지원하지 않습니다.", ex);
        if (ex is ZipException && ex.Message.IndexOf("authentication code", StringComparison.OrdinalIgnoreCase) >= 0)
            return FormatError(ex);
        if (encrypted || ex is SC.CryptographicException or System.Security.Cryptography.CryptographicException ||
            ex?.Message.IndexOf("password", StringComparison.OrdinalIgnoreCase) >= 0)
            return new PasswordRequiredException("암호가 잘못되었거나 암호화된 파일이 손상되었습니다.", ex);
        return FormatError(ex);
    }

    private InvalidDataException FormatError(Exception? inner = null) => new(source is ReadVolumes
        ? "분할 압축 파일이 손상되었거나 일부가 없습니다. 모든 조각을 같은 폴더에 모아 주세요."
        : "지원하지 않는 형식이거나 압축 파일이 손상되었습니다.", inner);

    public void Dispose()
    {
        try { encryptedZip?.Close(); }
        finally
        {
            try { archive?.Dispose(); (independent as IDisposable)?.Dispose(); }
            finally { source.Dispose(); }
        }
    }
}
