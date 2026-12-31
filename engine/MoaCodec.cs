using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MoaEngine;

// MOA v1 uses independently decodable Zstandard frames and a seekable end index.
internal static class MoaCodec
{
    internal static readonly byte[] Magic = { 0x4d, 0x4f, 0x41, 0x1a, 1, 0, 13, 10 };
    internal const uint End = 0x21414f4d;
    internal const int MaxBlock = 8 * 1024 * 1024;
    internal const int MaxIndex = 64 * 1024 * 1024;
    internal const int MaxFiles = 1_000_000;
    internal const int MaxBlocks = 2_000_000;
    internal const int MaxName = 4 * 32767;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern UIntPtr ZSTD_compressBound(UIntPtr length);
    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern UIntPtr ZSTD_compress([Out] byte[] target, UIntPtr capacity, byte[] source, UIntPtr length, int level);
    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern UIntPtr ZSTD_decompress([Out] byte[] target, UIntPtr capacity, byte[] source, UIntPtr length);
    [DllImport("libzstd.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern uint ZSTD_isError(UIntPtr code);

    internal static byte[] BufferFor(int length) => new byte[checked((int)ZSTD_compressBound((UIntPtr)(uint)length).ToUInt64())];

    internal static int Encode(byte[] input, int raw, byte[] target, int level)
    {
        if (level == 0) return raw;
        var result = ZSTD_compress(target, (UIntPtr)(uint)target.Length, input, (UIntPtr)(uint)raw, level);
        if (ZSTD_isError(result) != 0) throw new IOException("Zstandard 압축을 완료할 수 없습니다.");
        return Math.Min(raw, checked((int)result.ToUInt64()));
    }

    internal static void ReadExactly(Stream source, byte[] target, int count, CancellationToken token)
    {
        int offset = 0;
        while (offset < count)
        {
            token.ThrowIfCancellationRequested();
            int n = source.Read(target, offset, count - offset);
            if (n == 0) throw new InvalidDataException("MOA 파일의 일부가 누락되었습니다.");
            offset += n;
        }
    }

    internal static void Decode(Stream source, byte[] packed, byte[] output, int length, int raw, uint crc, CancellationToken token)
    {
        if (length <= 0 || length > raw || raw > output.Length || length > packed.Length)
            throw new InvalidDataException("MOA 블록 크기가 잘못되었습니다.");
        ReadExactly(source, length == raw ? output : packed, length, token);
        if (length != raw)
        {
            var result = ZSTD_decompress(output, (UIntPtr)(uint)raw, packed, (UIntPtr)(uint)length);
            if (result.ToUInt64() != (ulong)raw) throw new InvalidDataException("MOA 압축 데이터가 손상되었습니다.");
        }
        if (Deflate.Crc32(0, output, raw) != crc) throw new InvalidDataException("MOA 데이터 무결성 검사에 실패했습니다.");
    }
}
