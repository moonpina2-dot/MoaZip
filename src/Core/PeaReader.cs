using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using ICSharpCode.SharpZipLib.Zip.Compression;
using ICSharpCode.SharpZipLib.Zip.Compression.Streams;
using MoaEngine;

namespace MoaZip.Core;

internal sealed class PeaReader : IArchiveReader
{
    private static InvalidDataException Bad() => new("PEA 헤더, 조각 순서 또는 데이터 길이가 올바르지 않습니다.");
    private readonly ReadVolumes physical;
    private readonly ReadVolumes data = new();
    private readonly List<ArchiveItem> entries = new();
    private readonly List<(long Start, long Checksum)> ranges = new();
    private readonly int volumeCheck, streamCheck, objectCheck, blockSize;
    public IReadOnlyList<ArchiveItem> Entries => entries;

    internal static Stream OpenVolumes(string path, CancellationToken token)
    {
        var input = new ReadVolumes();
        try
        {
            string first = VolumeNames.First(path);
            input.AppendPart(first);
            if (!VolumeNames.PeaPart(first)) return input;
            for (int i = 2; ; ++i)
            {
                token.ThrowIfCancellationRequested();
                string next = VolumeNames.PeaVolume(first, i);
                if (!VolumeNames.Exists(next))
                {
                    if (i <= VolumeNames.Ordinal(path) || VolumeNames.Exists(VolumeNames.PeaVolume(first, i + 1)))
                        throw VolumeNames.Missing(next);
                    break;
                }
                input.AppendPart(next);
            }
            return input;
        }
        catch { input.Dispose(); throw; }
    }

    internal PeaReader(ReadVolumes source, int codePage, CancellationToken token)
    {
        physical = source;
        source.Position = 0;
        using var header = new BinaryReader(source, Encoding.UTF8, true);
        if (header.ReadByte() != 0xea || header.ReadByte() != 1) throw Bad();
        header.ReadByte();
        volumeCheck = header.ReadByte();
        int trailer = PeaChecksum.Size(volumeCheck);
        for (int i = 0; i < source.Count; ++i)
            data.Append(source, source.Start(i), source.DiskLength(i) - trailer, borrowed: true);
        using var reader = new BinaryReader(data, Encoding.UTF8, true);
        data.Position = 10;
        if (reader.ReadUInt16() != 0 || reader.ReadUInt32() != 0x00444f50) throw Bad();
        int method = reader.ReadByte();
        if (method > 3 || reader.ReadByte() != 0) throw Bad();
        streamCheck = reader.ReadByte();
        objectCheck = reader.ReadByte();
        int checksum = PeaChecksum.Size(objectCheck);
        int streamTrailer = PeaChecksum.Size(streamCheck);
        if (method != 0)
        {
            blockSize = reader.ReadInt32();
            if (blockSize <= 0 || blockSize > 64 << 20) throw Bad();
        }
        for (;;)
        {
            token.ThrowIfCancellationRequested();
            long start = data.Position;
            int n = reader.ReadUInt16();
            if (n == 0)
            {
                if (reader.ReadUInt32() != 0x00414f45 || data.Length - data.Position != streamTrailer) throw Bad();
                break;
            }
            byte[] bytes = reader.ReadBytes(n);
            if (bytes.Length != n) throw Bad();
            string path = ArchiveText.Name(bytes, 0, n, codePage).Replace('/', '\\');
            uint date = reader.ReadUInt32(), attrs = reader.ReadUInt32();
            bool dir = (attrs & 16) != 0;
            if ((attrs & (uint)FileAttributes.ReparsePoint) != 0) throw Bad();
            long size = dir ? 0 : reader.ReadInt64();
            if (size < 0) throw Bad();
            long payload = data.Position;
            Walk(reader, size, null, null, null, token);
            ranges.Add((start, data.Position));
            entries.Add(new ArchiveItem
            {
                Path = path, Size = size, IsDirectory = dir, PackedSize = data.Position - payload,
                Modified = Timestamp(date)
            });
            data.Position = checked(data.Position + checksum);
        }
        MakeRelative();
    }

