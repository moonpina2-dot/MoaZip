using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MoaZip.Core;

// The reader controls every output stream. No member path is passed to a native
// file-creation function. The DLL only receives bytes, indexes and callbacks.
[ComImport, Guid("23170F69-40C1-278A-0000-000600600000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeArchiveReader
{
    [PreserveSig] int Open(INativeInput stream, ref ulong searchLimit, IOpenCallback callback);
    void Close();
    uint GetNumberOfItems();
    void GetProperty(uint index, uint property, out NativeVariant value);
    [PreserveSig] int Extract([MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 1)] int[]? indexes,
        uint count, int testMode, IExtractCallback callback);
    void GetArchiveProperty(uint property, out NativeVariant value);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600100000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IOpenCallback
{
    [PreserveSig] int SetTotal(IntPtr files, IntPtr bytes);
    [PreserveSig] int SetCompleted(IntPtr files, IntPtr bytes);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600200000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IExtractCallback
{
    [PreserveSig] int SetTotal(ulong bytes);
    [PreserveSig] int SetCompleted(IntPtr bytes);
    [PreserveSig] int GetStream(uint index, out INativeOutput? stream, int mode);
    [PreserveSig] int PrepareOperation(int mode);
    [PreserveSig] int SetOperationResult(int result);
}

internal sealed class ReadFormat
{
    public Guid Id;
    public string Name = "";
    private string[] extensions = Array.Empty<string>();
    private readonly List<byte[]> signatures = new();
    private int offset;

    private static readonly Lazy<ReadFormat[]> All = new(Load);

    private bool Matches(byte[] header, int length)
    {
        foreach (byte[] signature in signatures)
        {
            if (offset + signature.Length > length) continue;
            int i = 0;
            while (i < signature.Length && header[offset + i] == signature[i]) i++;
            if (i == signature.Length) return true;
        }
        return false;
    }

    public static IEnumerable<ReadFormat> Candidates(Stream stream, string path)
    {
        if (ReadVolumes.IsSplit(path)) path = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path).TrimStart('.');
        byte[] header = new byte[Math.Min(stream.Length, 0x8400)];
        int bytes = stream.Read(header, 0, header.Length);
        return All.Value.Select(format => new
        {
            format,
            match = format.Matches(header, bytes),
            extension = format.extensions.Contains(ext, StringComparer.OrdinalIgnoreCase)
        }).Where(p => p.match || p.extension).OrderByDescending(p => p.match)
          .ThenByDescending(p => p.extension).Select(p => p.format);
    }

    // Query format IDs and magic numbers once. A signature match takes precedence
    // over an extension, including for the two different RAR handlers.
    private static ReadFormat[] Load()
    {
        Marshal.ThrowExceptionForHR(Native.GetNumberOfFormats(out uint count));
        var formats = new List<ReadFormat>();
        for (uint i = 0; i < count; i++)
        {
            NativeVariant Property(uint id)
            {
                Marshal.ThrowExceptionForHR(Native.GetHandlerProperty2(i, id, out var value));
                return value;
            }
            byte[] Binary(uint id)
            {
                var v = Property(id);
                if (v.Pointer == IntPtr.Zero) return Array.Empty<byte>();
                try
                {
                    var data = new byte[Marshal.ReadInt32(v.Pointer, -4)];
                    Marshal.Copy(v.Pointer, data, 0, data.Length);
                    return data;
                }
                finally { Native.PropVariantClear(ref v); }
            }
            var name = Text(Property(0)) ?? "";
            if (name is not ("7z" or "zip" or "Rar" or "Rar5" or "tar" or "gzip" or "bzip2"
                or "xz" or "zstd" or "lzma" or "Cab" or "Iso" or "Udf" or "wim" or "Ar"
                or "Arj" or "Cpio" or "Lzh" or "Xar" or "Rpm" or "Z" or "Chm")) continue;
            var format = new ReadFormat
            {
                Name = name.ToUpperInvariant(), Id = new Guid(Binary(1)),
                extensions = (Text(Property(2)) ?? "").Split(' '),
                offset = (int)Property(8).UInt32
            };
            var single = Binary(6);
            if (single.Length > 0) format.signatures.Add(single);
            var multi = Binary(7);
            for (int j = 0; j < multi.Length;)
            {
                int length = multi[j++];
                var signature = new byte[length];
                Array.Copy(multi, j, signature, 0, length);
                format.signatures.Add(signature);
                j += length;
            }
            formats.Add(format);
        }
        return formats.ToArray();
    }

    internal static string? Text(NativeVariant value)
    {
        if (value.Type == VarEnum.VT_EMPTY) return null;
        try { return value.Type == VarEnum.VT_BSTR && value.Pointer != IntPtr.Zero
            ? Marshal.PtrToStringBSTR(value.Pointer) : null; }
        finally { Native.PropVariantClear(ref value); }
    }
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class ReadSession : INativeInput, INativeOutput, INativePassword, IOpenCallback, IExtractCallback, IDisposable
{
    // Property IDs from the 7-Zip SDK's PropID.h.
    private enum Property : uint
    {
        Path = 3, Directory = 6, Size = 7, PackedSize = 8, Attributes = 9, Modified = 12, Encrypted = 15,
        Anti = 21, PosixMode = 53, SymLink = 54, AltStream = 63, Errors = 71, HardLink = 90, CopyLink = 95
    }

    private readonly Stream source;
    private readonly CancellationToken token;
    private readonly string? password;
    private readonly byte[] input = Array.Empty<byte>(), output = Array.Empty<byte>();
    private readonly MoaEngine.IArchiveReader? independent;
    private INativeArchiveReader? reader;
    private Exception? error;
    private bool requestedPassword;
    private IProgress<JobProgress>? progress;
    private Func<Entry, Stream?>? create;
    private Stream? destination;
    private Entry? current;
    private bool testing;
    private long total, written;
    private int lastPercent = -1;
    private const int Abort = unchecked((int)0x80004004);
    private int Status => token.IsCancellationRequested || error != null ? Abort : 0;

    public ArchiveInfo Info { get; } = new();

    public ReadSession(string path, string? password, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        this.token = token;
        this.password = password;
        Info.FilePath = Path.GetFullPath(path);
        source = ReadVolumes.Open(Info.FilePath, token);
        try
        {
            Info.PackedSize = source.Length;
            independent = MoaEngine.MoaReader.TryOpen(source, token);
            if (independent != null) Info.Format = "MOA";
            else
            {
                source.Position = 0;
                independent = MoaEngine.SevenZipReader.TryOpen(source, token);
                if (independent != null) Info.Format = "7Z";
            }
            if (independent != null)
            {
                Info.UsesMoaEngine = true;
                ListIndependentEntries(independent.Entries);
                return;
            }
            source.Position = 0;
            input = new byte[65536];
            output = new byte[65536];
            OpenReader();
            ListEntries();
        }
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
                Size = item.Size, PackedSize = item.PackedSize, Modified = item.Modified
            };
            Info.UnpackedSize += item.Size;
        }
        Info.Entries = entries;
    }

    private void OpenReader()
    {
        foreach (var format in ReadFormat.Candidates(source, Info.FilePath))
        {
            token.ThrowIfCancellationRequested();
            Guid iid = typeof(INativeArchiveReader).GUID;
            Marshal.ThrowExceptionForHR(Native.CreateObject(ref format.Id, ref iid, out var instance));
            reader = (INativeArchiveReader)instance;
            source.Position = 0;
            ulong searchLimit = 1 << 23;
            int result = reader.Open(this, ref searchLimit, this);
            ThrowCallbackError();
            if (result == 0)
            {
                reader.GetArchiveProperty((uint)Property.Errors, out var flags);
                if ((flags.UInt32 & 4) != 0) throw new PasswordRequiredException();
                if (flags.UInt32 != 0) throw FormatError();
                Info.Format = format.Name;
                return;
            }
            if (requestedPassword) throw new PasswordRequiredException();
            CloseReader();
        }
        throw FormatError();
    }

    private InvalidDataException FormatError() => new(source is ReadVolumes
        ? "분할 압축 파일이 손상되었거나 일부가 없습니다. 모든 조각을 같은 폴더에 모아 주세요."
        : "지원하지 않는 형식이거나 압축 파일이 손상되었습니다.");

    private void ListEntries()
    {
        uint count = reader!.GetNumberOfItems();
        var entries = new List<Entry>();
        var paths = new ReadPaths();
        for (uint index = 0; index < count; index++)
        {
            token.ThrowIfCancellationRequested();
            NativeVariant Get(Property property)
            {
                reader.GetProperty(index, (uint)property, out var value);
                return value;
            }

            string? name = ReadFormat.Text(Get(Property.Path));
            // Unix ZIPs lacking a UTF-8 flag sometimes contain Korean legacy
            // names. Retry only entries for which the handler escaped invalid
            // UTF-8 bytes, keeping valid UTF-8 names in the same archive intact.
            if (Info.Format == "ZIP" && name != null && name.Any(c => c is >= '\uEF80' and <= '\uEFFF'))
            {
                var settings = (INativeProperties)reader;
                var cp = new NativeVariant { Type = VarEnum.VT_UI4, UInt32 = 949 };
                if (settings.SetProperties(new[] { "cp" }, new[] { cp }, 1) == 0)
                {
                    name = ReadFormat.Text(Get(Property.Path));
                    settings.SetProperties(Array.Empty<string>(), Array.Empty<NativeVariant>(), 0);
                }
            }
            if (Info.Format == "GZIP" && count == 1)
                name = ReadGzipName() ?? name;
            if (string.IsNullOrEmpty(name) && count == 1)
                name = ReadPaths.DefaultName(Info.FilePath);
            bool directory = Get(Property.Directory).Bool != 0;
            string path = paths.Add(name ?? "", directory);
            uint attributes = Get(Property.Attributes).UInt32;
            uint mode = Get(Property.PosixMode).UInt32;
            if (IsLink(attributes) || (mode & 0xf000) == 0xa000 || Get(Property.AltStream).Bool != 0 ||
                Get(Property.Anti).Bool != 0 || ReadFormat.Text(Get(Property.SymLink)) != null ||
                ReadFormat.Text(Get(Property.HardLink)) != null || ReadFormat.Text(Get(Property.CopyLink)) != null)
                throw new InvalidDataException($"링크나 특수 항목은 열 수 없습니다. {path}");

            var size = Get(Property.Size);
            var packed = Get(Property.PackedSize);
            var modified = Get(Property.Modified);
            DateTime? time = null;
            if (modified.Type == VarEnum.VT_FILETIME && modified.Value >= 0 && modified.Value <= 2650467743999999999L)
                time = DateTime.FromFileTime(modified.Value);
            var entry = new Entry
            {
                Index = checked((int)index), Path = path, IsDirectory = directory,
                // Gzip's trailer stores only the final member's size modulo 2^32.
                SizeKnown = size.Type != VarEnum.VT_EMPTY && Info.Format != "GZIP",
                Size = size.Type == VarEnum.VT_EMPTY ? 0 : checked((long)size.Unsigned), Modified = time,
                PackedSize = packed.Type == VarEnum.VT_EMPTY ? null : checked((long)packed.Unsigned),
                Encrypted = Get(Property.Encrypted).Bool != 0
            };
            Info.UnpackedSize = checked(Info.UnpackedSize + entry.Size);
            entries.Add(entry);
        }
        Info.Entries = entries;
    }

    // The gzip header does not indicate a code page. Prefer well-formed UTF-8,
    // falling back to the native handler's local encoding on older archives.
    private string? ReadGzipName()
    {
        long position = source.Position;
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
                if (next == -1) break;
                if (next == 0) return new UTF8Encoding(false, true).GetString(bytes, 0, i);
                bytes[i] = (byte)next;
            }
            return null;
        }
        catch (DecoderFallbackException) { return null; }
        finally { source.Position = position; }
    }

    public void Run(int[]? indexes, bool test, Func<Entry, Stream?>? openStream, IProgress<JobProgress>? reporter)
    {
        token.ThrowIfCancellationRequested();
        if (independent != null)
        {
            independent.Extract(indexes, test ? null : index => openStream!(Info.Entries[index]),
                reporter == null ? null : (percent, index) => reporter.Report(new JobProgress(percent,
                    (uint)index < Info.Entries.Count ? Info.Entries[index].Path : Path.GetFileName(Info.FilePath))),
                token);
            token.ThrowIfCancellationRequested();
            return;
        }
        testing = test;
        progress = reporter;
        create = openStream;
        try
        {
            int result = reader!.Extract(indexes, indexes == null ? uint.MaxValue : (uint)indexes.Length, test ? 1 : 0, this);
            ThrowCallbackError();
            if (result != 0) throw new InvalidDataException("압축 데이터를 읽을 수 없습니다. 파일이 손상되었는지 확인하세요.");
        }
        finally
        {
            // Cancellation can bypass SetOperationResult. Close any partially
            // written file before the caller attempts to remove the staging tree.
            destination?.Dispose();
            destination = null;
        }
    }

    private void ThrowCallbackError()
    {
        token.ThrowIfCancellationRequested();
        if (error != null) throw error;
    }

    private int Fail(Exception ex)
    {
        Interlocked.CompareExchange(ref error, ex, null);
        return Abort;
    }

    public int CryptoGetTextPassword(out IntPtr value)
    {
        value = IntPtr.Zero;
        requestedPassword = true;
        if (string.IsNullOrEmpty(password)) return Fail(new PasswordRequiredException("암호가 필요한 압축 파일입니다."));
        value = Marshal.StringToBSTR(password);
        return Status;
    }

    public int Read(IntPtr data, uint size, IntPtr processed)
    {
        try
        {
            if (Status != 0) return Abort;
            int length = source.Read(input, 0, (int)Math.Min(size, input.Length));
            Marshal.Copy(input, 0, data, length);
            if (processed != IntPtr.Zero) Marshal.WriteInt32(processed, length);
            return 0;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public int Seek(long offset, SeekOrigin origin, IntPtr position)
    {
        try
        {
            long result = source.Seek(offset, origin);
            if (position != IntPtr.Zero) Marshal.WriteInt64(position, result);
            return Status;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public int SetTotal(IntPtr files, IntPtr bytes) => Status;
    public int SetCompleted(IntPtr files, IntPtr bytes) => Status;
    public int SetTotal(ulong bytes) { total = (long)bytes; return Status; }
    public int SetCompleted(IntPtr bytes)
    {
        try
        {
            long done = bytes == IntPtr.Zero ? 0 : Marshal.ReadInt64(bytes);
            int percent = total <= 0 ? 0 : (int)Math.Min(99, 100d * done / total);
            if (percent > lastPercent)
            {
                lastPercent = percent;
                progress?.Report(new JobProgress(percent, current?.Path ?? Path.GetFileName(Info.FilePath)));
            }
            return Status;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public int GetStream(uint index, out INativeOutput? stream, int mode)
    {
        stream = null;
        try
        {
            if (Status != 0) return Abort;
            current = Info.Entries[(int)index];
            written = 0;
            if (mode == 0 && !testing)
            {
                destination = create!(current);
                if (destination != null) stream = this;
            }
            return 0;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public int PrepareOperation(int mode) => Status;

    public int Write(IntPtr data, uint size, IntPtr processed)
    {
        try
        {
            if (Status != 0) return Abort;
            if (current!.SizeKnown && size > current.Size - written)
                return Fail(new InvalidDataException($"표시된 용량보다 큰 항목입니다. {current.Path}"));
            uint remaining = size;
            while (remaining != 0)
            {
                if (Status != 0) return Abort;
                int length = (int)Math.Min(remaining, output.Length);
                Marshal.Copy(data, output, 0, length);
                destination!.Write(output, 0, length);
                written += length;
                data = IntPtr.Add(data, length);
                remaining -= (uint)length;
            }
            if (processed != IntPtr.Zero) Marshal.WriteInt32(processed, (int)size);
            return Status;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    public int SetOperationResult(int result)
    {
        try
        {
            bool hadStream = destination != null;
            destination?.Dispose();
            destination = null;
            if (result == 9 || (result is 2 or 3 && current?.Encrypted == true))
                return Fail(new PasswordRequiredException("암호가 맞지 않거나 암호화된 데이터가 손상되었습니다."));
            if (result == 1) return Fail(new InvalidDataException($"지원하지 않는 압축 방식입니다. {current?.Path}"));
            if (result != 0 || (hadStream && current!.SizeKnown && written != current.Size))
                return Fail(new InvalidDataException($"압축 데이터가 손상되었거나 불완전합니다. {current?.Path}"));
            return Status;
        }
        catch (Exception ex) { return Fail(ex); }
    }

    private void CloseReader()
    {
        if (reader == null) return;
        try { reader.Close(); }
        finally { Marshal.FinalReleaseComObject(reader); reader = null; }
    }

    public void Dispose()
    {
        try { CloseReader(); }
        finally
        {
            source.Dispose();
            destination?.Dispose();
        }
    }
}
