using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using MoaEngine;

namespace MoaZip.Core;

// ACE stores a file header on every disk containing a piece of a file. Only
// the last copy has the final data CRC. The bit stream spans these pieces.
internal sealed class AceArchive : IArchiveReader
{
    private readonly Stream source;
    private readonly List<ArchiveItem> entries = new();
    private readonly List<Member> members = new();
    public IReadOnlyList<ArchiveItem> Entries => entries;
    private bool solid;

    private sealed class Member
    {
        internal readonly List<(long Start, long Size)> Ranges = new();
        internal uint Crc;
        internal byte Method;
        internal bool Encrypted;
    }

    internal static InvalidDataException Invalid() =>
        new("ACE 파일의 헤더, 분할 순서 또는 압축 데이터가 올바르지 않습니다.");

    internal static IArchiveReader? TryOpen(Stream source, string path, int codePage, CancellationToken token)
    {
        source.Position = 0;
        if (source.Length < 14) return null;
        using var reader = new BinaryReader(source, Encoding.ASCII, true);
        source.Position = 7;
        bool ace = Encoding.ASCII.GetString(reader.ReadBytes(7)) == "**ACE**";
        source.Position = 0;
        if (!ace) return null;
        return new AceArchive(reader, path, codePage, token);
    }

    private static byte[] Header(BinaryReader reader)
    {
        ushort crc = reader.ReadUInt16();
        int size = reader.ReadUInt16();
        if (size < 3 || size > reader.BaseStream.Length - reader.BaseStream.Position) throw Invalid();
        byte[] data = reader.ReadBytes(size);
        if (data.Length != size || (ushort)~Deflate.Crc32(0, data, size) != crc) throw Invalid();
        return data;
    }

    private AceArchive(BinaryReader reader, string path, int codePage, CancellationToken token)
    {
        source = reader.BaseStream;
        bool continued = false;
        string first = VolumeNames.First(path);
        int requested = VolumeNames.AcePart(path) ? VolumeNames.Ordinal(path) + 1 : 0;
        for (int disk = 0; ; ++disk)
        {
            token.ThrowIfCancellationRequested();
            var head = Header(reader);
            if (head.Length < 26 || head[0] != 0 || head[13] != disk ||
                Encoding.ASCII.GetString(head, 3, 7) != "**ACE**") throw Invalid();
            int main = BitConverter.ToUInt16(head, 1);
            bool split = (main & 0x800) != 0;
            if (disk == 0) solid = (main & 0x8000) != 0;
            else if (!split || solid != ((main & 0x8000) != 0)) throw Invalid();
            bool firstHeader = true;
            while (source.Position < source.Length)
            {
                token.ThrowIfCancellationRequested();
                var h = Header(reader);
                int flags = BitConverter.ToUInt16(h, 1);
                bool wide = (flags & 4) != 0;
                long packed = (flags & 1) == 0 ? 0 : wide ? BitConverter.ToInt64(h, 3) : BitConverter.ToUInt32(h, 3);
                if (packed < 0 || packed > source.Length - source.Position) throw Invalid();
                if (h[0] is 1 or 3)
                {
                    if (wide != (h[0] == 3) || (flags & 1) == 0 || continued != ((flags & 0x1000) != 0) ||
                        continued && !firstHeader) throw Invalid();
                    int field = wide ? 19 : 11;
                    if (h.Length < field + 20) throw Invalid();
                    long size = wide ? BitConverter.ToInt64(h, 11) : BitConverter.ToUInt32(h, 7);
                    uint date = BitConverter.ToUInt32(h, field), attrs = BitConverter.ToUInt32(h, field + 4);
                    byte method = h[field + 12];
                    int length = BitConverter.ToUInt16(h, field + 18);
                    if (length == 0 || field + 20 + length > h.Length || size < 0 || (attrs & 16) != 0 && size != 0)
                        throw Invalid();
                    string name = ArchiveText.Name(h, field + 20, length, codePage);
                    bool encrypted = (flags & 0x4000) != 0;
                    if (!continued)
                    {
                        var item = new ArchiveItem { Path = name, Size = size, Attributes = attrs, IsDirectory = (attrs & 16) != 0 };
                        try
                        {
                            if (date != 0) item.Modified = new DateTime(1980 + (int)(date >> 25), (int)(date >> 21 & 15),
                                (int)(date >> 16 & 31), (int)(date >> 11 & 31), (int)(date >> 5 & 63), (int)(date & 31) * 2);
                        }
                        catch (ArgumentOutOfRangeException) { }
                        entries.Add(item);
                        members.Add(new Member { Method = method, Encrypted = encrypted });
                    }
                    var entry = entries[entries.Count - 1];
                    var file = members[members.Count - 1];
                    if (name != entry.Path || entry.Size != size || method != file.Method ||
                        encrypted != file.Encrypted || attrs != entry.Attributes) throw Invalid();
                    file.Crc = BitConverter.ToUInt32(h, field + 8);
                    if (packed > 0) file.Ranges.Add((source.Position, packed));
                    entry.PackedSize = checked(entry.PackedSize + packed);
                    continued = (flags & 0x2000) != 0;
                    if (continued && !split) throw Invalid();
                    if (!continued && !encrypted && (method == 0 && size != entry.PackedSize ||
                        size > 0 && entry.PackedSize == 0)) throw Invalid();
                    firstHeader = false;
                }
                else if (h[0] is not (2 or 4 or 5)) throw Invalid();
                source.Position += packed;
            }
            if (continued && firstHeader) throw Invalid();
            if (!split)
            {
                if (requested > disk) throw Invalid();
                break;
            }
            string next = VolumeNames.AceVolume(first, disk + 1);
            if (!continued && requested <= disk && !VolumeNames.Exists(next)) break;
            if (disk == 255 || source is not ReadVolumes parts ||
                !first.EndsWith(".ace", StringComparison.OrdinalIgnoreCase)) throw Invalid();
            parts.AppendPart(next);
        }
    }

    public void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token)
    {
        var wanted = indexes == null ? null : new HashSet<int>(indexes);
        int end = wanted == null ? entries.Count : 0;
        if (indexes != null) foreach (int i in indexes) end = Math.Max(end, i + 1);
        var decoder = new AceDecoder(token);
        long total = 0, done = 0;
        for (int i = 0; i < end; ++i)
            if (solid || wanted == null || wanted.Contains(i)) total = checked(total + entries[i].Size);
        int previous = -1;
        for (int i = 0; i < end; ++i)
        {
            token.ThrowIfCancellationRequested();
            bool include = wanted == null || wanted.Contains(i);
            if (!solid && !include) continue;
            var item = entries[i];
            var member = members[i];
            if (member.Encrypted) throw new InvalidDataException("암호화된 ACE 파일은 지원하지 않습니다.");
            using var input = new ReadVolumes();
            foreach (var range in member.Ranges) input.Append(source, range.Start, range.Size, true);
            using var output = include ? create?.Invoke(i) : null;
            decoder.Expand(input, item.Size, member.Method, solid, member.Crc, output, n =>
            {
                done += n;
                int percent = total == 0 ? 0 : (int)(99.0 * done / total);
                if (percent > previous) progress?.Invoke(previous = percent, i);
            });
        }
    }
}
