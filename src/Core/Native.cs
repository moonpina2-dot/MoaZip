using System;
using System.IO;
using System.Threading;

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

    // A file indexer can hold a just-written file without delete sharing.
    // Retry only the same non-overwriting move, for at most 825 ms.
    internal static void MoveFresh(string source, string target, CancellationToken token, bool directory = false)
    {
        for (int attempt = 0; ; ++attempt)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (directory) Directory.Move(source, target);
                else File.Move(source, target);
                return;
            }
            catch (Exception ex) when (attempt < 9 && ex is IOException or UnauthorizedAccessException &&
                (ex.HResult & 65535) is 5 or 32 or 33 && !File.Exists(target) && !Directory.Exists(target))
            {
                if (token.WaitHandle.WaitOne(15 << Math.Min(attempt, 3))) token.ThrowIfCancellationRequested();
            }
        }
    }
}
