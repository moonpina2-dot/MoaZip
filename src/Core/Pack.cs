using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using MoaEngine;
using ICSharpCode.SharpZipLib.Zip;
using ICSharpCode.SharpZipLib.Checksum;
using PackEntry = MoaEngine.SourceItem;

namespace MoaZip.Core;

public static partial class Archives
{
    public static string Pack(IReadOnlyList<string> inputs, string destination, PackLevel level,
        string? password, IProgress<JobProgress>? progress, CancellationToken token)
        => Pack(inputs, destination, level, password, progress, token, 0);

    public static string Pack(IReadOnlyList<string> inputs, string destination, PackLevel level,
        string? password, IProgress<JobProgress>? progress, CancellationToken token, long volumeBytes, bool zipParts = false)
    {
        token.ThrowIfCancellationRequested();
        if (volumeBytes < 0) throw new ArgumentOutOfRangeException(nameof(volumeBytes));
        if (inputs.Count == 0) throw new IOException("압축할 파일이나 폴더를 추가해 주세요.");
        string result = Path.GetFullPath(destination);
        string extension = Path.GetExtension(result).ToLowerInvariant();
        if (extension is not (".zip" or ".7z" or ".moa" or ".egg"))
            throw new IOException("저장할 파일 형식을 ZIP, 7Z, EGG 또는 MOA로 선택해 주세요.");
        if (Path.GetFileName(result).IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new IOException("저장할 파일 이름에 사용할 수 없는 문자가 있습니다.");
        string target = Native.ExtendedPath(result);
        if (File.Exists(target) || Directory.Exists(target))
            throw new IOException("저장 위치에 같은 이름의 파일이나 폴더가 있습니다. 다른 이름을 지정해 주세요.");

        bool zip = extension == ".zip", egg = extension == ".egg";
        if (zipParts && (!zip || volumeBytes == 0))
            throw new IOException(".z01 분할은 ZIP 형식과 분할 크기를 함께 지정해 주세요.");
        if (string.IsNullOrEmpty(password)) password = null;
        if ((zip || egg) && level == PackLevel.Turbo)
            throw new IOException("초고속 압축은 7Z와 MOA에서 사용할 수 있습니다.");
        if (password != null && (egg || extension == ".moa" || level == PackLevel.Turbo))
            throw new IOException("암호를 사용하려면 ZIP이나 7Z 표준·최대 압축을 선택해 주세요.");
        if (zip && password != null && (password.Length > 511 || password.Any(c => c < ' ' || c > '~')))
            throw new IOException("ZIP 암호에는 영문, 숫자, 일반 기호, 공백을 511자까지 쓸 수 있습니다. 한글 암호는 7Z를 선택해 주세요.");

        if (password == null && volumeBytes == 0 &&
            Accelerated.Try(Accelerated.Operation.Create, result, progress, token, inputs, level) is string packed)
            return packed;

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
            var source = new PackInput(entries, Report, token);
            if (egg) PackEgg(output, entries, level, source, token);
            else if (zip) PackZip(output, entries, level, password, source);
            else PackSeven(output, entries, level, password, source, token);
        }

        bool verify = extension == ".moa" || level == PackLevel.Turbo;
        if (volumeBytes > 0 && (egg || zipParts))
        {
            using var volumes = new SpannedOutput(target, volumeBytes, token, egg);
            volumes.Begin();
            Write(volumes);
            volumes.Publish();
            if (egg) result = VolumeNames.EggVolume(result, 1);
        }
        else if (volumeBytes > 0)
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
                Native.MoveFresh(temp, target, token); // Same volume, no replacement if another process won the race.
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

    private sealed class PackInput(IReadOnlyList<PackEntry> items, Action<int, string> report, CancellationToken token)
    {
        private readonly byte[] buffer = new byte[128 * 1024];
        internal readonly long Total = items.Sum(item => item.Size);
        private long done;
        private int lastPercent = -1;

        internal uint Copy(PackEntry item, Stream destination, bool checksum) => Copy(item, destination.Write, checksum);

        internal uint Copy(PackEntry item, Action<byte[], int, int> write, bool checksum)
        {
            token.ThrowIfCancellationRequested();
            if (item.IsDirectory) return 0;
            using var source = item.OpenRead();
            var crc = checksum ? new Crc32() : null;
            long left = item.Size;
            while (left > 0)
            {
                token.ThrowIfCancellationRequested();
                int read = source.Read(buffer, 0, (int)Math.Min(buffer.Length, left));
                if (read == 0) throw new EndOfStreamException("원본 파일이 잘렸습니다. " + item.Name);
                crc?.Update(new ArraySegment<byte>(buffer, 0, read));
                write(buffer, 0, read);
                left -= read;
                done += read;
                int percent = (int)Math.Min(99, done * 100.0 / Total);
                if (percent > lastPercent) report(percent, item.Name);
                lastPercent = percent;
            }
            return (uint)(crc?.Value ?? 0);
        }
    }

    private static void PackZip(Stream output, IReadOnlyList<PackEntry> items, PackLevel level,
        string? password, PackInput source)
    {
        var zip = new ZipOutputStream(output, 65536) { IsStreamOwner = false, NameTransform = null };
        bool completed = false;
        try
        {
            zip.SetLevel(level switch
            {
                PackLevel.Store => 0, PackLevel.Fast => 1, PackLevel.Normal => 5, PackLevel.Maximum => 9,
                _ => throw new ArgumentOutOfRangeException(nameof(level))
            });
            foreach (var item in items)
            {
                // ZIP protects file data. A directory has no encrypted data stream.
                zip.Password = item.IsDirectory ? null : password;
                string name = item.Name.Replace('\\', '/') + (item.IsDirectory ? "/" : "");
                var entry = new ZipEntry(name)
                {
                    IsUnicodeText = true,
                    Size = item.Size,
                    CompressionMethod = level == PackLevel.Store ? CompressionMethod.Stored : CompressionMethod.Deflated,
                    DateTime = item.Modified.ToLocalTime(),
                    ExternalFileAttributes = (int)item.Attributes,
                    AESKeySize = zip.Password == null ? 0 : 256
                };
                // Preserve update times below DOS's two-second resolution.
                using (var extra = new ZipExtraData())
                {
                    extra.AddEntry(new NTTaggedData { LastModificationTime = item.Modified });
                    entry.ExtraData = extra.GetEntryData();
                }
                (output as SpannedOutput)?.BeginEntry(name);
                zip.PutNextEntry(entry);
                source.Copy(item, zip, false);
                zip.CloseEntry();
            }
            (output as SpannedOutput)?.BeginDirectory();
            zip.Finish();
            (output as SpannedOutput)?.FinishZip();
            completed = true;
        }
        finally
        {
            // Finishing a partial entry can report an expected size mismatch.
            // Preserve the original read error or cancellation in that case.
            try { zip.Dispose(); } catch (Exception) when (!completed) { }
        }
    }
}
