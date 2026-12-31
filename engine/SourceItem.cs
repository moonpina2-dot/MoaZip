using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MoaEngine;

/// <summary>One file or directory from the caller's source snapshot.</summary>
public sealed class SourceItem
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public long Size { get; set; }
    public DateTime Modified { get; set; }
    public FileAttributes Attributes { get; set; }
    public bool IsDirectory => (Attributes & FileAttributes.Directory) != 0;

    // Validate the opened handle, not a second path lookup before opening.
    // Do not follow a reparse point substituted for the file after scanning.
    internal FileStream OpenRead()
    {
        const uint GenericRead = 0x80000000, OpenReparsePoint = 0x00200000;
        var handle = CreateFileW(Path, GenericRead, FileShare.Read, IntPtr.Zero, FileMode.Open,
            OpenReparsePoint | (uint)FileOptions.SequentialScan, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info))
            {
                var error = new Win32Exception(Marshal.GetLastWin32Error());
                throw new IOException("원본을 읽을 수 없습니다. " + Name + Environment.NewLine + error.Message, error);
            }
            if ((info.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0 ||
                (((long)info.SizeHigh << 32) | info.SizeLow) != Size || info.Modified != Modified.ToFileTimeUtc())
                throw new IOException("압축 중 원본이 변경되었습니다. " + Name);
            return new FileStream(handle, FileAccess.Read, 1);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    // The four fields needed from Windows BY_HANDLE_FILE_INFORMATION.
    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInformation
    {
        [FieldOffset(0)] public FileAttributes Attributes;
        [FieldOffset(20)] public long Modified;
        [FieldOffset(32)] public uint SizeHigh;
        [FieldOffset(36)] public uint SizeLow;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, IntPtr security,
        FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInformation info);
}
