using System;
using System.IO;
using System.Threading;
using Codec = SharpCompress.Compressors;

namespace MoaZip.Core;

internal sealed partial class BlockArchive
{
    // A BH header is followed by its variable name and comment, then raw
    // DEFLATE or stored data. There is no separate central directory.
    private void ParseBh(BinaryReader reader)
    {
        while (source.Position != source.Length)
        {
            token.ThrowIfCancellationRequested();
            byte[] h = Read(reader, 37);
            if (BitConverter.ToUInt32(h, 0) != 0x07054842 || h[6] != 37) throw Invalid();
            if ((h[9] & 1) != 0) throw new InvalidDataException("암호화된 BH 파일은 지원하지 않습니다.");
            int name = BitConverter.ToUInt16(h, 33), comment = BitConverter.ToUInt16(h, 35);
            if (name == 0 || 37 + name + comment != BitConverter.ToUInt16(h, 4)) throw Invalid();
            byte[] bytes = Read(reader, name);
            Skip(reader, comment);
            var block = new Block
            {
                Start = source.Position, Packed = BitConverter.ToUInt32(h, 15), Size = BitConverter.ToUInt32(h, 19),
                Crc = BitConverter.ToUInt32(h, 23),
                Method = h[10] switch
                {
                    0 => 0, 8 => 1, _ => throw new InvalidDataException("이 BH 파일의 압축 방식을 지원하지 않습니다.")
                }
            };
            ushort attrs = BitConverter.ToUInt16(h, 27);
            if ((attrs & (int)FileAttributes.ReparsePoint) != 0) throw Invalid();
            var entry = new Entry { Size = block.Size, IsDirectory = (attrs & 16) != 0 };
            var group = new Group();
            groups.Add(group);
            AddFile(group, entry, ArchiveText.Name(bytes, 0, name, codePage));
            group.AddBlock(block);
            Skip(reader, block.Packed);
        }
    }

    private static uint ArcCrc(uint crc, byte[] bytes, int offset, int count)
    {
        for (int i = 0; i < count; ++i)
        {
            crc ^= bytes[offset + i];
            for (int n = 0; n < 8; n++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xa001u : 0);
        }
        return crc;
    }

    private void ParseArc(BinaryReader reader)
    {
        for (;;)
        {
            token.ThrowIfCancellationRequested();
            if (reader.ReadByte() != 0x1a) throw Invalid();
            int method = reader.ReadByte();
            if (method == 0) { if (source.Position != source.Length) throw Invalid(); return; }
            byte[] bytes = Read(reader, 13);
            int length = Array.IndexOf(bytes, (byte)0);
            if (length < 0) length = bytes.Length;
            var block = new Block
            {
                Method = method switch
                {
                    1 or 2 => 0, 3 => 10, 4 => 11, 8 => 8, 9 => 9,
                    _ => throw new InvalidDataException($"ARC 압축 방식 {method}은 지원하지 않습니다.")
                },
                Arc = true, Packed = reader.ReadUInt32()
            };
            reader.ReadUInt32();
            block.Crc = reader.ReadUInt16();
            block.Size = method == 1 ? block.Packed : reader.ReadUInt32();
            block.Start = source.Position;
            Skip(reader, block.Packed);
            var group = new Group();
            groups.Add(group);
            AddFile(group, new Entry { Size = block.Size }, ArchiveText.Name(bytes, 0, length, codePage));
            group.AddBlock(block);
        }
    }

    private static byte[] ArjHeader(BinaryReader reader)
    {
        if (reader.ReadUInt16() != 0xea60) throw Invalid();
        int length = reader.ReadUInt16();
        if (length == 0) return Array.Empty<byte>();
        if (length < 30) throw Invalid();
        var header = Read(reader, length);
        if (MoaEngine.Deflate.Crc32(0, header, header.Length) != reader.ReadUInt32()) throw Invalid();
        while ((length = reader.ReadUInt16()) != 0)
        {
            var extra = Read(reader, length);
            if (MoaEngine.Deflate.Crc32(0, extra, length) != reader.ReadUInt32()) throw Invalid();
        }
        if ((header[4] & 1) != 0) throw new InvalidDataException("암호화된 ARJ는 지원하지 않습니다.");
        return header;
    }

