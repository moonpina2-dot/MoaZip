using System;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace MoaZip.Core;

// The same normalization is used by drag/drop, batch jobs and the CLI.
// A file extension is never enough to prove a volume belongs to a set.
// The corresponding reader checks the directory, ordinals or volume IDs.
internal static class VolumeNames
{
    private static readonly Regex Number = Pattern(@"^(.+)\.(\d{3,8})$");
    private static readonly Regex Zip = Pattern(@"^(.+)\.zx?(\d{2,8})$");
    private static readonly Regex Egg = Pattern(@"^(.+)\.vol(\d{1,8})\.egg$");
    private static readonly Regex Pea = Pattern(@"^(.+)\.(\d{6,8})\.pea$");
    private static readonly Regex Rar = Pattern(@"^(.+)\.part(\d{1,8})\.rar$");
    private static readonly Regex OldRar = Pattern(@"^(.+)\.r(\d{2})$");
    private static readonly Regex Ace = Pattern(@"^(.+)\.c(\d{2,3})$");
    private static readonly Regex Alz = Pattern(@"^(.+)\.a(\d{2})$");
    private static readonly Regex Extension = Pattern(@"\A\.(?:zx?[0-9]{2,8}|[0-9]{3,8})\z");

    private static Regex Pattern(string expression) =>
        new(expression, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.ECMAScript);

    internal static bool ZipPart(string path) => Zip.IsMatch(path) && Ordinal(path) > 0;
    internal static bool VolumeExtension(string extension) =>
        Extension.IsMatch(extension) && Ordinal("file" + extension) > 0 ||
        extension.Length == 5 && AcePart("file" + extension) && Ordinal("file" + extension) is >= 100 and <= 254;
    internal static bool EggPart(string path) => Egg.IsMatch(path);
    internal static bool PeaPart(string path) => Pea.IsMatch(path);
    internal static bool RarPart(string path) => Rar.IsMatch(path) || OldRar.IsMatch(path);
    internal static bool AcePart(string path) => Ace.IsMatch(path);
    internal static bool AlzPart(string path) => Alz.IsMatch(path);
    internal static bool IsPart(string path) =>
        ZipPart(path) || EggPart(path) || AcePart(path) || AlzPart(path) || RarPart(path) || Numbered(path);

    internal static int Ordinal(string path)
    {
        foreach (var regex in new[] { Zip, Egg, Pea, Rar, Ace, Alz, OldRar, Number })
        {
            var match = regex.Match(path);
            if (match.Success) return int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        }
        return -1;
    }

    internal static bool Numbered(string path)
    {
        var m = Number.Match(path);
        if (!m.Success) return false;
        string inner = Path.GetExtension(m.Groups[1].Value).ToLowerInvariant();
        int value = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        if (value == 0) return false;
        return inner is ".moa" or ".zip" or ".7z" or ".zipx" or ".tar" or ".rar" or ".egg" ||
            (m.Groups[2].Length == 3 && value <= 99) ||
            (Path.IsPathRooted(path) && Exists(m.Groups[1].Value + ".001"));
    }

    internal static string First(string path)
    {
        var zip = Zip.Match(path);
        if (zip.Success) return zip.Groups[1].Value +
            (Path.GetExtension(path).StartsWith(".zx", StringComparison.OrdinalIgnoreCase) ? ".zipx" : ".zip");
        var egg = Egg.Match(path);
        if (egg.Success)
        {
            string first = FirstNumber(egg);
            // Some sets use a plain .egg for disk one. The reader also
            // checks both link IDs before accepting any continuation.
            if (!path.Equals(first, StringComparison.OrdinalIgnoreCase) && !Exists(first))
            {
                string plain = egg.Groups[1].Value + ".egg";
                if (Exists(plain)) return plain;
            }
            return first;
        }
        var pea = Pea.Match(path);
        if (pea.Success) return FirstNumber(pea, 6);
        var rar = Rar.Match(path);
        if (rar.Success) return FirstNumber(rar);
        if (OldRar.IsMatch(path)) return Path.ChangeExtension(path, ".rar");
        if (Ace.IsMatch(path)) return Path.ChangeExtension(path, ".ace");
        if (Alz.IsMatch(path))
        {
            // .a01 can be the second ARJ disk or the third ALZ disk.
            string arj = Path.ChangeExtension(path, ".arj");
            if (Ordinal(path) > 0 && Exists(arj))
            {
                if (!Exists(Path.ChangeExtension(path, ".alz"))) return arj;
                using var file = ReadVolumes.OpenFile(path, true);
                if (file.ReadByte() == 0x60 && file.ReadByte() == 0xea) return arj;
            }
            return Path.ChangeExtension(path, ".alz");
        }
        if (Numbered(path)) return FirstNumber(Number.Match(path), 3);
        return path;
    }

