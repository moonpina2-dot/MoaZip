using System;
using System.IO;
using System.Text;

namespace MoaZip.Core;

internal static class ArchiveText
{
    internal static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    internal static readonly Encoding Korean = Strict(949);
    internal const int RepairUtf8 = -1;

    internal static Encoding Strict(int codepage) =>
        Encoding.GetEncoding(codepage, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);

    // ZIP 2.0, ALZ and EGG do not record a password character set. Accept
    // a legacy encoding only when it preserves the entire supplied string.
    internal static Encoding? LegacyPasswordEncoding(string password, bool useSystemDefault = false)
    {
        bool ascii = true;
        foreach (char c in password)
            if (c > 127) { ascii = false; break; }
        if (ascii) return null;
        bool CanUse(Encoding encoding)
        {
            try
            {
                byte[] bytes = encoding.GetBytes(password);
                try { return encoding.GetString(bytes) == password; }
                finally { Array.Clear(bytes, 0, bytes.Length); }
            }
            catch (EncoderFallbackException) { return false; }
        }
        if (CanUse(Korean)) return Korean;
        int system = Encoding.Default.CodePage;
        if (!useSystemDefault || system is 949 or 65001) return null;
        var other = Strict(system);
        return CanUse(other) ? other : null;
    }

    internal static bool IsNameCodePage(int locale) => locale is 932 or 936 or 949 or 950 or 1361 or
        437 or 850 or 866 or 874 or 65001 or >= 1250 and <= 1258;

