using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ICSharpCode.SharpZipLib.Zip.Compression;
using ICSharpCode.SharpZipLib.Zip.Compression.Streams;
using Codec = SharpCompress.Compressors;

namespace MoaZip.Core;

// EGG and ALZ have no reliable central index. Scan the headers, validate the
// complete namespace, then decode the requested members directly into ReadStage.
internal sealed partial class BlockArchive
{
    private sealed class Block
    {
        internal long Start, Size, Packed;
        internal byte Method, Hint;
        internal uint Crc;
        internal bool Arc;
    }

    private sealed class Group
    {
        internal readonly List<Entry> Files = new();
        internal readonly List<Block> Blocks = new();
        internal byte[]? Encryption;
        internal long FileSize, BlockSize, Packed;

        internal void AddBlock(Block block)
        {
            if (block.Size < 0 || block.Packed < 0 || block.Size > FileSize - BlockSize ||
                (block.Method == 0 && block.Size != block.Packed)) throw Invalid();
            Blocks.Add(block);
            BlockSize += block.Size;
            Packed = checked(Packed + block.Packed);
        }
    }

    private readonly Stream source;
    private readonly int codePage;
    private readonly CancellationToken token;
    private readonly List<Group> groups = new();
    private readonly List<Entry> files = new();
    private readonly ReadPaths paths = new();

    internal BlockArchive(Stream source, ArchiveInfo info, string format, CancellationToken token, int codePage)
    {
        this.source = source;
        this.codePage = codePage;
        this.token = token;
        using var reader = new BinaryReader(source, Encoding.UTF8, true);
        info.Format = format;
        switch (format)
        {
            case "EGG": ParseEgg(reader); break;
            case "ALZ": ParseAlz(reader); break;
            case "ARJ": ParseArj(reader); break;
            case "ARC": ParseArc(reader); break;
            case "BH": ParseBh(reader); break;
            case "PMA": ParsePma(reader); break;
            default: throw Invalid();
        }
        foreach (var group in groups)
        {
            if (group.BlockSize != group.FileSize) throw Invalid();
            if (group.Files.Count == 1) group.Files[0].PackedSize = group.Packed;
            if (group.Encryption != null) foreach (var entry in group.Files) entry.Encrypted = true;
        }
        info.Entries = files;
        info.UnpackedSize = files.Sum(e => e.Size);
    }

    private void AddFile(Group group, Entry entry, string name)
    {
        if (entry.Size < 0 || (entry.IsDirectory && entry.Size != 0)) throw Invalid();
        entry.Index = files.Count;
        entry.Path = paths.Add(name, entry.IsDirectory);
        files.Add(entry);
        group.Files.Add(entry);
        group.FileSize = checked(group.FileSize + entry.Size);
    }

    internal void Run(int[]? indexes, Func<Entry, Stream?>? create, string? password, IProgress<JobProgress>? reporter)
    {
        var selected = indexes == null ? null : new HashSet<int>(indexes);
        bool Include(Entry item) => selected == null || selected.Contains(item.Index);
        long total = files.Where(Include).Sum(e => e.Size), done = 0;
        int reported = -1;
        var buffer = new byte[131072];
        foreach (var group in groups)
        {
            token.ThrowIfCancellationRequested();
            if (!group.Files.Any(Include)) continue;
            bool encrypted = group.Encryption != null;
            if (encrypted && string.IsNullOrEmpty(password))
                throw new PasswordRequiredException("암호가 필요한 압축 파일입니다.");
            try
            {
                using var authenticated = Authenticate(group, password);
                using var blocks = Decode(group, password, authenticated);
                foreach (var entry in group.Files)
                {
                    token.ThrowIfCancellationRequested();
                    bool include = Include(entry);
                    using var output = include ? create?.Invoke(entry) : null;
                    long left = entry.Size;
                    while (left != 0)
                    {
                        token.ThrowIfCancellationRequested();
                        int n = blocks.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                        if (n == 0) throw Invalid();
                        left -= n;
                        if (!include) continue;
                        output?.Write(buffer, 0, n);
                        done += n;
                        int percent = (int)(99.0 * done / total);
                        if (percent > reported) reporter?.Report(new JobProgress(reported = percent, entry.Path));
                    }
                }
                blocks.Finish(buffer);
            }
            catch (Exception e) when (e is not (OperationCanceledException or OutOfMemoryException) &&
                (e is InvalidDataException or EndOfStreamException or ArgumentException or IndexOutOfRangeException or
                 ICSharpCode.SharpZipLib.SharpZipBaseException or SharpCompress.Common.SharpCompressException ||
                 e.GetType().Assembly == typeof(EggDotNet.EggArchive).Assembly))
            {
                if (encrypted) throw new PasswordRequiredException("암호가 잘못되었거나 암호화된 파일이 손상되었습니다.", e);
                if (e is InvalidDataException) throw;
                throw new InvalidDataException("압축 데이터를 확인할 수 없습니다. 파일 손상 여부를 확인해 주세요.", e);
            }
        }
        token.ThrowIfCancellationRequested();
    }

