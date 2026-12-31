using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;
using MoaEngine;
using PackEntry = MoaEngine.SourceItem;

namespace MoaZip.Core;

public static partial class Archives
{
    public static string Pack(IReadOnlyList<string> inputs, string destination, PackLevel level,
        string? password, IProgress<JobProgress>? progress, CancellationToken token)
        => Pack(inputs, destination, level, password, progress, token, 0);

    public static string Pack(IReadOnlyList<string> inputs, string destination, PackLevel level,
        string? password, IProgress<JobProgress>? progress, CancellationToken token, long volumeBytes)
    {
        token.ThrowIfCancellationRequested();
        if (volumeBytes < 0) throw new ArgumentOutOfRangeException(nameof(volumeBytes));
        if (inputs.Count == 0) throw new IOException("압축할 파일이나 폴더를 추가해 주세요.");
        string result = Path.GetFullPath(destination);
        string extension = Path.GetExtension(result).ToLowerInvariant();
        if (extension is not (".zip" or ".7z" or ".moa"))
            throw new IOException("저장할 파일 형식을 ZIP, 7Z 또는 MOA로 선택해 주세요.");
        if (Path.GetFileName(result).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("저장할 파일 이름에 사용할 수 없는 문자가 있습니다.");
        string target = Native.ExtendedPath(result);
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException("저장 위치에 같은 이름의 파일이나 폴더가 있습니다. 다른 이름을 지정해 주세요.");

        bool zip = extension == ".zip";
        if (string.IsNullOrEmpty(password)) password = null;
        if (zip && level == PackLevel.Turbo)
            throw new IOException("초고속 압축은 7Z와 MOA에서 사용할 수 있습니다.");
        if (password != null && (extension == ".moa" || level == PackLevel.Turbo))
            throw new IOException("암호를 사용하려면 ZIP이나 7Z 표준·최대 압축을 선택해 주세요.");
        if (zip && password != null && (password.Length > 511 || password.Any(c => c < ' ' || c > '~')))
            throw new IOException("ZIP 암호에는 영문, 숫자, 일반 기호, 공백을 511자까지 쓸 수 있습니다. 한글 암호는 7Z를 선택해 주세요.");

        // Finish collecting names before creating anything inside a source directory.
        progress?.Report(new JobProgress(0, "압축할 항목 확인 중"));
        var entries = PackScan(inputs, progress, token);

        token.ThrowIfCancellationRequested();
        string folder = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(folder);
        void Write(Stream output)
        {
            void Report(int percent, string name) => progress?.Report(new JobProgress(percent, name));
            if (extension == ".moa")
            {
                int strength = level switch
                {
                    PackLevel.Store => 0, PackLevel.Turbo => 1, PackLevel.Fast => 3,
                    PackLevel.Normal => 7, PackLevel.Maximum => 19,
                    _ => throw new ArgumentOutOfRangeException(nameof(level))
                };
                MoaWriter.Write(output, entries, strength, Report, token);
                return;
            }
            if (level == PackLevel.Turbo)
            {
                SevenZipWriter.Write(output, entries, Report, token);
                return;
            }
            using var job = new PackJob(output, entries, password, progress, token);
            job.WriteArchive(zip, level);
        }

        bool verify = extension == ".moa" || level == PackLevel.Turbo;
        if (volumeBytes > 0)
        {
            using var volumes = new PackVolumes(target, volumeBytes, token, verify);
            Write(volumes);
            volumes.Publish();
            result += ".001";
        }
        else
        {
            string temp = Path.Combine(folder, $".moazip-{Guid.NewGuid():N}.tmp");
            bool created = false;
            try
            {
                using (var output = verify ? VerifiedOutput.Open(temp, FileMode.CreateNew, token)
                    : new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    created = true;
                    File.SetAttributes(temp, FileAttributes.Hidden);
                    Write(output);
                    output.Flush(true);
                }
                token.ThrowIfCancellationRequested();
                File.SetAttributes(temp, FileAttributes.Archive);
                File.Move(temp, target); // Same volume, no replacement if another process won the race.
                created = false;
            }
            finally
            {
                if (created) File.Delete(temp);
            }
        }
        progress?.Report(new JobProgress(100, Path.GetFileName(result)));
        return result;
    }

    private static List<PackEntry> PackScan(IReadOnlyList<string> inputs, IProgress<JobProgress>? progress, CancellationToken token)
    {
        var entries = new List<PackEntry>(inputs.Count);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Collect(FileSystemInfo item, string name)
        {
            token.ThrowIfCancellationRequested();
            FileAttributes attributes = item.Attributes;
            if ((int)attributes == -1) throw new FileNotFoundException("원본을 찾을 수 없습니다. " + item.FullName);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("연결된 파일이나 폴더를 압축할 수 없습니다. 원본 경로를 선택해 주세요. " + item.FullName);
            if (!names.Add(name))
                throw new IOException("압축 파일 안에서 이름이 겹칩니다. 항목 이름을 변경해 주세요. " + name);
            bool directory = (attributes & FileAttributes.Directory) != 0;
            entries.Add(new PackEntry
            {
                Path = item.FullName, Name = name, Attributes = attributes,
                Size = directory ? 0 : ((FileInfo)item).Length, Modified = item.LastWriteTimeUtc
            });
            if (entries.Count % 2000 == 0)
                progress?.Report(new JobProgress(0, $"항목 {entries.Count:N0}개 확인 중"));
        }

        foreach (string input in inputs)
        {
            string path = Path.GetFullPath(input).TrimEnd(Path.DirectorySeparatorChar);
            string name = Path.GetFileName(path);
            if (name.Length == 0 || Path.GetPathRoot(path) == path)
                throw new IOException("드라이브 대신 압축할 폴더를 선택해 주세요.");
            Collect(new FileInfo(Native.ExtendedPath(path)), name);
        }
        // Reuse the list as a queue. Even deep trees need only one directory handle.
        for (int i = 0; i < entries.Count; i++)
        {
            var item = entries[i];
            if (!item.IsDirectory) continue;
            token.ThrowIfCancellationRequested();
            var folder = new DirectoryInfo(item.Path);
            if ((folder.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("원본 폴더가 변경되었습니다. " + item.Path);
            foreach (var child in folder.EnumerateFileSystemInfos())
                Collect(child, Path.Combine(item.Name, child.Name));
        }
        return entries;
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class PackJob(Stream output, List<PackEntry> entries, string? password,
        IProgress<JobProgress>? progress, CancellationToken token)
        : IPackUpdate, IPackPassword, INativeOutput, IPackSeekOutput, IDisposable
    {
        private readonly HashSet<PackSource> _active = new();
        private readonly Stopwatch _timer = Stopwatch.StartNew();
        private readonly byte[] _buffer = new byte[65536];
        private long _total;
        private string _current = "압축 중";
        private Exception? _error;

        public void WriteArchive(bool zip, PackLevel level)
        {
            var format = new Guid(zip ? "23170f69-40c1-278a-1000-000110010000" : "23170f69-40c1-278a-1000-000110070000");
            var iid = typeof(IPackWriter).GUID;
            Marshal.ThrowExceptionForHR(Native.CreateObject(ref format, ref iid, out var writer));
            try
            {
                ApplySettings((INativeProperties)writer, zip, level, password != null);
                int hr = ((IPackWriter)writer).UpdateItems(this, (uint)entries.Count, this);
                token.ThrowIfCancellationRequested();
                if (_error != null) throw _error;
                if (hr != 0) throw new IOException($"압축 파일을 만들 수 없습니다. 오류 코드 0x{hr:X8}");
            }
            finally { Marshal.FinalReleaseComObject(writer); }
        }

        private static void ApplySettings(INativeProperties properties, bool zip, PackLevel level, bool encrypted)
        {
            uint strength = level switch
            {
                PackLevel.Store => 0, PackLevel.Fast => 1, PackLevel.Normal => 5, PackLevel.Maximum => 9,
                _ => throw new ArgumentOutOfRangeException(nameof(level))
            };
            var names = new List<string> { "x" };
            var values = new List<NativeVariant> { new() { Type = VarEnum.VT_UI4, UInt32 = strength } };
            if (zip)
            {
                names.Add("cu"); // Always mark non-ASCII ZIP names as UTF-8, including on Korean Windows.
                values.Add(new NativeVariant { Type = VarEnum.VT_BOOL, Bool = -1 });
            }
            if (encrypted)
            {
                names.Add(zip ? "em" : "he");
                values.Add(zip
                    ? new NativeVariant { Type = VarEnum.VT_BSTR, Pointer = Marshal.StringToBSTR("AES256") }
                    : new NativeVariant { Type = VarEnum.VT_BOOL, Bool = -1 });
            }
            try
            {
                int hr = properties.SetProperties(names.ToArray(), values.ToArray(), (uint)names.Count);
                if (hr != 0) throw new IOException($"압축 설정을 적용할 수 없습니다. 오류 코드 0x{hr:X8}");
            }
            finally
            {
                foreach (var value in values)
                    if (value.Type == VarEnum.VT_BSTR) Marshal.FreeBSTR(value.Pointer);
            }
        }

        public void SetTotal(long total) => _total = total;
        public void SetCompleted(IntPtr completed)
        {
            token.ThrowIfCancellationRequested();
            if (_timer.ElapsedMilliseconds < 80 || completed == IntPtr.Zero || _total <= 0) return;
            _timer.Restart();
            int percent = (int)Math.Min(99, 100.0 * Marshal.ReadInt64(completed) / _total);
            progress?.Report(new JobProgress(percent, _current));
        }

        public void GetUpdateItemInfo(uint index, out int data, out int properties, out uint oldIndex)
        {
            token.ThrowIfCancellationRequested();
            data = properties = 1;
            oldIndex = uint.MaxValue;
        }

        public void GetProperty(uint index, uint id, out NativeVariant value)
        {
            var entry = entries[(int)index];
            value = id switch
            {
                3 => new() { Type = VarEnum.VT_BSTR, Pointer = Marshal.StringToBSTR(entry.Name) },
                6 => new() { Type = VarEnum.VT_BOOL, Bool = entry.IsDirectory ? (short)-1 : (short)0 },
                7 => new() { Type = VarEnum.VT_UI8, Value = entry.Size },
                9 => new() { Type = VarEnum.VT_UI4, UInt32 = (uint)entry.Attributes },
                12 => new() { Type = VarEnum.VT_FILETIME, Value = entry.Modified.ToFileTimeUtc() },
                _ => default
            };
        }

        public void CryptoGetTextPassword2(out int defined, out IntPtr value)
        {
            defined = password == null ? 0 : 1;
            value = password == null ? IntPtr.Zero : Marshal.StringToBSTR(password);
        }

        public void GetStream(uint index, out INativeSequentialInput? input)
        {
            token.ThrowIfCancellationRequested();
            PackEntry entry = entries[(int)index];
            _current = entry.Name;
            input = null;
            if (entry.IsDirectory) return;
            try
            {
                var info = new FileInfo(entry.Path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0 ||
                    info.LastWriteTimeUtc != entry.Modified || info.Length != entry.Size)
                    throw new IOException("압축 중 원본이 변경되었습니다. " + entry.Path);
                var source = new PackSource(this, entry, token);
                lock (_active) _active.Add(source);
                input = source;
            }
            catch (Exception ex) { _error = ex; throw; }
        }

        public void SetOperationResult(int result)
        {
            if (result != 0) _error = new IOException("압축하지 못한 항목이 있습니다. " + _current);
        }

        public int Write(IntPtr data, uint size, IntPtr processed)
        {
            try
            {
                int left = checked((int)size);
                while (left > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int n = Math.Min(left, _buffer.Length);
                    Marshal.Copy(data, _buffer, 0, n);
                    output.Write(_buffer, 0, n);
                    data += n;
                    left -= n;
                }
                if (processed != IntPtr.Zero) Marshal.WriteInt32(processed, (int)size);
                return 0;
            }
            catch (Exception ex) { _error = ex; return ex.HResult; }
        }

        public void Seek(long offset, SeekOrigin origin, IntPtr position)
        {
            long result = output.Seek(offset, origin);
            if (position != IntPtr.Zero) Marshal.WriteInt64(position, result);
        }
        public void SetSize(long size) => output.SetLength(size);
        public void Dispose()
        {
            foreach (var item in _active) item.Dispose();
        }

        // The ZIP writer can read multiple entries concurrently. Release each handle
        // on its final read, retaining only unfinished streams for cancellation.
        [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
        private sealed class PackSource(PackJob owner, PackEntry entry, CancellationToken cancellation) : INativeSequentialInput, IDisposable
        {
            private readonly FileStream _stream = new(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
            private long _remaining = entry.Size;

            [DllImport("kernel32.dll", SetLastError = true)]
            private static extern bool ReadFile(SafeFileHandle file, IntPtr data, uint size, out int read, IntPtr overlapped);

            public int Read(IntPtr data, uint size, IntPtr processed)
            {
                try
                {
                    cancellation.ThrowIfCancellationRequested();
                    int bytes = 0;
                    if (_remaining != 0 && size != 0)
                    {
                        if (!ReadFile(_stream.SafeFileHandle, data, size, out bytes, IntPtr.Zero))
                            throw new IOException("원본 파일을 읽지 못했습니다. " + entry.Path, Marshal.GetExceptionForHR(Marshal.GetHRForLastWin32Error()));
                        if (bytes == 0 || bytes > _remaining)
                            throw new IOException("압축 중 원본의 크기가 변경되었습니다. " + entry.Path);
                        _remaining -= bytes;
                    }
                    if (_remaining == 0)
                    {
                        Dispose();
                        lock (owner._active) owner._active.Remove(this);
                    }
                    if (processed != IntPtr.Zero) Marshal.WriteInt32(processed, bytes);
                    return 0;
                }
                catch (Exception ex) { owner._error = ex; return ex.HResult; }
            }

            public void Dispose() => _stream.Dispose();
        }
    }

    // 7-Zip SDK IArchive.h, IStream.h and IPassword.h. Methods without
    // PreserveSig use COM's default exception ↔ HRESULT conversion.
    [ComImport, Guid("23170F69-40C1-278A-0000-000600A00000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPackWriter
    {
        [PreserveSig] int UpdateItems(INativeOutput output, uint count, IPackUpdate callback);
    }

    [ComImport, Guid("23170F69-40C1-278A-0000-000600800000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPackUpdate
    {
        void SetTotal(long total);
        void SetCompleted(IntPtr completed);
        void GetUpdateItemInfo(uint index, out int data, out int properties, out uint oldIndex);
        void GetProperty(uint index, uint id, out NativeVariant value);
        void GetStream(uint index, [MarshalAs(UnmanagedType.Interface)] out INativeSequentialInput? input);
        void SetOperationResult(int result);
    }

    [ComImport, Guid("23170F69-40C1-278A-0000-000500110000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPackPassword
    {
        void CryptoGetTextPassword2(out int defined, out IntPtr value);
    }

    [ComImport, Guid("23170F69-40C1-278A-0000-000300040000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPackSeekOutput
    {
        [PreserveSig] int Write(IntPtr data, uint size, IntPtr processed);
        void Seek(long offset, SeekOrigin origin, IntPtr position);
        void SetSize(long size);
    }
}
