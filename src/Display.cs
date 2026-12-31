using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using MoaZip.Core;

namespace MoaZip;

internal static class Display
{
    public static Visibility VisibleWhen(bool visible) => visible ? Visibility.Visible : Visibility.Collapsed;
    public static T Resource<T>(string key) => (T)Application.Current.FindResource(key);
    public static string HumanSize(long size)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB", "EB" };
        double n = size;
        int unit = 0;
        while (n >= 1024 && unit < units.Length - 1) { n /= 1024; unit++; }
        return $"{n:0.##} {units[unit]}";
    }
    public static bool ImageFile(string ext) => ext is ".jpg" or ".jpeg" or ".png" or ".bmp" or ".gif" or ".tif" or ".tiff";
    public static bool TextFile(string ext) => ext is ".txt" or ".csv" or ".log" or ".md" or ".xml" or ".yaml" or ".yml" or ".json"
        or ".ini" or ".css" or ".js" or ".py" or ".c" or ".h" or ".cpp" or ".cs" or ".java" or ".html" or ".htm" or ".sql"
        or ".srt" or ".toml" or ".ts" or ".sh" or ".ps1" or ".bat" or ".svg" or ".tsv" or ".rtf" or ".conf" or "";
}

internal sealed class FileRow
{
    public Entry? Member { get; }
    public string FullName { get; }
    public string Name => Path.GetFileName(FullName);
    public string Folder => Path.GetDirectoryName(FullName) ?? "";
    public bool DirectoryItem { get; }
    public long Bytes { get; }
    public string Size => DirectoryItem ? "—" : Member?.SizeKnown == false ? "알 수 없음" : Display.HumanSize(Bytes);
    public DateTime? Modified { get; }
    public Visibility Locked => Display.VisibleWhen(Member?.Encrypted == true);
    public string Extension => Path.GetExtension(Name).ToLowerInvariant();
    public bool Previewable => !DirectoryItem && (Display.TextFile(Extension) || Display.ImageFile(Extension));

    private string Symbol => DirectoryItem ? "Folder" : Display.ImageFile(Extension) ? "Picture" :
        Extension is ".mp3" or ".flac" or ".wav" ? "Music" : Desktop.IsArchive(FullName) ? "Pack" : "Doc";
    public Geometry Icon => Display.Resource<Geometry>(Symbol);
    public Brush Color => Symbol switch
    {
        "Folder" => Brushes.DarkGoldenrod, "Picture" => Display.Resource<Brush>("Good"),
        "Pack" or "Music" => Display.Resource<Brush>("Accent"), _ => Brushes.SteelBlue
    };

    public FileRow(Entry entry)
    {
        Member = entry;
        FullName = entry.Path;
        DirectoryItem = entry.IsDirectory;
        Modified = entry.Modified;
        Bytes = entry.Size;
    }

    public FileRow(string path)
    {
        FullName = Path.GetFullPath(path);
        var f = new FileInfo(Native.ExtendedPath(FullName));
        DirectoryItem = Directory.Exists(f.FullName);
        Bytes = DirectoryItem ? 0 : f.Length;
        Modified = f.LastWriteTime;
    }
}

internal sealed class JobRecord(string title, string state, string detail, string? location)
{
    public string Time { get; } = DateTime.Now.ToString("HH:mm:ss");
    public string Title => title;
    public string State => state;
    public string Detail => detail;
    public string? Location => location;
    public Visibility CanReveal => Display.VisibleWhen(location != null);
    public Brush Color => Display.Resource<Brush>(state switch { "완료" => "Good", "실패" => "Error", _ => "Dull" });
}