    // File and CRC boundaries are independent. A solid block can contain
    // many files, while a large file may span multiple data blocks.
    private sealed class Decoded(Group group, Func<int, Stream> open, bool continuous) : IDisposable
    {
        private int block;
        private long position;
        private uint crc;
        private Stream? input;

        internal int Read(byte[] buffer, int offset, int count)
        {
            while (block < group.Blocks.Count)
            {
                var part = group.Blocks[block];
                if (part.Size != 0 || part.Packed != 0) input ??= open(block);
                if (position < part.Size)
                {
                    int n = input!.Read(buffer, offset, (int)Math.Min(part.Size - position, count));
                    if (n == 0) throw Invalid();
                    crc = part.Arc ? ArcCrc(crc, buffer, offset, n) : MoaEngine.Deflate.Crc32(crc, buffer, offset, n);
                    position += n;
                    return n;
                }
                if (crc != part.Crc) throw new InvalidDataException("압축 데이터의 무결성 검사에 실패했습니다. (CRC)");
                ++block;
                if (!continuous || block == group.Blocks.Count)
                {
                    if (input != null && input.Read(buffer, 0, 1) != 0) throw Invalid();
                    input?.Dispose();
                    input = null;
                }
                position = 0;
                crc = 0;
            }
            return 0;
        }

        internal void Finish(byte[] buffer) { if (Read(buffer, 0, 1) != 0) throw Invalid(); }
        public void Dispose() => input?.Dispose();
    }

    private ArchiveCipher? Authenticate(Group group, string? password)
    {
        if (group.Encryption == null || group.Encryption[0] == 0) return null;
        var data = new ReadVolumes();
        foreach (var part in group.Blocks)
            if (part.Packed != 0) data.Append(source, part.Start, part.Packed, borrowed: true);
        int method = group.Encryption[0];
        var metadata = new byte[group.Encryption.Length - 1];
        Buffer.BlockCopy(group.Encryption, 1, metadata, 0, metadata.Length);
        return ArchiveCipher.Open(data, metadata, method is 1 or 5 ? 8 : 16, method is 5 or 6,
            password!, token, ArchiveText.LegacyPasswordEncoding(password!));
    }

