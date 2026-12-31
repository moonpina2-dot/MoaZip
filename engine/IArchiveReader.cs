using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace MoaEngine;

/// <summary>Metadata only. The application validates member paths before creating any output.</summary>
public sealed class ArchiveItem
{
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public long PackedSize { get; set; }
    public bool IsDirectory { get; set; }
    public DateTime? Modified { get; set; }
    public uint Attributes { get; set; }
}

/// <summary>Reads an archive on a seekable stream owned by the caller.</summary>
public interface IArchiveReader
{
    IReadOnlyList<ArchiveItem> Entries { get; }

    /// <summary>
    /// Extracts selected members or the whole archive if indexes is null.
    /// A null create function requests verification only. The reader disposes
    /// every created stream. The progress arguments are percent and member index.
    /// </summary>
    void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token);
}
