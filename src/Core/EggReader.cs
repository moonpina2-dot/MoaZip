using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace MoaZip.Core;

internal sealed partial class BlockArchive
{
    internal const uint Egg = 0x41474745, Stop = 0x08e28222, Split = 0x24f5a262, Solid = 0x24e5a060,
        FileHeader = 0x0a8590e3, FileName = 0x0a8591ac, Windows = 0x2c86950b, Posix = 0x1ee922e5,
        Encrypt = 0x08d1470f, Comment = 0x04c63672, Dummy = 0x07463307, Data = 0x02b50c13;
    private const uint Alz = 0x015a4c41;
    private static InvalidDataException Invalid() => new("압축 파일의 구조나 데이터 크기가 올바르지 않습니다.");

    private static byte[] Read(BinaryReader reader, int size)
    {
        if (size < 0 || size > 131072) throw Invalid();
        byte[] bytes = reader.ReadBytes(size);
        if (bytes.Length != size) throw Invalid();
        return bytes;
    }

    private static void Skip(BinaryReader reader, long size)
    {
        var stream = reader.BaseStream;
        if (size < 0 || size > stream.Length - stream.Position) throw Invalid();
        stream.Position += size;
    }

    private static long Size(BinaryReader reader, out byte flags)
    {
        flags = reader.ReadByte();
        return (flags & 1) == 0 ? reader.ReadUInt16() : reader.ReadUInt32();
    }

    private static (uint Id, uint Previous, uint Next, bool Solid) Prefix(BinaryReader reader, CancellationToken token)
    {
        if (reader.ReadUInt32() != Egg) throw Invalid();
        if (reader.ReadUInt16() != 0x0100) throw new InvalidDataException("EGG 버전을 지원하지 않습니다.");
        uint id = reader.ReadUInt32(), prev = 0, next = 0;
        reader.ReadUInt32();
        bool solid = false, split = false;
        for (;;)
        {
            token.ThrowIfCancellationRequested();
            uint sig = reader.ReadUInt32();
            if (sig == Stop) return (id, prev, next, solid);
            long size = Size(reader, out _);
            if (sig == Split)
            {
                if (size != 8 || split || id == 0) throw Invalid();
                split = true;
                prev = reader.ReadUInt32();
                next = reader.ReadUInt32();
                continue;
            }
            if (sig == 0x08d144a8) throw new InvalidDataException("전체 헤더가 암호화된 EGG는 지원하지 않습니다.");
            if (sig == Solid) solid = true;
            Skip(reader, size);
        }
    }

    // Verify the link in both directions. A file from a different archive
    // renamed to the missing volume's name must never complete the chain.
    internal static Stream OpenVolumes(string path, bool egg, CancellationToken token)
    {
        string first = VolumeNames.First(path);
        string series = first;
        var seen = new HashSet<uint>();
        var volumes = new ReadVolumes();
        uint previous = 0, next = 0;
        long physical = 0;
        try
        {
            for (int part = 1; ; ++part)
            {
                token.ThrowIfCancellationRequested();
                if (part == 2 && egg) series = VolumeNames.EggContinuation(first, path);
                string name = part == 1 ? first : egg ? VolumeNames.EggVolume(series, part) : VolumeNames.AlzVolume(first, part);
                FileStream? file = ReadVolumes.OpenFile(name, part != 1 || !path.Equals(first, StringComparison.OrdinalIgnoreCase));
                try
                {
                    using var r = new BinaryReader(file, Encoding.UTF8, true);
                    long start = 0, end = file.Length;
                    physical = checked(physical + end);
                    bool more;
                    if (egg)
                    {
                        var header = Prefix(r, token);
                        if (header.Previous != previous || (part > 1 && header.Id != next) || !seen.Add(header.Id))
                            throw new InvalidDataException($"다른 EGG 압축 파일의 조각이거나 순서가 올바르지 않습니다. {Path.GetFileName(name)}");
                        previous = header.Id;
                        next = header.Next;
                        more = next != 0;
                        if (part > 1) start = file.Position;
                    }
                    else
                    {
                        if (end < 24 || r.ReadUInt32() != Alz) throw Invalid();
                        file.Position = end - 4;
                        more = r.ReadUInt32() == 0x035a4c43;
                        if (more)
                        {
                            end -= 16;
                            file.Position = end;
                            if (r.ReadUInt32() != 0x015a4c43) throw Invalid();
                        }
                        if (part > 1) start = 8;
                    }
                    if (!more && part == 1 && path.Equals(first, StringComparison.OrdinalIgnoreCase))
                    {
                        var single = file;
                        single.Position = 0;
                        file = null;
                        return single;
                    }
                    volumes.Append(file, start, end - start);
                    file = null;
                    if (!more)
                    {
                        if ((VolumeNames.EggPart(path) || VolumeNames.AlzPart(path)) &&
                            VolumeNames.Ordinal(path) + (egg ? 0 : 2) > part) throw Invalid();
                        volumes.OriginalSize = physical;
                        return volumes;
                    }
                    if (part >= (egg ? 99999 : 1000)) throw Invalid();
                }
                finally { file?.Dispose(); }
            }
        }
        catch (EndOfStreamException) { volumes.Dispose(); throw Invalid(); }
        catch { volumes.Dispose(); throw; }
    }