    private void ParseArj(BinaryReader reader)
    {
        Group? continuation = null;
        bool more;
        do
        {
            var main = ArjHeader(reader);
            if (main.Length == 0 || main[6] != 2) throw Invalid();
            more = (main[4] & 4) != 0;
            for (;;)
            {
                token.ThrowIfCancellationRequested();
                var h = ArjHeader(reader);
                if (h.Length == 0) break;
                if (h[0] < 30 || h[0] >= h.Length || h[6] is not (0 or 1 or 3)) throw Invalid();
                int end = Array.IndexOf(h, (byte)0, h[0]);
                if (end <= h[0]) throw Invalid();
                string name = ArchiveText.Name(h, h[0], end - h[0], codePage).Replace('/', '\\');
                var block = new Block
                {
                    Method = h[5] switch
                    {
                        0 => 0, 1 or 2 or 3 => 6, 4 => 7,
                        _ => throw new InvalidDataException("이 ARJ 압축 방식은 지원하지 않습니다.")
                    },
                    Packed = BitConverter.ToUInt32(h, 12), Size = BitConverter.ToUInt32(h, 16),
                    Crc = BitConverter.ToUInt32(h, 20), Start = source.Position
                };
                Skip(reader, block.Packed);
                if (((h[4] & 8) != 0) != (continuation != null)) throw Invalid();
                var group = continuation ?? new Group();
                if (continuation == null)
                {
                    groups.Add(group);
                    AddFile(group, new Entry { IsDirectory = h[6] == 3, Size = block.Size }, name);
                }
                else
                {
                    if (h[0] < 34 || group.Files[0].Path != name || group.Files[0].IsDirectory ||
                        BitConverter.ToUInt32(h, 30) != group.FileSize) throw Invalid();
                    group.Files[0].Size += block.Size;
                    group.FileSize += block.Size;
                }
                group.AddBlock(block);
                continuation = (h[4] & 4) != 0 ? group : null;
            }
        } while (more);
        if (continuation != null || source.Position != source.Length) throw Invalid();
    }

    private static Stream OpenLegacy(Block block, Stream payload, CancellationToken token)
    {
        int size = checked((int)block.Size), packed = checked((int)block.Packed);
        switch (block.Method)
        {
            case 6:
                // LhaStream fills the entire supplied array and cannot resume
                // a Huffman table across arbitrary small Read boundaries.
                if (size > (64 << 20)) throw new InvalidDataException("ARJ 압축 블록이 64 MiB를 초과합니다.");
                using (var lha = new Codec.Arj.LhaStream<Codec.Arj.Lh7DecoderCfg>(payload, size))
                {
                    var bytes = new byte[size];
                    if (lha.Read(bytes, 0, size) != size) throw Invalid();
                    token.ThrowIfCancellationRequested();
                    return new MemoryStream(bytes, false);
                }
            case 7: return new Codec.Arj.LHDecoderStream(payload, size);
            case 8:
            case 9:
                // ARC 8 and 9 use UNIX compress bit packing. Restore the
                // framing and stream the dictionary instead of expanding
                // unchecked LZW strings into an unbounded temporary list.
                bool rle = block.Method == 8;
                if (rle && payload.ReadByte() != 12) throw Invalid();
                var encoded = new ReadVolumes();
                encoded.Append(new MemoryStream(new byte[] { 0x1f, 0x9d, rle ? (byte)0x8c : (byte)0x8d }), 0, 3);
                encoded.Append(payload, payload.Position, packed - payload.Position);
                var codes = new Codec.Lzw.LzwStream(encoded);
                return rle ? new ArcRuns(codes) : codes;
            case 10: return new ArcRuns(payload);
            case 11: return Codec.Squeezed.SqueezeStream.Create(payload, packed);
            default: throw new InvalidDataException("이 파일의 압축 방식을 지원하지 않습니다.");
        }
    }

    private sealed class ArcRuns(Stream source) : DecoderStream
    {
        private readonly byte[] buffer = new byte[32768];
        private int index, length, copies, last = -1;

        private int Next()
        {
            if (index == length)
            {
                index = 0;
                length = source.Read(buffer, 0, buffer.Length);
                if (length == 0) return -1;
            }
            return buffer[index++];
        }

        public override int Read(byte[] bytes, int offset, int count)
        {
            int written = 0;
            while (written < count)
            {
                if (copies > 0) { bytes[offset + written++] = (byte)last; --copies; continue; }
                int c = Next();
                if (c < 0) break;
                if (c == 0x90)
                {
                    int n = Next();
                    if (n < 0 || (n > 0 && last < 0)) throw Invalid();
                    if (n > 0) { copies = n - 1; continue; }
                }
                last = c;
                bytes[offset + written++] = (byte)c;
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
