using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using MoaEngine;

namespace MoaZip.Core;

// Read the CHM directory and the MSCompressed section without invoking the
// HTML Help viewer. Keep native callbacks synchronous and catch all exceptions
// at the boundary, including cancellation and output failures.
internal sealed class ChmArchive : IArchiveReader
{
    private delegate int ReadAt(long position, IntPtr data, int size);
    private delegate int Emit(IntPtr data, int size);
    private delegate int Visit(int index, IntPtr name, int length, long size);
    private delegate int Decode(long size, ReadAt read, Emit write, Visit visit);
    private static readonly Decode? Run = Accelerated.Lookup<Decode>("MoaChm");
    private readonly Stream source;
    private readonly int codePage;
    private readonly bool repeatedHeaderId;
    private readonly List<ArchiveItem> entries = new();
    public IReadOnlyList<ArchiveItem> Entries => entries;

    internal ChmArchive(Stream source, int codePage, CancellationToken token)
    {
        this.source = source;
        this.codePage = codePage;
        // Free Pascal chmcmd 3.2.2 writes the first GUID twice. Normalize
        // just that exact pair in the input view for the CHM decoder.
        if (source.Length >= 96)
        {
            source.Position = 24;
            using var reader = new BinaryReader(source, System.Text.Encoding.ASCII, true);
            var id = new Guid("7c01fd10-7baa-11d0-9e0c-00a0c922e6ec").ToByteArray();
            repeatedHeaderId = reader.ReadBytes(16).SequenceEqual(id) && reader.ReadBytes(16).SequenceEqual(id);
        }
        Scan(true, null, null, null, token);
    }

    private static InvalidDataException Invalid() => new("CHM 도움말 파일의 목록 또는 압축 데이터가 올바르지 않습니다.");

    public void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token) =>
        Scan(false, indexes == null ? null : new HashSet<int>(indexes), create, progress, token);

    private void Scan(bool listing, HashSet<int>? selected, Func<int, Stream?>? create,
        Action<int, int>? progress, CancellationToken token)
    {
        if (Run == null) throw new InvalidDataException("CHM은 Windows x64 배포판에서 열 수 있습니다.");
        var buffer = new byte[131072];
        long total = selected == null ? entries.Sum(e => e.Size) : selected.Sum(i => entries[i].Size);
        long done = 0, left = 0;
        int current = -1, previous = -1;
        Stream? output = null;
        ExceptionDispatchInfo? error = null;

        int Fail(Exception ex)
        {
            error ??= ExceptionDispatchInfo.Capture(ex);
            return -1;
        }

        int Read(long at, IntPtr data, int size)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (at < 0 || size < 0 || at > source.Length - size) throw Invalid();
                source.Position = at;
                for (int pos = 0; pos < size;)
                {
                    int n = source.Read(buffer, 0, Math.Min(buffer.Length, size - pos));
                    if (n <= 0) throw Invalid();
                    long id = 40 - at - pos;
                    if (repeatedHeaderId && id >= 0 && id < n) buffer[(int)id] = 0x11;
                    Marshal.Copy(buffer, 0, data + pos, n);
                    pos += n;
                }
                return size;
            }
            catch (Exception ex) { return Fail(ex); }
        }

        int Member(int index, IntPtr ptr, int length, long size)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                output?.Dispose();
                output = null;
                if (left != 0 || index != ++current || length <= 0 || length > buffer.Length || size < 0) throw Invalid();
                Marshal.Copy(ptr, buffer, 0, length);
                string name = ArchiveText.Name(buffer, 0, length, codePage);
                if (name.StartsWith("/", StringComparison.Ordinal)) name = name.Substring(1);
                bool dir = name.EndsWith("/", StringComparison.Ordinal);
                if (dir && size != 0) throw Invalid();
                if (listing)
                {
                    entries.Add(new ArchiveItem { Path = name, Size = size, IsDirectory = dir });
                    return 0;
                }
                if (index >= entries.Count || entries[index].Path != name || entries[index].Size != size) throw Invalid();
                if (selected != null && !selected.Contains(index)) return 0;
                output = create?.Invoke(index);
                left = size;
                return size > 0 ? 1 : 0;
            }
            catch (Exception ex) { return Fail(ex); }
        }

        int Write(IntPtr data, int size)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                if (size < 0 || size > left) throw Invalid();
                if (output != null)
                    for (int pos = 0; pos < size;)
                    {
                        int n = Math.Min(buffer.Length, size - pos);
                        Marshal.Copy(data + pos, buffer, 0, n);
                        output.Write(buffer, 0, n);
                        pos += n;
                    }
                done += size;
                left -= size;
                int percent = total == 0 ? 0 : (int)(99.0 * done / total);
                if (percent > previous) progress?.Invoke(previous = percent, current);
                return size;
            }
            catch (Exception ex) { return Fail(ex); }
        }

        try
        {
            int count = Run(source.Length, Read, Write, Member);
            error?.Throw();
            if (count <= 0 || count != entries.Count || left != 0) throw Invalid();
        }
        finally { output?.Dispose(); }
    }
}