    private Decoded Decode(Group group, string? password, ArchiveCipher? authenticated)
    {
        long packedOffset = 0;
        bool continuous = group.Files.Count > 1 && group.Blocks.Count > 1 && group.Blocks[0].Method != 2;
        return new Decoded(group, Open, continuous);

        Stream Open(int index)
        {
            var block = group.Blocks[index];
            var payload = new ReadVolumes();
            if (authenticated != null)
            {
                long count = continuous ? authenticated.Length : block.Packed;
                if (count != 0) payload.Append(authenticated, packedOffset, count, borrowed: true);
                packedOffset += count;
            }
            else if (continuous)
            {
                foreach (var part in group.Blocks)
                {
                    if (part.Method != block.Method) throw Invalid();
                    if (part.Packed != 0) payload.Append(source, part.Start, part.Packed, borrowed: true);
                }
            }
            else if (block.Packed != 0) payload.Append(source, block.Start, block.Packed, borrowed: true);
            long size = continuous ? group.FileSize : block.Size;
            if (block.Method == 5)
            {
                // The old ALZ BZip2 variant has its own block framing. For
                // encrypted input, let the ZIP 2.0 reader supply stored bytes.
                Stream compressed = group.Encryption == null ? payload :
                    EggCodec.Open(payload, new Block(), block.Packed, group.Encryption, password);
                return new AlzBzip(compressed, token);
            }
            if (authenticated == null && group.Encryption != null)
                return EggCodec.Open(payload, block, size, group.Encryption, password);
            switch (block.Method)
            {
                case 0: return payload;
                case 1: return new InflaterInputStream(payload, new Inflater(true), 65536);
                case 2: return Codec.BZip2.BZip2Stream.Create(payload, Codec.CompressionMode.Decompress, true);
                case 3: return new AzoStream(payload, size, token);
                case 12: return new PmaStream(payload, size, block.Hint, token);
                case 4:
                    using (var reader = new BinaryReader(payload, Encoding.UTF8, true))
                    {
                        reader.ReadUInt32();
                        byte[] properties = Read(reader, 5);
                        if (properties[0] >= 225 || BitConverter.ToUInt32(properties, 1) > (512U << 20)) throw Invalid();
                        return Codec.LZMA.LzmaStream.Create(properties, payload, payload.Length - 9, size);
                    }
                default: return OpenLegacy(block, payload, token);
            }
        }
    }

    // Feed the specialized decoder a single validated block. The synthetic
    // member has no untrusted path, no file-system callbacks and no solid cache.
    private sealed class EggCodec : DecoderStream
    {
        private readonly EggDotNet.EggArchive archive;
        private readonly Stream input;
        private EggCodec(EggDotNet.EggArchive archive, Stream input) { this.archive = archive; this.input = input; }

        internal static Stream Open(ReadVolumes payload, Block block, long size, byte[]? encryption, string? password)
        {
            if (size > uint.MaxValue || payload.Length > uint.MaxValue || block.Method > 4) throw Invalid();
            var header = new MemoryStream();
            using (var w = new BinaryWriter(header, Encoding.UTF8, true))
            {
                w.Write(Egg); w.Write((ushort)256); w.Write(1); w.Write(0); w.Write(Stop);
                w.Write(FileHeader); w.Write(0); w.Write(size);
                w.Write(FileName); w.Write((byte)0); w.Write((ushort)1); w.Write((byte)'f');
                if (encryption != null)
                {
                    w.Write(Encrypt); w.Write((byte)0); w.Write((ushort)encryption.Length); w.Write(encryption);
                }
                w.Write(Stop);
                w.Write(Data); w.Write(block.Method); w.Write(block.Hint);
                w.Write((uint)size); w.Write((uint)payload.Length); w.Write(block.Crc); w.Write(Stop);
            }
            var view = new ReadVolumes();
            view.Append(header, 0, header.Length);
            if (payload.Length != 0) view.Append(payload, 0, payload.Length);
            view.Append(new MemoryStream(BitConverter.GetBytes(Stop)), 0, 4);
            // EggDotNet's ZIP 2.0 reader consumes the low byte of each
            // character. Map each password byte to one character for both
            // ZIP 2.0 EGG and ALZ. Its callback is per encrypted stream.
            bool local = false;
            var korean = password == null ? null : ArchiveText.LegacyPasswordEncoding(password);
            var archive = new EggDotNet.EggArchive(view, true, null, (_, options) =>
            {
                var encoding = local && korean != null ? korean : ArchiveText.Utf8;
                byte[] encoded = encoding.GetBytes(password ?? "");
                try
                {
                    options.Password = Encoding.GetEncoding(28591).GetString(encoded);
                    options.Retry = !local && korean != null;
                    local = true;
                }
                finally { Array.Clear(encoded, 0, encoded.Length); }
            });
            try { return new EggCodec(archive, archive.Entries[0].Open()); }
            catch { archive.Dispose(); throw; }
        }

        public override int Read(byte[] buffer, int offset, int count) => input.Read(buffer, offset, count);
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                try { input.Dispose(); }
                finally { archive.Dispose(); }
            }
            base.Dispose(disposing);
        }
    }
}
