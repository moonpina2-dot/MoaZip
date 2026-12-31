using System;
using System.IO;

namespace MoaZip.Core;

internal sealed partial class BlockArchive
{
    private static long Variable(BinaryReader r, int width) => width switch
    {
        1 => r.ReadByte(), 2 => r.ReadUInt16(), 4 => r.ReadUInt32(), 8 => r.ReadInt64(),
        _ => throw Invalid()
    };

    private void ParseAlz(BinaryReader r)
    {
        if (r.ReadUInt32() != Alz) throw Invalid();
        r.ReadUInt32();
        for (;;)
        {
            token.ThrowIfCancellationRequested();
            uint sig = r.ReadUInt32();
            if (sig is 0x015a4c43 or 0x015a4c45)
            {
                if (source.Length - source.Position < 12) throw Invalid();
                source.Position = source.Length - 16;
                if (r.ReadUInt32() != 0x015a4c43) throw Invalid();
                source.Position = source.Length - 4;
                if (r.ReadUInt32() != 0x025a4c43) throw Invalid();
                return;
            }
            if (sig != 0x015a4c42) throw Invalid();
            int nameLength = r.ReadUInt16();
            var item = new Entry { IsDirectory = (r.ReadByte() & 16) != 0 };
            uint date = r.ReadUInt32();
            try
            {
                if (date != 0) item.Modified = new DateTime(1980 + (int)(date >> 25), (int)(date >> 21 & 15),
                    (int)(date >> 16 & 31), (int)(date >> 11 & 31), (int)(date >> 5 & 63), (int)(date & 31) * 2);
            }
            catch (ArgumentOutOfRangeException) { }
            byte flags = r.ReadByte();
            int width = flags >> 4;
            r.ReadByte();
            var group = new Group();
            groups.Add(group);
            var block = new Block();
            if (width != 0)
            {
                block.Method = r.ReadByte() switch
                {
                    0 => 0, 2 => 1, 1 => 5,
                    _ => throw new InvalidDataException("이 ALZ의 압축 방식을 지원하지 않습니다.")
                };
                r.ReadByte();
                block.Crc = r.ReadUInt32();
                block.Packed = Variable(r, width);
                item.Size = block.Size = Variable(r, width);
            }
            byte[] bytes = Read(r, nameLength);
            if ((flags & 1) != 0)
            {
                item.Encrypted = true;
                group.Encryption = new byte[17];
                Buffer.BlockCopy(Read(r, 12), 0, group.Encryption, 1, 12);
                Buffer.BlockCopy(BitConverter.GetBytes((flags & 8) != 0 ? date << 16 : block.Crc),
                    0, group.Encryption, 13, 4);
            }
            AddFile(group, item, ArchiveText.Name(bytes, 0, nameLength, codePage));
            if (width != 0)
            {
                block.Start = source.Position;
                group.AddBlock(block);
                Skip(r, block.Packed);
            }
        }
    }
}
