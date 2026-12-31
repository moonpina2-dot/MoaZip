using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace MoaZip;

internal static class Desktop
{
    // Windows registers literal extensions. Keep the picker, Explorer
    // verbs and capabilities in sync. Higher numbered volumes still open
    // through pattern matching when dropped or explicitly selected.
    private static readonly string[] Formats = (
        "zip z01 z02 egg alz 7z moa rar 001 002 a00 r00 tar gz gzip tgz xz txz bz2 bz bzip2 tbz tbz2 " +
        "zst zstd tzst lzma lz tlz z taz lz4 tlz4 br tbr arc arj ace bh aes uu uue xxe " +
        "wim esd iso udf chm jar apk war cbz cbr xpi epub zipx pma pea zpaq").Split(' ')
        .Concat(Core.WindowsArchive.Extensions)
        .Concat(Enumerable.Range(1, 99).Select(i => "zx" + i.ToString("D2", CultureInfo.InvariantCulture)))
        .Concat(Enumerable.Range(3, 97).Select(i => "z" + i.ToString("D2", CultureInfo.InvariantCulture)))
        .Concat(Enumerable.Range(3, 97).Select(i => i.ToString("D3", CultureInfo.InvariantCulture)))
        .Concat(Enumerable.Range(1, 99).Select(i => "a" + i.ToString("D2", CultureInfo.InvariantCulture)))
        .Concat(Enumerable.Range(0, 100).Select(i => "c" + i.ToString("D2", CultureInfo.InvariantCulture)))
        .Concat(Enumerable.Range(1, 99).Select(i => "r" + i.ToString("D2", CultureInfo.InvariantCulture)))
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static readonly HashSet<string> ArchiveExtensions = new(Formats.Select(x => "." + x), StringComparer.OrdinalIgnoreCase);
    internal static readonly string[] RetiredExtensions = ".cab .iso .udf .wim .ar .arj .cpio .lzh .lha .xar .rpm .chm .deb"
        .Split(' ').Where(ext => !ArchiveExtensions.Contains(ext)).ToArray();
    internal static IReadOnlyCollection<string> Extensions => ArchiveExtensions;
    internal static bool CanAssociate(string extension) =>
        ArchiveExtensions.Contains(extension) || Core.VolumeNames.VolumeExtension(extension);
    public static bool IsArchive(string path) =>
        ArchiveExtensions.Contains(Path.GetExtension(path)) || Core.VolumeNames.IsPart(path);
    // Windows' picker accepts wildcards but no character classes. Start
    // each high-numbered numeric pattern with a digit to avoid "* .???".
    internal static string Filter { get; } = "압축 파일|" + string.Join(";", Formats.Select(f => "*." + f)
        .Concat(new[] { "*.z???*", "*.zx???*", "*.c1??", "*.c2??" })
        .Concat("0123456789".Select(digit => "*." + digit + "??*"))) + "|모든 파일|*.*";

    public static void Reveal(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        if (!Directory.Exists(path) && !File.Exists(path)) throw new IOException("결과를 찾을 수 없습니다. 이동 또는 삭제되었는지 확인해 주세요.");
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string args = Directory.Exists(path) ? $"\"{path}\"" : $"/select,\"{path}\"";
        Process.Start(new ProcessStartInfo(Path.Combine(windows, "explorer.exe"), args) { UseShellExecute = false })?.Dispose();
    }

    // The Windows common item dialog in folder-picking mode.
    [ComImport, Guid("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7")]
    private class FileOpenDialog { }

    [ComImport, Guid("42F85136-DB7E-439C-85F1-E4075D135FC8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileDialog
    {
        [PreserveSig] int Show(IntPtr owner);
        void SetFileTypes(); void SetFileTypeIndex(); void GetFileTypeIndex(); void Advise(); void Unadvise();
        void SetOptions(uint flags);
        void GetOptions(out uint flags);
        void SetDefaultFolder(); void SetFolder(IShellItem item);
        void GetFolder(); void GetCurrentSelection(); void SetFileName(); void GetFileName();
        void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string title);
        void SetOkButtonLabel(); void SetFileNameLabel();
        void GetResult(out IShellItem item);
    }

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(); void GetParent();
        void GetDisplayName(uint type, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(string name, IntPtr context, ref Guid iid, out IShellItem item);

    public static string? PickFolder(Window owner, string title, string? initial = null)
    {
        var dialog = (IFileDialog)new FileOpenDialog();
        try
        {
            dialog.GetOptions(out uint flags);
            dialog.SetOptions(flags | 0x20 | 0x40 | 0x800); // folders, filesystem, path must exist
            dialog.SetTitle(title);
            Guid iid = typeof(IShellItem).GUID;
            if (Directory.Exists(initial) && SHCreateItemFromParsingName(initial!, IntPtr.Zero, ref iid, out var start) == 0)
            {
                try { dialog.SetFolder(start); } finally { Marshal.ReleaseComObject(start); }
            }
            int status = dialog.Show(new WindowInteropHelper(owner).Handle);
            if (status == unchecked((int)0x800704C7)) return null;
            Marshal.ThrowExceptionForHR(status);
            dialog.GetResult(out var result);
            try { result.GetDisplayName(0x80058000, out var path); return path; }
            finally { Marshal.ReleaseComObject(result); }
        }
        finally { Marshal.ReleaseComObject(dialog); }
    }

    // Only explicit opt-in creates the named per-user verbs. No file association changes.
    private const string Root = @"Software\Classes\";
    internal static string Executable
    {
        get
        {
            using var process = Process.GetCurrentProcess();
            return process.MainModule!.FileName;
        }
    }
    private static IEnumerable<(string Key, string Title, string Arg)> Verbs()
    {
        yield return (@"*\shell\MoaZip.Pack", "모아집으로 압축하기", "--pack");
        yield return (@"Directory\shell\MoaZip.Pack", "모아집으로 압축하기", "--pack");
        foreach (var ext in Formats)
        {
            string shell = $@"SystemFileAssociations\.{ext}\shell\MoaZip.";
            yield return (shell + "Open", "모아집으로 열기", "--open");
            yield return (shell + "Extract", "모아집으로 바로 풀기", "--extract");
        }
    }

    public static bool MenuEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Root + Verbs().First().Key);
            return key != null;
        }
    }

    public static void SetMenu(bool enable) => SetMenu(Registry.CurrentUser, enable);

    internal static void SetMenu(RegistryKey user, bool enable)
    {
        string exe = Executable;
        foreach (var ext in RetiredExtensions)
        {
            string shell = Root + $@"SystemFileAssociations\{ext}\shell\MoaZip.";
            user.DeleteSubKeyTree(shell + "Open", false);
            user.DeleteSubKeyTree(shell + "Extract", false);
        }
        foreach (var item in Verbs())
        {
            if (!enable) { user.DeleteSubKeyTree(Root + item.Key, false); continue; }
            using var key = user.CreateSubKey(Root + item.Key);
            key.SetValue("", item.Title);
            key.SetValue("Icon", $"\"{exe}\",0");
            key.SetValue("MultiSelectModel", "Single");
            using var command = key.CreateSubKey("command");
            command.SetValue("", $"\"{exe}\" {item.Arg} \"%1\"");
        }
    }
}
