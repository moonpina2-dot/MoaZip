using System;

namespace MoaZip.Core;

internal static class Native
{
    // Prefix only absolute, already normalized Win32 paths so deeply nested
    // items also work on machines where LongPathsEnabled is still off.
    internal static string ExtendedPath(string absolute)
    {
        if (absolute.StartsWith(@"\\?\", StringComparison.Ordinal)) return absolute;
        if (absolute.StartsWith(@"\\", StringComparison.Ordinal)) return @"\\?\UNC\" + absolute.Substring(2);
        return @"\\?\" + absolute;
    }
}
