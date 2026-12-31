using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using MoaEngine;

namespace MoaZip.Core;

// uuencode and xxencode blocks may share a mail message. Keep names as bytes
// up to the decoder boundary, and validate complete lines before emitting them.
internal sealed class EncodedArchive : IArchiveReader
{
    private const string XxChars = "+-0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";
    private readonly Stream source;
    private readonly int codePage;
    private readonly bool xx;
    private readonly List<ArchiveItem> entries = new();
    public IReadOnlyList<ArchiveItem> Entries => entries;

    internal EncodedArchive(Stream source, bool xx, int codePage, CancellationToken token)
    {
        this.source = source;
        this.codePage = codePage;
        this.xx = xx;
        Scan(true, null, null, null, token);
    }

    public void Extract(int[]? indexes, Func<int, Stream?>? create, Action<int, int>? progress, CancellationToken token) =>
        Scan(false, indexes == null ? null : new HashSet<int>(indexes), create, progress, token);

    private static InvalidDataException Invalid() => new("텍스트로 인코딩된 파일의 줄 길이나 끝 표시를 확인해 주세요.");

    private static int Line(Stream input, byte[] buffer)
    {
        int count = 0;
        for (;;)
        {
            int c = input.ReadByte();
            if (c == -1 && count == 0) return -1;
            if (c is -1 or 10) return count > 0 && buffer[count - 1] == 13 ? count - 1 : count;
            if (count == buffer.Length) throw Invalid();
            buffer[count++] = (byte)c;
        }
    }

    private int Value(byte b)
    {
        int n = xx ? XxChars.IndexOf((char)b) : b is >= 32 and <= 96 ? (b - 32) & 63 : -1;
        return n >= 0 ? n : throw Invalid();
    }

    private int Decode(byte[] line, int count, byte[] buffer)
    {
        int bytes = Value(line[0]);
        int required = (bytes * 8 + 5) / 6;
        if (count - 1 < required || count > ((bytes + 2) / 3) * 4 + 2) throw Invalid();
        int value = 0, bits = 0, n = 0;
        for (int i = 1; i <= required; ++i)
        {
            value = (value << 6) | Value(line[i]);
            bits += 6;
            if (bits < 8) continue;
            bits -= 8;
            buffer[n++] = (byte)(value >> bits);
        }
        return n;
    }

    private void Scan(bool listing, HashSet<int>? selected, Func<int, Stream?>? create,
        Action<int, int>? progress, CancellationToken token)
    {
        source.Position = 0;
        var line = new byte[65536];
        var output = new byte[63];
        int index = 0, reported = -1;
        for (;;)
        {
            token.ThrowIfCancellationRequested();
            int count = Line(source, line);
            if (count < 0) break;
            int start = count >= 3 && line[0] == 0xef && line[1] == 0xbb && line[2] == 0xbf ? 3 : 0;
            if (count - start < 11 || line[start] != (byte)'b') continue;
            string prefix = Encoding.ASCII.GetString(line, start, Math.Min(13, count - start));
            bool base64 = prefix == "begin-base64 ";
            if (!base64 && !prefix.StartsWith("begin ", StringComparison.Ordinal)) continue;
            start += base64 ? 13 : 6;
            int end = start;
            while (end < count && line[end] >= '0' && line[end] <= '7') ++end;
            if (end - start is < 3 or > 4 || end + 1 >= count || line[end] != 32) throw Invalid();
            string name = ArchiveText.Name(line, end + 1, count - end - 1, codePage);
            if (!listing && (index >= entries.Count || name != entries[index].Path)) throw Invalid();
            using var file = listing || (selected != null && !selected.Contains(index)) ? null : create?.Invoke(index);
            long size = 0;
            bool last = false;
            for (;;)
            {
                token.ThrowIfCancellationRequested();
                count = Line(source, line);
                if (count < 0) throw Invalid();
                if (count == 0) continue;
                int percent = (int)(99.0 * source.Position / source.Length);
                if (percent > reported) progress?.Invoke(reported = percent, index);
                if (base64)
                {
                    string text = Encoding.ASCII.GetString(line, 0, count).Trim();
                    if (text == "====") break;
                    if (last) throw Invalid();
                    byte[] bytes;
                    try { bytes = Convert.FromBase64String(text); }
                    catch (FormatException) { throw Invalid(); }
                    last = text.EndsWith("=", StringComparison.Ordinal);
                    file?.Write(bytes, 0, bytes.Length);
                    size = checked(size + bytes.Length);
                }
                else
                {
                    if (count == 3 && line[0] == 'e' && line[1] == 'n' && line[2] == 'd') break;
                    if (last) throw Invalid();
                    int n = Decode(line, count, output);
                    if (n == 0) last = true;
                    file?.Write(output, 0, n);
                    size = checked(size + n);
                }
            }
            if (listing) entries.Add(new ArchiveItem { Path = name, Size = size });
            else if (entries[index].Size != size) throw Invalid();
            ++index;
        }
        if (index == 0 || index != entries.Count) throw Invalid();
    }
}
