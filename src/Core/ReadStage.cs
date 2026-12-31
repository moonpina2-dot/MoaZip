using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MoaZip.Core;

// All writes go into an exclusive sibling directory. Publish exactly one file
// or directory by rename only after the decoder and CRC checks have succeeded.
internal sealed class ReadStage : IDisposable
{
    private readonly string folder;
    private readonly string archive;
    private readonly string stage;
    private readonly HashSet<string> directories = new(StringComparer.Ordinal);
    private readonly byte[]? zone;
    private readonly CancellationToken? verify;
    private bool moved;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateDirectoryW(string path, IntPtr security);

    public ReadStage(string folder, string archive, CancellationToken? verify = null)
    {
        this.folder = folder;
        this.verify = verify;
        this.archive = archive;
        zone = ReadZone(Native.ExtendedPath(archive));
        stage = Native.ExtendedPath(Path.Combine(folder, ".moazip-" + Guid.NewGuid().ToString("N")));
        CreateNewDirectory(stage);
        directories.Add(stage);
    }

    private static void CreateNewDirectory(string name)
    {
        if (!CreateDirectoryW(name, IntPtr.Zero))
            throw new IOException($"폴더를 만들 수 없습니다. 이름 충돌이나 쓰기 권한을 확인하세요. {name}",
                new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()));
    }

    private void EnsureDirectory(string path)
    {
        var missing = new Stack<string>();
        while (!directories.Contains(path))
        {
            missing.Push(path);
            path = Path.GetDirectoryName(path) ?? throw new InvalidDataException("잘못된 압축 경로입니다.");
        }
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("링크가 포함된 경로에는 압축을 풀 수 없습니다.");
        while (missing.Count != 0)
        {
            path = missing.Pop();
            CreateNewDirectory(path);
            directories.Add(path);
        }
    }

    public Stream? Open(Entry entry)
    {
        if (entry.Path == ".") return null;
        string name = Path.GetFullPath(Path.Combine(stage, entry.Path));
        if (!name.StartsWith(stage + "\\", StringComparison.Ordinal))
            throw new InvalidDataException($"대상 폴더 밖의 경로입니다. {entry.Path}");
        EnsureDirectory(entry.IsDirectory ? name : Path.GetDirectoryName(name)!);
        if (entry.IsDirectory) return null;
        if (verify.HasValue) return MoaEngine.VerifiedOutput.Open(name, FileMode.CreateNew, verify.Value);
        return new FileStream(name, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536);
    }

    public string IntermediatePath(Entry item) => Path.Combine(stage, item.Path);

    public string Commit(IReadOnlyList<Entry> entries, bool smart, CancellationToken token, string? containerName = null)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();
            if (entry.Path == ".") continue;
            int slash = entry.Path.IndexOf('\\');
            roots.Add(slash < 0 ? entry.Path : entry.Path.Substring(0, slash));
            string path = Path.Combine(stage, entry.Path);
            var attr = File.GetAttributes(path);
            if ((attr & FileAttributes.ReparsePoint) != 0 || ((attr & FileAttributes.Directory) != 0) != entry.IsDirectory)
                throw new InvalidDataException($"예상한 파일과 다른 항목이 발견되었습니다. {entry.Path}");
            if (!entry.IsDirectory && zone != null) WriteZone(path, zone);
            if (entry.Modified.HasValue)
            {
                if (entry.IsDirectory) Directory.SetLastWriteTime(path, entry.Modified.Value);
                else File.SetLastWriteTime(path, entry.Modified.Value);
            }
        }
        bool single = smart && roots.Count == 1;
        string name = single ? roots.First() : containerName ?? ReadPaths.DefaultName(archive, container: true);
        string source = single ? Path.Combine(stage, name) : stage;
        bool directory = Directory.Exists(source);
        for (int suffix = 1; ; suffix++)
        {
            token.ThrowIfCancellationRequested();
            string result = Path.Combine(folder, suffix == 1 ? name : NumberedName(name, directory, suffix));
            string destination = Native.ExtendedPath(result);
            if (Directory.Exists(destination) || File.Exists(destination)) continue;
            try
            {
                if (directory) Directory.Move(source, destination);
                else File.Move(source, destination);
                moved = !single;
                return result;
            }
            catch (IOException) when (Directory.Exists(destination) || File.Exists(destination))
            {
                // Another extraction won this name. Neither move overwrites.
            }
        }
    }

    private static string NumberedName(string name, bool directory, int number)
    {
        string suffix = $" ({number})";
        string ext = directory ? "" : Path.GetExtension(name);
        if (ext == name || ext.Length + suffix.Length >= 254) ext = "";
        int length = Math.Min(name.Length - ext.Length, 255 - suffix.Length - ext.Length);
        if (length > 0 && char.IsHighSurrogate(name[length - 1])) length--;
        return name.Substring(0, length) + suffix + ext;
    }

    public void Dispose()
    {
        if (!moved && Directory.Exists(stage)) Directory.Delete(stage, true);
    }

    // Propagate an existing Internet zone mark. The archive cannot specify
    // alternate stream names. Non-NTFS drives may not have this capability.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
        uint mode, uint attributes, IntPtr template);

    private static byte[]? ReadZone(string path)
    {
        using var handle = CreateFileW(path + ":Zone.Identifier", 0x80000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return null;
        using var input = new FileStream(handle, FileAccess.Read);
        using var reader = new BinaryReader(input);
        return reader.ReadBytes(32768);
    }

    private static void WriteZone(string path, byte[] data)
    {
        using var handle = CreateFileW(path + ":Zone.Identifier", 0x40000000, 0, IntPtr.Zero, 2, 0, IntPtr.Zero);
        if (handle.IsInvalid) return;
        using var stream = new FileStream(handle, FileAccess.Write);
        stream.Write(data, 0, data.Length);
    }
}
