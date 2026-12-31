using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ICSharpCode.SharpZipLib.Checksum;

namespace MoaZip.Core;

// PEA places independent checks on physical volumes, the logical stream,
// and each object. Use the algorithm recorded at each of the three levels.
internal sealed class PeaChecksum : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Digest(int method, [In, Out] byte[] state, [In, Out] byte[]? data, int count);
    private static readonly Digest? Extended = Accelerated.Lookup<Digest>("MoaPeaChecksum");
    private readonly int kind;
    private readonly HashAlgorithm? hash;
    private readonly Adler32? adler;
    private readonly byte[]? state;
    private uint crc32;
    private ulong crc64 = ulong.MaxValue;

    internal static int Size(int kind) => kind switch
    {
        0 => 0, 1 or 2 => 4, 3 => 8, 16 => 16, 17 or 18 => 20, 19 or 22 or 24 => 32,
        20 or 21 or 23 or 25 => 64,
        >= 48 => throw new InvalidDataException("암호화된 PEA는 지원하지 않습니다."),
        _ => throw new InvalidDataException("이 PEA의 무결성 검사 방식을 지원하지 않습니다.")
    };

    internal PeaChecksum(int kind)
    {
        this.kind = kind;
        _ = Size(kind);
        if (kind == 1) adler = new Adler32();
        hash = kind switch
        {
            16 => MD5.Create(), 17 => RIPEMD160.Create(), 18 => SHA1.Create(),
            19 => SHA256.Create(), 20 => SHA512.Create(), _ => null
        };
        if (kind >= 21)
        {
            state = new byte[512];
            if (Extended?.Invoke(kind, state, null, 0) != 1)
                throw new InvalidDataException("이 PEA는 모아집 Windows 배포판으로 열어 주세요.");
        }
    }

    private static readonly ulong[] Table = Crc64Table();

    private static ulong[] Crc64Table()
    {
        var table = new ulong[256];
        for (int i = 0; i < table.Length; ++i)
        {
            ulong c = (ulong)i << 56;
            for (int k = 0; k < 8; ++k)
                c = (c << 1) ^ ((c >> 63) == 0 ? 0 : 0x42f0e1eba9ea3693UL);
            table[i] = c;
        }
        return table;
    }

    internal void Add(byte[] data, int length)
    {
        if (length == 0 || kind == 0) return;
        if ((uint)length > data.Length) throw new ArgumentOutOfRangeException(nameof(length));
        if (kind == 1) adler!.Update(new ArraySegment<byte>(data, 0, length));
        else if (kind == 2) crc32 = MoaEngine.Deflate.Crc32(crc32, data, length);
        else if (kind == 3)
        {
            for (int i = 0; i < length; ++i) crc64 = Table[(crc64 >> 56) ^ data[i]] ^ (crc64 << 8);
        }
        else if (state != null) Extended!(kind, state, data, length);
        else hash!.TransformBlock(data, 0, length, null, 0);
    }

    internal void Verify(byte[] expected)
    {
        if (kind == 0) return;
        byte[] value;
        if (kind == 1) value = BitConverter.GetBytes((uint)adler!.Value);
        else if (kind == 2) value = BitConverter.GetBytes(crc32);
        else if (kind == 3) value = BitConverter.GetBytes(~crc64);
        else if (state != null)
        {
            value = new byte[Size(kind)];
            Extended!(kind, state, value, -1);
        }
        else
        {
            hash!.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
            value = hash.Hash!;
        }
        if (!value.SequenceEqual(expected)) throw new InvalidDataException("PEA 압축 파일의 무결성 검사에 실패했습니다.");
    }

    public void Dispose() => hash?.Dispose();
}