    private static DateTime? Timestamp(uint date)
    {
        try
        {
            return new DateTime(1980 + (int)(date >> 25), (int)(date >> 21 & 15), (int)(date >> 16 & 31),
                (int)(date >> 11 & 31), (int)(date >> 5 & 63), (int)(date & 31) * 2);
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    // PeaZip normally stores fully qualified source paths. Drop only their
    // shared parent. Never pass a drive, share or absolute path to ReadStage.
    private void MakeRelative()
    {
        string? common = null;
        foreach (var entry in entries)
        {
            string path = entry.Path.TrimEnd('\\');
            if (path.Length > 2 && path[1] == ':' && path[2] == '\\' &&
                ((path[0] >= 'A' && path[0] <= 'Z') || (path[0] >= 'a' && path[0] <= 'z'))) path = path.Substring(2);
            bool absolute = path.StartsWith("\\", StringComparison.Ordinal);
            entry.Path = path = path.TrimStart('\\');
            if (path.Split('\\').Any(p => p is "" or "." or ".." || p.IndexOf('\0') >= 0 || p.IndexOf(':') >= 0))
                throw Bad();
            string prefix = absolute ? path.Substring(0, path.LastIndexOf('\\') + 1) : "";
            if (common == null) common = prefix;
            else
            {
                int i = 0, cut = 0;
                while (i < common.Length && i < prefix.Length && common[i] == prefix[i])
                    if (common[i++] == '\\') cut = i;
                common = common.Substring(0, cut);
            }
        }
        if (common != null && common.Length != 0)
            foreach (var entry in entries) entry.Path = entry.Path.Substring(common.Length);
    }

    private static void Copy(Stream input, long count, Stream? output, PeaChecksum check, byte[] buffer,
        CancellationToken token)
    {
        while (count > 0)
        {
            token.ThrowIfCancellationRequested();
            int n = input.Read(buffer, 0, (int)Math.Min(count, buffer.Length));
            if (n == 0) throw Bad();
            check.Add(buffer, n);
            output?.Write(buffer, 0, n);
            count -= n;
        }
    }

    // The compressed block length precedes the data. Only the final
    // trailing length represents decoded bytes. Stored blocks have equal sizes.
    private void Walk(BinaryReader reader, long remaining, PeaChecksum? check, Stream? output,
        byte[]? buffer, CancellationToken token)
    {
        if (remaining == 0) return;
        if (blockSize == 0)
        {
            if (remaining > data.Length - data.Position) throw Bad();
            if (check == null) data.Position += remaining;
            else Copy(data, remaining, output, check, buffer!, token);
            return;
        }
        int length = reader.ReadInt32();
        check?.Add(BitConverter.GetBytes(length), 4);
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            int raw = (int)Math.Min(blockSize, remaining);
            if (length <= 0 || length > raw || length > data.Length - data.Position) throw Bad();
            long end = data.Position + length;
            if (check != null)
            {
                if (length == raw) Copy(data, raw, output, check, buffer!, token);
                else
                {
                    using var slice = new ReadVolumes();
                    slice.Append(data, data.Position, length, borrowed: true);
                    var decoder = new Inflater(false);
                    using var unpack = new InflaterInputStream(slice, decoder, 65536);
                    Copy(unpack, raw, output, check, buffer!, token);
                    if (unpack.ReadByte() >= 0 || !decoder.IsFinished || decoder.TotalIn != length) throw Bad();
                }
            }
            data.Position = end;
            length = reader.ReadInt32();
            check?.Add(BitConverter.GetBytes(length), 4);
            remaining -= raw;
            if (remaining == 0 && length != raw) throw Bad();
        }
    }

    private static void Verify(ReadVolumes source, int method, long start, long length, byte[] buffer, CancellationToken token)
    {
        if (method == 0) return;
        int size = PeaChecksum.Size(method);
        using var check = new PeaChecksum(method);
        source.Position = start;
        Copy(source, length - size, null, check, buffer, token);
        using var reader = new BinaryReader(source, Encoding.UTF8, true);
        check.Verify(reader.ReadBytes(size));
    }

    public void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token)
    {
        var buffer = new byte[131072];
        for (int i = 0; i < physical.Count; ++i)
            Verify(physical, volumeCheck, physical.Start(i), physical.DiskLength(i), buffer, token);
        Verify(data, streamCheck, 0, data.Length, buffer, token);
        using var reader = new BinaryReader(data, Encoding.UTF8, true);
        foreach (int index in indexes ?? Enumerable.Range(0, entries.Count).ToArray())
        {
            token.ThrowIfCancellationRequested();
            var entry = entries[index];
            var range = ranges[index];
            progress?.Invoke((int)(99.0 * range.Start / data.Length), index);
            using var output = create?.Invoke(index);
            using var check = new PeaChecksum(objectCheck);
            data.Position = range.Start;
            Copy(data, range.Checksum - entry.PackedSize - range.Start, null, check, buffer, token);
            Walk(reader, entry.Size, check, output, buffer, token);
            if (data.Position != range.Checksum) throw Bad();
            check.Verify(reader.ReadBytes(PeaChecksum.Size(objectCheck)));
        }
    }
}
