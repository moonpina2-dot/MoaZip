using System;
using System.Collections.Generic;

namespace MoaZip.Core;

public sealed class Entry
{
    public int Index { get; set; }
    public string Path { get; set; } = "";
    public bool IsDirectory { get; set; }
    public long Size { get; set; }
    public bool SizeKnown { get; set; } = true;
    public long? PackedSize { get; set; }
    public DateTime? Modified { get; set; }
    public bool Encrypted { get; set; }
    public string Name => System.IO.Path.GetFileName(Path.TrimEnd('/', '\\'));
}

public sealed class ArchiveInfo
{
    public string FilePath { get; set; } = "";
    public string Format { get; set; } = "";
    public bool UsesMoaEngine { get; set; }
    public long PackedSize { get; set; }
    public IReadOnlyList<Entry> Entries { get; set; } = Array.Empty<Entry>();
    public long UnpackedSize { get; set; }
}

public sealed class JobProgress
{
    public JobProgress(int percent, string detail) { Percent = percent; Detail = detail; }
    public int Percent { get; }
    public string Detail { get; }
}

public enum PackLevel { Store, Fast, Normal, Maximum, Turbo }

public sealed class PasswordRequiredException : Exception
{
    public PasswordRequiredException(string message = "암호를 확인해 주세요.", Exception? inner = null)
        : base(message, inner) { }
}
