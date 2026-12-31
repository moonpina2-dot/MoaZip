using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Linq;
using System.Threading;

namespace MoaEngine;

public static partial class SevenZipWriter
{
    // 7z header layout and number encoding: https://github.com/ip7z/7zip/blob/main/DOC/7zFormat.txt
    private static void WriteHeader(Stream output, long start, IReadOnlyList<SourceItem> items, Packed[] packed, CancellationToken token)
    {
        long headerStart = output.Position;
        int files = items.Count(item => item.Size != 0);
        var h = new Header(output, token);
        h.Byte(0x01); // Header
        if (files != 0)
        {
            h.Byte(0x04); // MainStreamsInfo
            h.Byte(0x06); // PackInfo
            h.Number(0);  // Packed data starts immediately after the 32-byte signature header.
            h.Number(files);
            h.Byte(0x09); // Size
            foreach (var stream in packed) if (stream.Size != 0) h.Number(stream.Size);
            h.Byte(0);

            h.Byte(0x07); // UnPackInfo
            h.Byte(0x0B); // Folder
            h.Number(files);
            h.Byte(0);    // Inline
            foreach (var stream in packed)
            {
                if (stream.Size == 0) continue;
                h.Number(1); // One coder with one input and one output
                if (stream.Deflated)
                {
                    h.Byte(3); h.Byte(4); h.Byte(1); h.Byte(8); // Deflate
                }
                else
                {
                    h.Byte(1); h.Byte(0); // Copy
                }
            }
            h.Byte(0x0C); // CodersUnPackSize
            foreach (var item in items) if (item.Size != 0) h.Number(item.Size);
            h.Byte(0x0A); // CRC of each uncompressed folder
            h.Byte(1);
            foreach (var stream in packed) if (stream.Size != 0) h.UInt32(stream.Crc);
            h.Byte(0);    // End UnPackInfo
            h.Byte(0x08); // SubStreamsInfo, one substream per folder
            h.Byte(0);
            h.Byte(0);    // End MainStreamsInfo
        }

        WriteFilesInfo(h, items);
        WriteSignature(output, start, headerStart, h.Flush());
    }

    internal static void WriteFilesInfo(Header h, IReadOnlyList<SourceItem> items)
    {
        int files = 0, zeroFiles = 0;
        long nameBytes = 1;
        foreach (var item in items)
        {
            if (item.Size != 0) files++;
            else if (!item.IsDirectory) zeroFiles++;
            nameBytes += 2L * (item.Name.Length + 1);
        }

        h.Byte(0x05); // FilesInfo
        h.Number(items.Count);
        if (files < items.Count)
        {
            h.Byte(0x0E); // EmptyStream: directories and empty files
            h.Number((items.Count + 7L) / 8);
            h.EmptyBits(items, false);
            if (zeroFiles != 0)
            {
                h.Byte(0x0F); // EmptyFile: distinguish empty files from directories
                h.Number((items.Count - files + 7L) / 8);
                h.EmptyBits(items, true);
            }
        }

        h.Byte(0x11); // Name
        h.Number(nameBytes);
        h.Byte(0);
        foreach (var item in items)
        {
            foreach (char ch in item.Name)
            {
                h.Byte(ch == '\\' ? (byte)'/' : (byte)ch);
                h.Byte((byte)(ch >> 8));
            }
            h.Byte(0); h.Byte(0);
        }
        h.Byte(0x14); // MTime, all defined and stored inline
        h.Number(2 + 8L * items.Count);
        h.Byte(1); h.Byte(0);
        foreach (var item in items)
        {
            long time = item.Modified.ToFileTimeUtc();
            h.UInt32((uint)time);
            h.UInt32((uint)(time >> 32));
        }
        h.Byte(0x15); // WinAttributes
        h.Number(2 + 4L * items.Count);
        h.Byte(1); h.Byte(0);
        foreach (var item in items) h.UInt32((uint)item.Attributes);
        h.Byte(0); // End FilesInfo
        h.Byte(0); // End Header
    }

    internal static void WriteSignature(Stream output, long start, long headerStart, uint nextCrc)
    {
        long end = output.Position;

        // The start-header CRC covers only offset, size and next-header CRC.
        using var prefix = new MemoryStream(20);
        using var startHeader = new BinaryWriter(prefix);
        startHeader.Write(headerStart - start - 32);
        startHeader.Write(end - headerStart);
        startHeader.Write(nextCrc);
        output.Position = start;
        using var writer = new BinaryWriter(output, Encoding.UTF8, true);
        writer.Write(Signature);
        writer.Write(Deflate.Crc32(0, prefix.GetBuffer(), 20));
        writer.Write(prefix.GetBuffer(), 0, 20);
        output.Position = end;
    }

    // Keep a small staging buffer and increment the CRC while writing. Long
    // paths and large file counts never require a second in-memory header.
    internal sealed class Header(Stream output, CancellationToken token)
    {
        private readonly byte[] buffer = new byte[65536];
        private int used, written;
        private uint crc;

        internal int Length => written + used;

        internal void Byte(byte value)
        {
            if (used == buffer.Length) Flush();
            buffer[used++] = value;
        }

        internal uint Flush()
        {
            token.ThrowIfCancellationRequested();
            // Packed sizes and coder IDs are only known after compression.
            // Check the exact encoded size before committing each header chunk.
            if (used > MaxHeader - written) throw new IOException(HeaderTooLarge);
            crc = Deflate.Crc32(crc, buffer, used);
            output.Write(buffer, 0, used);
            written += used;
            used = 0;
            return crc;
        }

        internal void UInt32(uint value)
        {
            Byte((byte)value); Byte((byte)(value >> 8));
            Byte((byte)(value >> 16)); Byte((byte)(value >> 24));
        }

        internal void Number(long value)
        {
            // Leading ones count the following little-endian low bytes.
            int count = 0, prefix = 0;
            while (count < 8 && value >= (1L << (7 * (count + 1))))
            {
                prefix |= 0x80 >> count;
                count++;
            }
            if (count < 8) prefix |= (byte)(value >> (8 * count));
            Byte((byte)prefix);
            for (int i = 0; i < count; i++) Byte((byte)(value >> (8 * i)));
        }

        internal void EmptyBits(IReadOnlyList<SourceItem> items, bool onlyEmpty)
        {
            int bits = 0, mask = 0x80;
            foreach (var item in items)
            {
                if (onlyEmpty && item.Size != 0) continue;
                if (onlyEmpty ? !item.IsDirectory : item.Size == 0) bits |= mask;
                mask >>= 1;
                if (mask == 0)
                {
                    Byte((byte)bits);
                    bits = 0;
                    mask = 0x80;
                }
            }
            if (mask != 0x80) Byte((byte)bits);
        }
    }
}
