using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MoaZip.Core;

// Both the Windows desktop and CLI call the same statically linked engine.
// The plain .NET build used by the compatibility tests has no native exports.
internal static class Accelerated
{
    internal enum Operation { Create, Extract, Test, List, Preview }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? name);
    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, ExactSpelling = true)]
    private static extern IntPtr GetProcAddress(IntPtr module, string name);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int Notify(int percent, string name);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int ListItem(int index, string path, long size, long packed, long modified, int directory);
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int Receive(IntPtr data, int length, int total);
    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int Run(Operation operation, PackLevel level, int smart, string path, int count,
        [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[]? inputs,
        string? folder, Notify? report, SafeWaitHandle cancel, [In] int[]? selection, int selected,
        ListItem? list, Receive? receive, int previewLimit, StringBuilder result, int capacity);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Unicode)]
    private delegate int Resource(string name, [Out] byte[]? destination, int capacity);

    private static readonly Run? Execute = Lookup<Run>("MoaArchive");
    private static readonly Resource? Unpack = Lookup<Resource>("MoaResource");
    internal static T? Lookup<T>(string name) where T : Delegate
    {
        var address = GetProcAddress(GetModuleHandleW(null), name);
        return address == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(address);
    }

    internal static Assembly? LoadCodec(string name)
    {
        if (Unpack == null) return null;
        var id = "CODEC_" + name.ToUpperInvariant().Replace('.', '_').Replace('-', '_');
        int length = Unpack(id, null, 0);
        if (length == 0) return null;
        if (length < 0 || length > (64 << 20)) throw new InvalidDataException(name);
        var data = new byte[length];
        if (Unpack(id, data, length) != length) throw new InvalidDataException(name);
        return Assembly.Load(data);
    }

    internal static ArchiveInfo? Open(string path, CancellationToken token)
    {
        var info = new ArchiveInfo();
        return Try(Operation.List, path, null, token, info: info) == null ? null : info;
    }

    internal static byte[]? Preview(string path, int index, int maxBytes, CancellationToken token)
    {
        byte[]? result = null;
        int position = 0;
        void Append(IntPtr data, int length, int total)
        {
            if (total > maxBytes || total < 0 || length < 0 || length > total - position)
                throw new InvalidDataException("미리 보기 용량을 초과했습니다.");
            result ??= new byte[total];
            Marshal.Copy(data, result, position, length);
            position += length;
        }
        if (Try(Operation.Preview, path, null, token, selection: new[] { index }, preview: Append,
            previewLimit: maxBytes) == null) return null;
        if (result != null && position != result.Length)
            throw new InvalidDataException("파일의 실제 크기가 목록과 다릅니다.");
        return result ?? Array.Empty<byte>();
    }

    internal static string? Try(Operation operation, string path, IProgress<JobProgress>? progress,
        CancellationToken token, IReadOnlyList<string>? inputs = null, PackLevel level = PackLevel.Turbo,
        string? folder = null, bool smart = false, int[]? selection = null,
        ArchiveInfo? info = null, Action<IntPtr, int, int>? preview = null, int previewLimit = 0)
    {
        if (Execute == null) return null;
        token.ThrowIfCancellationRequested();
        if (Path.GetExtension(path).ToLowerInvariant() is not (".zip" or ".7z" or ".moa")) return null;
        var result = new StringBuilder(32768);
        var entries = info == null ? null : new List<Entry>();
        ExceptionDispatchInfo? error = null;
        // Keep exceptions inside the CLR until all worker threads have joined.
        int List(int index, string name, long size, long packed, long modified, int directory)
        {
            try
            {
                if (index == -1)
                {
                    info!.FilePath = name;
                    info.Format = Path.GetExtension(name).Substring(1).ToUpperInvariant();
                    info.UsesMoaEngine = true;
                    info.PackedSize = packed;
                    info.UnpackedSize = size;
                    info.Entries = entries!;
                }
                else entries!.Add(new Entry
                {
                    Index = index, Path = name, IsDirectory = directory != 0, Size = size,
                    PackedSize = packed < 0 ? null : packed,
                    Modified = modified > 0 ? DateTime.FromFileTime(modified) : null
                });
                return 1;
            }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); return 0; }
        }
        int Copy(IntPtr data, int length, int total)
        {
            try { preview!(data, length, total); return 1; }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); return 0; }
        }
        int Report(int percent, string name)
        {
            if (token.IsCancellationRequested) return 0;
            try { progress?.Report(new JobProgress(percent, name)); }
            catch (Exception ex) { error = ExceptionDispatchInfo.Capture(ex); return 0; }
            return token.IsCancellationRequested ? 0 : 1;
        }

        int status = Execute(operation, level, smart ? 1 : 0, path, inputs?.Count ?? 0, inputs?.ToArray(),
            folder, progress == null ? null : Report, token.WaitHandle.SafeWaitHandle,
            selection, selection?.Length ?? 0, info == null ? null : List, preview == null ? null : Copy,
            previewLimit, result, result.Capacity);
        error?.Throw();
        if (status == -1) return null;
        if (status == 255) throw new OperationCanceledException(token);
        if (status == 3) throw new InvalidDataException(result.ToString());
        if (status != 0) throw new IOException(result.ToString());
        progress?.Report(new JobProgress(100, Path.GetFileName(path)));
        return result.ToString();
    }
}
