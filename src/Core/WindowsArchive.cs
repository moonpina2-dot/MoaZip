using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using MoaEngine;

namespace MoaZip.Core;

// Optional Windows libarchive provider. It receives bytes from the already-open
// input stream. No native callback is given a destination path or an output file.
internal sealed class WindowsArchive : IArchiveReader
{
    private const int Cpio = 0x10000, Iso = 0x40000, Ar = 0x70000, Xar = 0xA0000, Lha = 0xB0000, Cab = 0xC0000;
    private static readonly Dictionary<string, int> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ar"] = Ar, ["deb"] = Ar, ["xar"] = Xar, ["lha"] = Lha, ["lzh"] = Lha,
        ["iso"] = Iso, ["cab"] = Cab, ["cpio"] = Cpio, ["rpm"] = Cpio
    };
    private static readonly Lazy<Api?> Available = new(Api.Load);
    internal static IEnumerable<string> Extensions => Available.Value?.Supported ?? Enumerable.Empty<string>();

    private readonly Api api;
    private readonly Stream source;
    private readonly int format;
    private readonly bool rpm;
    private readonly List<ArchiveItem> entries = new();
    public IReadOnlyList<ArchiveItem> Entries => entries;

    internal static WindowsArchive? TryOpen(Stream source, string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string ext = Path.GetExtension(path).TrimStart('.');
        if (!Formats.TryGetValue(ext, out int format) || Available.Value is not Api api ||
            !api.Supported.Contains(ext)) return null;
        var reader = new WindowsArchive(api, source, format, ext.Equals("rpm", StringComparison.OrdinalIgnoreCase));
        reader.Scan(true, null, null, null, token);
        return reader;
    }

    private WindowsArchive(Api api, Stream source, int format, bool rpm)
    {
        this.api = api;
        this.source = source;
        this.format = format;
        this.rpm = rpm;
    }

    public void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (indexes != null && indexes.Any(i => (uint)i >= entries.Count))
            throw new ArgumentOutOfRangeException(nameof(indexes));
        Scan(false, indexes == null ? null : new HashSet<int>(indexes), create, progress, token);
    }

    private static InvalidDataException Invalid() =>
        new("Windows에서 이 압축 파일을 읽을 수 없습니다. 형식이나 파일 손상 여부를 확인해 주세요.");

    private void Scan(bool listing, HashSet<int>? selected, Func<int, Stream?>? create,
        Action<int, int>? progress, CancellationToken token)
    {
        source.Position = 0;
        long total = selected == null ? entries.Sum(e => e.Size) : selected.Sum(i => entries[i].Size);
        long written = 0;
        int lastPercent = -1, index = 0;
        var input = new byte[128 * 1024];
        var output = new byte[65536];
        ExceptionDispatchInfo? error = null;
        var pin = GCHandle.Alloc(input, GCHandleType.Pinned);

        // No managed exceptions may cross a reverse P/Invoke boundary.
        Api.ReadCallback read = (IntPtr _, IntPtr __, out IntPtr address) =>
        {
            address = pin.AddrOfPinnedObject();
            try
            {
                token.ThrowIfCancellationRequested();
                return source.Read(input, 0, input.Length);
            }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); return -1; }
        };
        Api.SkipCallback skip = (_, _, bytes) =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                long count = Math.Max(0, Math.Min(bytes, source.Length - source.Position));
                source.Position += count;
                return count;
            }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); return -1; }
        };
        Api.SeekCallback seek = (_, _, offset, origin) =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return source.Seek(offset, origin);
            }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); return -30; }
        };

        void Check(int status)
        {
            error?.Throw();
            token.ThrowIfCancellationRequested();
            if (status != 0) throw Invalid();
        }

        IntPtr archive = IntPtr.Zero;
        try
        {
            archive = api.New();
            if (archive == IntPtr.Zero) throw new OutOfMemoryException();
            Check(api.Format(archive, format));
            if (rpm)
            {
                Check(api.Filter(archive, Api.Rpm));
                foreach (var codec in api.RpmCodecs) Check(api.Filter(archive, codec));
            }
            Check(api.SetSeek(archive, seek));
            Check(api.Open(archive, IntPtr.Zero, IntPtr.Zero, read, skip, IntPtr.Zero));
            while (true)
            {
                int status = api.Next(archive, out var native);
                if (status == 1) { Check(0); break; } // ARCHIVE_EOF
                Check(status);
                if (native == IntPtr.Zero) throw Invalid();
                string? name = Marshal.PtrToStringUni(api.Pathname(native));
                // GNU ar symbol index and long-name table are not file entries.
                if (format == Ar && name is "/" or "//")
                {
                    Check(api.Skip(archive));
                    continue;
                }
                if (string.IsNullOrEmpty(name)) throw Invalid();
                int type = api.FileType(native) & 0xF000;
                if (type is not (0x4000 or 0x8000) || api.Hardlink(native) != IntPtr.Zero ||
                    api.Symlink(native) != IntPtr.Zero || api.Encrypted(native) != 0)
                    throw new InvalidDataException("링크, 특수 파일 또는 암호화된 항목을 읽을 수 없습니다. " + name);

                bool directory = type == 0x4000;
                long size = directory ? 0 : api.Size(native);
                if (size < 0 || (!directory && api.HasSize(native) == 0)) throw Invalid();
                DateTime? modified = null;
                if (api.HasTime(native) != 0)
                {
                    long seconds = api.Time(native);
                    if (seconds is >= -11644473600 and <= 253402300799)
                        modified = DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime;
                }

                int current = index++;
                if (listing)
                    entries.Add(new ArchiveItem { Path = name!, IsDirectory = directory, Size = size, Modified = modified });
                else if (current >= entries.Count || entries[current].Path != name ||
                    entries[current].Size != size || entries[current].IsDirectory != directory ||
                    entries[current].Modified != modified)
                    throw Invalid();

                if (listing || (selected != null && !selected.Contains(current)))
                {
                    Check(api.Skip(archive));
                    continue;
                }
                using var destination = create?.Invoke(current);
                if (directory) { Check(api.Skip(archive)); continue; }
                long remaining = size;
                while (true)
                {
                    long n = api.Data(archive, output, output.Length);
                    error?.Throw();
                    token.ThrowIfCancellationRequested();
                    if (n == 0) break;
                    if (n < 0 || n > output.Length || n > remaining) throw Invalid();
                    destination?.Write(output, 0, (int)n);
                    remaining -= n;
                    written += n;
                    int percent = (int)Math.Min(99, written * 100.0 / Math.Max(1, total));
                    if (percent > lastPercent) progress?.Invoke(percent, current);
                    lastPercent = percent;
                }
                if (remaining != 0) throw Invalid();
            }
            if (!listing && index != entries.Count) throw Invalid();
        }
        finally
        {
            if (archive != IntPtr.Zero) api.Free(archive);
            GC.KeepAlive(read);
            GC.KeepAlive(skip);
            GC.KeepAlive(seek);
            pin.Free();
        }
    }

    // Use the x64 Windows ABI only. Resolve exports by absolute System32 path
    // once, retaining the module while its delegates are available.
    private sealed class Api
    {
        internal const int Rpm = 8;
        internal delegate long ReadCallback(IntPtr archive, IntPtr client, out IntPtr buffer);
        internal delegate long SkipCallback(IntPtr archive, IntPtr client, long count);
        internal delegate long SeekCallback(IntPtr archive, IntPtr client, long offset, SeekOrigin origin);
        internal delegate IntPtr NewFn();
        internal delegate int IntFn(IntPtr obj);
        internal delegate long LongFn(IntPtr obj);
        internal delegate IntPtr StringFn(IntPtr obj);
        internal delegate int CodeFn(IntPtr archive, int code);
        internal delegate int SeekFn(IntPtr archive, SeekCallback seek);
        internal delegate int OpenFn(IntPtr archive, IntPtr client, IntPtr open, ReadCallback read, SkipCallback skip, IntPtr close);
        internal delegate int NextFn(IntPtr archive, out IntPtr entry);
        internal delegate long DataFn(IntPtr archive, [Out] byte[] buffer, long count);

        internal readonly NewFn New;
        internal readonly IntFn Free, Skip, FileType, Encrypted, HasTime, HasSize;
        internal readonly CodeFn Format, Filter;
        internal readonly LongFn Size, Time;
        internal readonly StringFn Pathname, Hardlink, Symlink;
        internal readonly SeekFn SetSeek;
        internal readonly OpenFn Open;
        internal readonly NextFn Next;
        internal readonly DataFn Data;
        internal readonly HashSet<string> Supported = new(StringComparer.OrdinalIgnoreCase);
        internal readonly List<int> RpmCodecs = new();

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern IntPtr LoadLibraryExW(string name, IntPtr file, uint flags);
        [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
        private static extern IntPtr GetProcAddress(IntPtr module, string name);
        [DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern bool FreeLibrary(IntPtr module);

        internal static Api? Load()
        {
            if (!Environment.Is64BitProcess || Environment.OSVersion.Platform != PlatformID.Win32NT) return null;
            string path = Path.Combine(Environment.SystemDirectory, "archiveint.dll");
            const uint LoadLibrarySearchSystem32 = 0x800;
            IntPtr module = LoadLibraryExW(path, IntPtr.Zero, LoadLibrarySearchSystem32);
            if (module == IntPtr.Zero) return null;
            try { return new Api(module); }
            catch (EntryPointNotFoundException) { FreeLibrary(module); return null; }
        }

        private Api(IntPtr module)
        {
            T Resolve<T>(string name) where T : Delegate
            {
                IntPtr address = GetProcAddress(module, "archive_" + name);
                if (address == IntPtr.Zero) throw new EntryPointNotFoundException();
                return Marshal.GetDelegateForFunctionPointer<T>(address);
            }

            New = Resolve<NewFn>("read_new");
            Free = Resolve<IntFn>("read_free");
            Format = Resolve<CodeFn>("read_support_format_by_code");
            Filter = Resolve<CodeFn>("read_support_filter_by_code");
            SetSeek = Resolve<SeekFn>("read_set_seek_callback");
            Open = Resolve<OpenFn>("read_open2");
            Next = Resolve<NextFn>("read_next_header");
            Skip = Resolve<IntFn>("read_data_skip");
            Data = Resolve<DataFn>("read_data");
            FileType = Resolve<IntFn>("entry_filetype");
            Encrypted = Resolve<IntFn>("entry_is_encrypted");
            Size = Resolve<LongFn>("entry_size");
            HasSize = Resolve<IntFn>("entry_size_is_set");
            Time = Resolve<LongFn>("entry_mtime");
            HasTime = Resolve<IntFn>("entry_mtime_is_set");
            Pathname = Resolve<StringFn>("entry_pathname_w");
            Hardlink = Resolve<StringFn>("entry_hardlink_w");
            Symlink = Resolve<StringFn>("entry_symlink_w");

            bool Probe(CodeFn register, int code)
            {
                IntPtr reader = New();
                if (reader == IntPtr.Zero) return false;
                // ARCHIVE_WARN may mean an external helper. Only accept native
                // support, and never open the probe reader on any input.
                try { return register(reader, code) == 0; }
                finally { Free(reader); }
            }

            // gzip, bzip2, LZMA, xz and Zstandard for the nested RPM payload.
            foreach (int code in new[] { 1, 2, 5, 6, 14 })
                if (Probe(Filter, code)) RpmCodecs.Add(code);
            foreach (var pair in Formats)
                if (Probe(Format, pair.Value) && (pair.Key != "rpm" || Probe(Filter, Rpm)))
                    Supported.Add(pair.Key);
        }
    }
}
