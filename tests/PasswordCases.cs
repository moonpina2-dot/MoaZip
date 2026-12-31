using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MoaZip.Core;
using static System.IO.Path;

namespace MoaZip.Tests;

internal static partial class Program
{
    // All samples contain the same file, encrypted with the same text.
    // The byte representation of that text is deliberately different.
    private static void KoreanPasswords(string dir)
    {
        const string password = "테스트용2026!";
        byte[] expected = Encoding.UTF8.GetBytes("한글 테스트" + string.Concat(Enumerable.Repeat("🧳 엽서\n", 5)));
        string output = Directory.CreateDirectory(Combine(dir, "out")).FullName;
        foreach (var (name, content) in PasswordFixtures())
        {
            string path = Combine(dir, name);
            byte[] bytes = Convert.FromBase64String(content);
            File.WriteAllBytes(path, bytes);
            var item = Archives.Open(path, null, default).Entries.Single();
            Require(item.Encrypted && item.Name == "문서.txt", name);
            Expect<PasswordRequiredException>(() => Archives.Extract(path, output, null, true, "틀린 암호", null, default));
            Empty(output);
            Archives.Test(path, password, null, default);
            var preview = Archives.Preview(path, item.Index, password, expected.Length, default);
            Require(preview.SequenceEqual(expected), name);
            string restored = Archives.Extract(path, output, null, true, password, null, default);
            Require(GetFileName(restored) == "문서.txt" && File.ReadAllBytes(restored).SequenceEqual(expected), name);
            File.Delete(restored);
            if (name.EndsWith("-lzma.zip", StringComparison.Ordinal))
            {
                File.WriteAllBytes(Combine(dir, "분할.z01"), bytes.Take(63).ToArray());
                File.WriteAllBytes(Combine(dir, "분할.z02"), bytes.Skip(63).Take(33).ToArray());
                File.WriteAllBytes(Combine(dir, "분할.zip"), bytes.Skip(96).ToArray());
                string part = Combine(dir, "분할.z02");
                Archives.Test(part, password, null, default);
                Require(Archives.Preview(part, 0, password, expected.Length, default).SequenceEqual(expected), name);
            }
            if (!name.StartsWith("aes", StringComparison.Ordinal)) continue;

            // Change only a byte of the encrypted payload.
            int at = name.EndsWith(".egg", StringComparison.Ordinal)
                ? bytes.Length - 5 : FindCentralDirectory(bytes) - 11;
            bytes[at] ^= 1;
            File.WriteAllBytes(path, bytes);
            try
            {
                Archives.Extract(path, output, null, true, password, null, default);
                throw new InvalidOperationException("Unauthenticated result for " + name);
            }
            catch (InvalidDataException) { }
            catch (PasswordRequiredException) { }
            Empty(output);
        }

        static int FindCentralDirectory(byte[] bytes)
        {
            for (int i = bytes.Length - 46; i >= 30; --i)
                if (BitConverter.ToUInt32(bytes, i) == 0x02014b50) return i;
            throw new InvalidOperationException("Invalid ZIP test fixture");
        }
    }