    private void ParseEgg(BinaryReader reader)
    {
        var header = Prefix(reader, token);
        if (header.Previous != 0 || (header.Next != 0 && source is not ReadVolumes)) throw Invalid();
        var ids = new Dictionary<uint, Entry>();
        Group? group = null;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            uint sig = reader.ReadUInt32();
            if (sig == Stop)
            {
                if (source.Position != source.Length) throw Invalid();
                break;
            }
            if (sig is Dummy or Comment or 0xffff0000)
            {
                Skip(reader, Size(reader, out _));
                continue;
            }
            if (sig == Data)
            {
                if (group == null) throw Invalid();
                var block = new Block
                {
                    Method = reader.ReadByte(), Hint = reader.ReadByte(),
                    Size = reader.ReadUInt32(), Packed = reader.ReadUInt32(), Crc = reader.ReadUInt32()
                };
                if (block.Method > 4 || reader.ReadUInt32() != Stop) throw Invalid();
                block.Start = source.Position;
                group.AddBlock(block);
                Skip(reader, block.Packed);
                continue;
            }
            if (sig != FileHeader) throw Invalid();
            if (!header.Solid || group == null) groups.Add(group = new Group());
            else if (group.Blocks.Count != 0) throw Invalid();
            uint id = reader.ReadUInt32();
            if (ids.ContainsKey(id)) throw Invalid();
            var item = new Entry { Size = reader.ReadInt64() };
            string? name = null;
            while ((sig = reader.ReadUInt32()) != Stop)
            {
                token.ThrowIfCancellationRequested();
                long size = Size(reader, out byte flags);
                if (sig == FileName)
                {
                    if ((flags & 4) != 0) throw new InvalidDataException("파일 이름이 암호화된 EGG는 지원하지 않습니다.");
                    if (name != null || size < 1 || size > 131072) throw Invalid();
                    int locale = (flags & 8) == 0 ? 0 : reader.ReadUInt16();
                    string parent = "";
                    if ((flags & 16) != 0)
                    {
                        if (!ids.TryGetValue(reader.ReadUInt32(), out Entry folder) || !folder.IsDirectory) throw Invalid();
                        parent = folder.Path + "\\";
                    }
                    byte[] data = Read(reader, (int)size);
                    name = parent + ArchiveText.Name(data, 0, data.Length, codePage == 0 ? locale : codePage);
                }
                else if (sig == Windows && size >= 9)
                {
                    long ticks = reader.ReadInt64();
                    if (ticks > 0 && ticks <= DateTime.MaxValue.ToFileTimeUtc()) item.Modified = DateTime.FromFileTime(ticks);
                    byte attr = reader.ReadByte();
                    if ((attr & 8) != 0) throw new InvalidDataException("EGG 안의 링크는 풀 수 없습니다.");
                    item.IsDirectory |= (attr & 128) != 0;
                    Skip(reader, size - 9);
                }
                else if (sig == Posix && size >= 20)
                {
                    uint type = reader.ReadUInt32() & 0xf000;
                    if (type is not (0 or 0x4000 or 0x8000)) throw new InvalidDataException("EGG 안의 링크나 특수 항목은 풀 수 없습니다.");
                    item.IsDirectory |= type == 0x4000;
                    Skip(reader, 8);
                    long seconds = reader.ReadInt64();
                    if (seconds is > -11644473600 and <= 253402300799)
                        item.Modified = DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
                    Skip(reader, size - 20);
                }
                else if (sig == Encrypt)
                {
                    if (group.Encryption != null || size < 1) throw Invalid();
                    int method = reader.ReadByte();
                    int required = method switch
                    {
                        0 => 17, 1 or 5 => 21, 2 or 6 => 29,
                        _ => throw new InvalidDataException("이 EGG의 암호화 방식을 지원하지 않습니다.")
                    };
                    if (size != required && size != required + 7) throw Invalid();
                    source.Position--;
                    group.Encryption = Read(reader, required);
                    item.Encrypted = true;
                }
                else Skip(reader, size);
            }
            if (name == null) throw Invalid();
            AddFile(group, item, name);
            ids.Add(id, item);
        }
    }
}