    private static string FirstNumber(Match match, int minimum = 1)
    {
        Group number = match.Groups[2];
        if (number.Value[0] == '0' || number.Length <= minimum) return ReplaceNumber(match, 1);
        // vol10.egg can belong to vol1.egg or vol01.egg. Likewise .1000
        // normally starts at .001. Keep explicitly padded names intact.
        for (int width = minimum; width <= number.Length; ++width)
        {
            string candidate = ReplaceNumber(match, 1, width);
            if (Exists(candidate)) return candidate;
        }
        return ReplaceNumber(match, 1, minimum);
    }

    private static string ReplaceNumber(Match match, int i, int width = 0)
    {
        Group n = match.Groups[2];
        return match.Value.Substring(0, n.Index) + i.ToString("D" + (width == 0 ? n.Length : width), CultureInfo.InvariantCulture) +
               match.Value.Substring(n.Index + n.Length);
    }

    internal static string NumberedPart(string first, int i) => ReplaceNumber(Number.Match(first), i);
    internal static string PeaVolume(string first, int i) => ReplaceNumber(Pea.Match(first), i);
    internal static string EggVolume(string first, int i) => EggPart(first) ? ReplaceNumber(Egg.Match(first), i)
        : Path.ChangeExtension(first, ".vol" + i.ToString(CultureInfo.InvariantCulture) + ".egg");

    // When disk one is just "name.egg", use the remaining disks to tell
    // name.vol2.egg from name.vol02.egg. Do not change padding mid-set.
    internal static string EggContinuation(string first, string selected)
    {
        if (EggPart(first)) return first;
        var ordinal = Egg.Match(selected);
        if (ordinal.Success && ordinal.Groups[2].Value[0] == '0') return selected;
        var second = Egg.Match(EggVolume(first, 2));
        for (int width = 1; width <= 8; ++width)
        {
            string candidate = ReplaceNumber(second, 2, width);
            if (Exists(candidate)) return candidate;
        }
        return ordinal.Success ? selected : first;
    }

    // An explicitly padded extension identifies its own series, even if
    // a different sequence (e.g. .z01 next to .z001) has the same stem.
    internal static int ZipPadding(string selected)
    {
        var ordinal = Zip.Match(selected);
        if (!ordinal.Success) return 0;
        string digits = ordinal.Groups[2].Value;
        return digits[0] == '0' ? digits.Length : 0;
    }

    internal static string RarVolume(string first, int i) => Rar.IsMatch(first) ? ReplaceNumber(Rar.Match(first), i)
        : Path.ChangeExtension(first, "." + (char)('r' + (i - 2) / 100) + ((i - 2) % 100).ToString("D2", CultureInfo.InvariantCulture));
    internal static string AceVolume(string first, int disk) =>
        Path.ChangeExtension(first, ".c" + (disk - 1).ToString("D2", CultureInfo.InvariantCulture));
    internal static string AlzVolume(string first, int i) =>
        Path.ChangeExtension(first, "." + (char)('a' + (i - 2) / 100) + ((i - 2) % 100).ToString("D2", CultureInfo.InvariantCulture));
    internal static string ZipVolume(string last, int i, int width = 2) =>
        Path.ChangeExtension(last, (last.EndsWith(".zipx", StringComparison.OrdinalIgnoreCase) ? ".zx" : ".z") +
            i.ToString("D" + width, CultureInfo.InvariantCulture));

    internal static string BaseName(string path)
    {
        string first = First(path);
        foreach (var regex in new[] { Egg, Pea, Rar })
        {
            var match = regex.Match(first);
            if (match.Success) return Path.GetFileName(match.Groups[1].Value);
        }
        if (Numbered(first))
        {
            first = Path.GetFileNameWithoutExtension(first);
            if (Path.GetExtension(first).Length == 0) return first;
        }
        return Path.GetFileNameWithoutExtension(first);
    }

    internal static bool Exists(string path) => File.Exists(Native.ExtendedPath(path));

    internal static IOException Missing(string path) =>
        new($"분할 압축 파일의 조각이 없습니다. {Path.GetFileName(path)} 파일을 같은 폴더에 모아 주세요.");
}