    // Small independently generated vectors. AES ZIPs use pyzipper 0.4,
    // EGG uses Python cryptography with one or two blocks, and the ZIP
    // 2.0 envelopes use an Info-ZIP payload in ZIP, EGG and ALZ containers.
    private static IEnumerable<(string Name, string Data)> PasswordFixtures()
    {
        yield return ("aes192-cp949-lzma.zip",
            "UEsDBD8AAwhjAA+Jn10AAAAATAAAAEwAAAAKAAsA66y47IScLnR4dAGZBwACAEFFAg4AnHXLXUHJapzKkZbUXRWJ1ERtsLbsk0" +
            "s4y9vGymfisS6vEcLn/gKikT+Sohv9nFxaohobh4FUN515IUsjze6RBucvtiAOdqfUPKwYyVBLAQI/Az8AAwhjAA+Jn10AAAAA" +
            "TAAAAEwAAAAKAAsAAAAAAAAAAACAAQAAAADrrLjshJwudHh0AZkHAAIAQUUCDgBQSwUGAAAAAAEAAQBDAAAAfwAAAAAA");
        yield return ("aes128-cp949.egg",
            "RUdHQQABZAAAAAAAAAAiguII45CFCgAAAABMAAAAAAAAAKyRhQoACgDrrLjshJwudHh0C5WGLAAJAAAAAAAAAAAAAA9H0QgAFQ" +
            "ABAAECAwQFBgfkm24ESL2MijS+4SAiguIIEwy1AgEATAAAACIAAADkk0CxIoLiCMmqZ5y7nSeGfbB7JKMSSt+GNmvAi2Oko0Ft" +
            "KiR5RNEcrfUiguII");
        yield return ("aes256-utf8-multi.egg",
            "RUdHQQABZAAAAAAAAAAiguII45CFCgAAAABMAAAAAAAAAKyRhQoACgDrrLjshJwudHh0C5WGLAAJAAAAAAAAAAAAAA9H0QgAHQ" +
            "ACAAECAwQFBgcICQoLDA0OD7EnisDuI4xa2DJ0TyKC4ggTDLUCAAAQAAAAEAAAAAniosoiguII/yvDgC6/dohvUJQOzr0bBBMM" +
            "tQIBADwAAAASAAAAvezAsCKC4ggduG9mEuW2M5Tyh5DT/j6+vfgiguII");
        yield return ("aes128-cp949.zip",
            "UEsDBBQAAQhjAIiIn10AAAAANgAAAEwAAAAKAAsA66y47IScLnR4dAGZBwACAEFFAQgAGeV1gPCviQipW06PxaQ8mQKeLeSRQ0" +
            "tlnYrdENR505I/PzDyVN4EcvCztXzSJCjKrQZsfcxjUEsBAhQDFAABCGMAiIifXQAAAAA2AAAATAAAAAoACwAAAAAAAAAAAIAB" +
            "AAAAAOusuOyEnC50eHQBmQcAAgBBRQEIAFBLBQYAAAAAAQABAEMAAABpAAAAAAA=");
        yield return ("aes192-utf8.zip",
            "UEsDBBQAAQhjAIiIn10AAAAAOgAAAEwAAAAKAAsA66y47IScLnR4dAGZBwACAEFFAggAKUP2SPI2DTZnt4OPA8mkP+QwBsLCAu" +
            "i8P7axLN8DvAoR23rG39aEPael+YAvsCmCvdm0yVlhfrnL7FBLAQIUAxQAAQhjAIiIn10AAAAAOgAAAEwAAAAKAAsAAAAAAAAA" +
            "AACAAQAAAADrrLjshJwudHh0AZkHAAIAQUUCCABQSwUGAAAAAAEAAQBDAAAAbQAAAAAA");
        yield return ("aes256-cp949.zip",
            "UEsDBBQAAQhjAIiIn10AAAAAPgAAAEwAAAAKAAsA66y47IScLnR4dAGZBwACAEFFAwgASMuxeXpYtSyuKZocT65HIAIpQclyAG" +
            "7SGr+lD1KT00Kz31S2uAa0yLM5vroF7x8U2ug2Jcz56KUJzIiUrnNQSwECFAMUAAEIYwCIiJ9dAAAAAD4AAABMAAAACgALAAAA" +
            "AAAAAAAAgAEAAAAA66y47IScLnR4dAGZBwACAEFFAwgAUEsFBgAAAAABAAEAQwAAAHEAAAAAAA==");
        yield return ("classic-cp949.zip",
            "UEsDBAoACQAAAMSIn13kk0CxWAAAAEwAAAAKAAAA66y47IScLnR4dBOhNQhnQLvXhOcdy8ja963pVUy8DjhODyDUgAVEpKW1J4" +
            "VFVU49tbFkCSgI7T903jrYZjiJk9tEICl+P8ANSkCMh5JR3UYqKB64taQRcIv4rKqCpHHXUpJQSwcI5JNAsVgAAABMAAAAUEsB" +
            "Ah4DCgAJAAAAxIifXeSTQLFYAAAATAAAAAoAAAAAAAAAAAAAAP+BAAAAAOusuOyEnC50eHRQSwUGAAAAAAEAAQA4AAAAkAAAAA" +
            "AA");
        yield return ("classic-utf8.zip",
            "UEsDBAoACQAAAMSIn13kk0CxWAAAAEwAAAAKAAAA66y47IScLnR4dABXU9Pton78igeDVVg3BOi6CCzPSP1/YPAHqOeohKM8yu" +
            "DGlxZ5ATAbsJ7zavVTaG7ZpWuxeWxJkZ/2sNCLWzhsC22rPbsetuww2uBqlL1aNN4TomqvVh9QSwcI5JNAsVgAAABMAAAAUEsB" +
            "Ah4DCgAJAAAAxIifXeSTQLFYAAAATAAAAAoAAAAAAAAAAAAAAP+BAAAAAOusuOyEnC50eHRQSwUGAAAAAAEAAQA4AAAAkAAAAA" +
            "AA");
        yield return ("classic-cp949.egg",
            "RUdHQQABZAAAAAAAAAAiguII45CFCgAAAABMAAAAAAAAAKyRhQoACgDrrLjshJwudHh0C5WGLAAJAAAAAAAAAAAAAA9H0QgAEQ" +
            "AAE6E1CGdAu9eE5x3LAADEiCKC4ggTDLUCAABMAAAATAAAAOSTQLEiguIIyNr3relVTLwOOE4PINSABUSkpbUnhUVVTj21sWQJ" +
            "KAjtP3TeOthmOImT20QgKX4/wA1KQIyHklHdRiooHri1pBFwi/isqoKkcddSkiKC4gg=");
        yield return ("classic-utf8.egg",
            "RUdHQQABZAAAAAAAAAAiguII45CFCgAAAABMAAAAAAAAAKyRhQoACgDrrLjshJwudHh0C5WGLAAJAAAAAAAAAAAAAA9H0QgAEQ" +
            "AAAFdT0+2ifvyKB4NVAADEiCKC4ggTDLUCAABMAAAATAAAAOSTQLEiguIIWDcE6LoILM9I/X9g8Aeo56iEozzK4MaXFnkBMBuw" +
            "nvNq9VNobtmla7F5bEmRn/aw0ItbOGwLbas9ux627DDa4GqUvVo03hOiaq9WHyKC4gg=");
        yield return ("classic-cp949.alz",
            "QUxaAQoAAABCTFoBCAAgxIifXUkAAADkk0CxTAAAAEwAAAC5rrytLnR4dBOhNQhnQLvXhOcdy8ja963pVUy8DjhODyDUgAVEpK" +
            "W1J4VFVU49tbFkCSgI7T903jrYZjiJk9tEICl+P8ANSkCMh5JR3UYqKB64taQRcIv4rKqCpHHXUpJDTFoBAAAAAAAAAABDTFoC");
        yield return ("classic-utf8.alz",
            "QUxaAQoAAABCTFoBCAAgxIifXUkAAADkk0CxTAAAAEwAAAC5rrytLnR4dABXU9Pton78igeDVVg3BOi6CCzPSP1/YPAHqOeohK" +
            "M8yuDGlxZ5ATAbsJ7zavVTaG7ZpWuxeWxJkZ/2sNCLWzhsC22rPbsetuww2uBqlL1aNN4TomqvVh9DTFoBAAAAAAAAAABDTFoC");
    }
}