    // A failed decoder must not silently turn a legal filename into '?' or
    // merge two different names. Honor explicit EGG locales before guessing.
    internal static string Name(byte[] bytes, int index, int count, int locale = 0)
    {
        if (locale == RepairUtf8) return Restore(Name(bytes, index, count));
        if (locale != 0)
        {
            if (!IsNameCodePage(locale))
                throw new InvalidDataException($"파일 이름의 문자 인코딩을 지원하지 않습니다. CP{locale}");
            try { return Strict(locale).GetString(bytes, index, count); }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException($"이 파일 이름을 CP{locale}로 읽을 수 없습니다. 다른 인코딩을 선택해 주세요.", error);
            }
        }
        try { return Utf8.GetString(bytes, index, count); }
        catch (DecoderFallbackException)
        {
            try { return Korean.GetString(bytes, index, count); }
            catch (DecoderFallbackException) { return Strict(437).GetString(bytes, index, count); }
        }
    }

    private static readonly Lazy<Encoding[]> RecoveryPages = new(() => new[] { Strict(1252), Strict(28591), Korean });
    private static readonly Lazy<string> WindowsPunctuation = new(() =>
    {
        byte[] data = new byte[32];
        for (byte i = 0; i < data.Length; ++i) data[i] = (byte)(128 + i);
        return Encoding.GetEncoding(1252).GetString(data);
    });

    // A single component may contain an intact Korean prefix and a damaged
    // suffix. Reinterpret only complete, reversible UTF-8 sequences. In
    // particular, never turn a replacement character into a guessed byte.
    private static string RestoreMixed(string original)
    {
        StringBuilder? output = null;
        int start = 0;
        for (int i = 0; i < original.Length; ++i)
        {
            int lead = original[i];
            if (lead < 0xc2 || lead > 0xf4) continue;
            int count = lead < 0xe0 ? 2 : lead < 0xf0 ? 3 : 4;
            if (original.Length - i < count) continue;
            int point = lead & (0x7f >> count);
            bool valid = true;
            for (int k = 1; k < count; ++k)
            {
                int c = original[i + k];
                if (c > 255 && c != 0xfffd)
                {
                    int offset = WindowsPunctuation.Value.IndexOf((char)c);
                    if (offset >= 0) c = offset + 128;
                }
                if (c < 128 || c >= 192) { valid = false; break; }
                point = (point << 6) | (c & 63);
            }
            if (!valid || count == 3 && point < 0x800 || count == 4 && point < 0x10000 ||
                point is >= 0xd800 and <= 0xdfff or 0xfffd or > 0x10ffff) continue;
            output ??= new StringBuilder(original.Length);
            output.Append(original, start, i - start);
            output.Append(char.ConvertFromUtf32(point));
            i += count - 1;
            start = i + 1;
        }
        return output == null ? original : output.Append(original, start, original.Length - start).ToString();
    }

    // An optional, reversible second pass for text already saved with
    // mojibake. Never replace a character or guess a lost byte. Apply
    // per component so a correct Korean parent does not mask a broken leaf.
    internal static string Restore(string text)
    {
        string Repair(string original)
        {
            foreach (var encoding in RecoveryPages.Value)
            {
                try
                {
                    var bytes = encoding.GetBytes(original);
                    if (encoding.GetString(bytes) != original) continue;
                    string decoded = Utf8.GetString(bytes);
                    if (decoded.IndexOf('\ufffd') < 0) return decoded;
                }
                catch (ArgumentException) { /* Not a lossless round trip in this encoding. */ }
            }
            return RestoreMixed(original);
        }
        var result = new StringBuilder(text.Length);
        int first = 0;
        bool nonAscii = false;
        for (int i = 0; i <= text.Length; ++i)
        {
            if (i < text.Length && text[i] >= 128) nonAscii = true;
            if (i != text.Length && text[i] is not ('/' or '\\' or '\r' or '\n')) continue;
            if (nonAscii) result.Append(Repair(text.Substring(first, i - first)));
            else result.Append(text, first, i - first);
            if (i != text.Length) result.Append(text[i]);
            nonAscii = false;
            first = i + 1;
        }
        return result.ToString();
    }

    internal static (string Value, string Encoding) Preview(byte[] data, int codePage)
    {
        if (codePage == RepairUtf8)
        {
            var original = Preview(data, 0);
            return (Restore(original.Value), "UTF-8");
        }
        int offset = 0;
        int detected = 0;
        if (data.Length >= 4 && BitConverter.ToUInt32(data, 0) == 0x0000feff) detected = 12000;
        else if (data.Length >= 4 && BitConverter.ToUInt32(data, 0) == 0xfffe0000) detected = 12001;
        else if (data.Length >= 3 && data[0] == 0xef && data[1] == 0xbb && data[2] == 0xbf) detected = 65001;
        else if (data.Length >= 2 && BitConverter.ToUInt16(data, 0) == 0xfeff) detected = 1200;
        else if (data.Length >= 2 && BitConverter.ToUInt16(data, 0) == 0xfffe) detected = 1201;
        if (detected != 0 && (codePage == 0 || codePage == detected))
        {
            codePage = detected;
            offset = codePage switch { 12000 or 12001 => 4, 65001 => 3, _ => 2 };
        }
        if (codePage == 0 && data.Length >= 4 && data.Length % 2 == 0)
        {
            int even = 0, odd = 0;
            int n = Math.Min(data.Length, 4096);
            for (int i = 0; i < n; i += 2)
            {
                if (data[i] == 0) ++even;
                if (data[i + 1] == 0) ++odd;
            }
            if (odd > n / 10 && even * 4 < odd) codePage = 1200;
            if (even > n / 10 && odd * 4 < even) codePage = 1201;
        }
        string value;
        if (codePage == 0)
        {
            try { value = Utf8.GetString(data); codePage = 65001; }
            catch (DecoderFallbackException) { value = Korean.GetString(data); codePage = 949; }
        }
        else value = Strict(codePage).GetString(data, offset, data.Length - offset);
        if (value.IndexOf('\0') >= 0) throw new InvalidDataException();
        return (value, codePage switch
        {
            949 => "한국어 CP949", 1200 => "UTF-16 LE", 1201 => "UTF-16 BE",
            12000 => "UTF-32 LE", 12001 => "UTF-32 BE", _ => Strict(codePage).WebName.ToUpperInvariant()
        });
    }
}
