using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using ICSharpCode.SharpZipLib.Zip.Compression;
using PackEntry = MoaEngine.SourceItem;

namespace MoaZip.Core;

public static partial class Archives
{
    internal static void WriteEggPrefix(Stream output, uint id, uint previous, bool split)
    {
        using var w = new BinaryWriter(output, Encoding.UTF8, true);
        w.Write(BlockArchive.Egg);
        w.Write((ushort)0x0100);
        w.Write(id);
        w.Write(0);
        if (split)
        {
            Field(w, BlockArchive.Split, 8);
            w.Write(previous);
            w.Write(0); // Patched only if another part is started.
        }
        w.Write(BlockArchive.Stop);
    }

    private static void Field(BinaryWriter writer, uint signature, int length)
    {
        writer.Write(signature);
        writer.Write((byte)(length > ushort.MaxValue ? 1 : 0));
        if (length > ushort.MaxValue) writer.Write(length);
        else writer.Write((ushort)length);
    }

    private static void PackEgg(Stream output, IReadOnlyList<PackEntry> entries, PackLevel level,
        PackInput source, CancellationToken token)
    {
        var parts = output as SpannedOutput;
        if (parts == null) WriteEggPrefix(output, BitConverter.ToUInt32(Guid.NewGuid().ToByteArray(), 0) | 1, 0, false);
        using var w = new BinaryWriter(output, Encoding.UTF8, true);
        int strength = level switch { PackLevel.Store => 0, PackLevel.Fast => 1, PackLevel.Normal => 5, PackLevel.Maximum => 9,
            _ => throw new ArgumentOutOfRangeException(nameof(level)) };
        int capacity = (int)Math.Min(8 << 20, source.Total);
        byte[] data = new byte[capacity], compressed = strength == 0 ? Array.Empty<byte>() : new byte[capacity];
        var deflater = new Deflater(strength, true);
        int used = 0;
        void FlushBlock()
        {
            token.ThrowIfCancellationRequested();
            if (used == 0) return;
            int packed = 0;
            if (strength > 0 && used > 8)
            {
                deflater.Reset();
                deflater.SetInput(data, 0, used);
                deflater.Finish();
                while (!deflater.IsFinished && packed < used)
                {
                    token.ThrowIfCancellationRequested();
                    int n = deflater.Deflate(compressed, packed, Math.Min(65536, used - packed));
                    if (n == 0 && !deflater.IsFinished) throw new IOException("EGG 압축에 실패했습니다.");
                    packed += n;
                }
            }
            bool store = packed == 0 || packed >= used;
            parts?.Reserve(22);
            w.Write(BlockArchive.Data);
            w.Write((byte)(store ? 0 : 1));
            w.Write((byte)(store ? 0 : strength));
            w.Write(used);
            w.Write(store ? used : packed);
            w.Write(MoaEngine.Deflate.Crc32(0, data, used));
            w.Write(BlockArchive.Stop);
            w.Write(store ? data : compressed, 0, store ? used : packed);
            used = 0;
        }
        void Accept(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int take = Math.Min(data.Length - used, count);
                Buffer.BlockCopy(buffer, offset, data, used, take);
                offset += take;
                used += take;
                count -= take;
                if (used == data.Length) FlushBlock();
            }
        }
        int id = 0;
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            byte[] name = ArchiveText.Utf8.GetBytes(item.Name.Replace('\\', '/'));
            parts?.Reserve(45 + name.Length);
            w.Write(BlockArchive.FileHeader);
            w.Write(id++);
            w.Write(item.Size);
            Field(w, BlockArchive.FileName, name.Length);
            w.Write(name);
            Field(w, BlockArchive.Windows, 9);
            w.Write(item.Modified.ToFileTimeUtc());
            w.Write((byte)(((int)item.Attributes & 7) | (item.IsDirectory ? 128 : 0)));
            w.Write(BlockArchive.Stop);
            source.Copy(item, Accept, false);
            FlushBlock();
        }
        parts?.Reserve(4);
        w.Write(BlockArchive.Stop);
    }
}
