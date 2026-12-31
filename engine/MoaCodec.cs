using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;

namespace MoaEngine;

// MOA v1 uses Zstandard. V2 keeps the same index and uses the Windows
// compression API in buffer mode. Both formats have seekable data blocks.
internal static class MoaCodec
{
    internal static readonly byte[] Magic = { 0x4d, 0x4f, 0x41, 0x1a, 1, 0, 13, 10 };
    internal static readonly byte[] TurboMagic = { 0x4d, 0x4f, 0x41, 0x1a, 2, 0, 13, 10 };
    internal const uint End = 0x21414f4d;
    internal const int MaxBlock = 8 * 1024 * 1024;
    internal const int MaxIndex = 64 * 1024 * 1024;
    internal const int MaxFiles = 1_000_000;
    internal const int MaxBlocks = 2_000_000;
    internal const int MaxName = 4 * 32767;
    internal static readonly UTF8Encoding Utf8 = new(false, true);

    private const uint XpressHuff = 4;
    [DllImport("cabinet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CreateCompressor(uint algorithm, IntPtr allocator, out IntPtr compressor);
    [DllImport("cabinet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CreateDecompressor(uint algorithm, IntPtr allocator, out IntPtr decompressor);
    [DllImport("cabinet.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseCompressor(IntPtr compressor);
    [DllImport("cabinet.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool CloseDecompressor(IntPtr decompressor);
    [DllImport("cabinet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool Compress(IntPtr compressor, byte[] input, UIntPtr size, [Out] byte[] output,
        UIntPtr capacity, out UIntPtr stored);
    [DllImport("cabinet.dll", ExactSpelling = true, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool Decompress(IntPtr decompressor, byte[] input, UIntPtr size, [Out] byte[] output,
        UIntPtr capacity, out UIntPtr restored);

    internal static byte[] BufferFor(int length) => new byte[length];

    internal static int Encode(byte[] input, int raw, byte[] target, int level)
    {
        if (level == 0 || raw < 32) return raw;
        if (level != 1) return EncodeZstd(input, raw, target, level);
        if (!CreateCompressor(XpressHuff, IntPtr.Zero, out var codec))
            throw new IOException("Windows 압축 기능을 초기화하지 못했습니다.");
        try
        {
            if (Compress(codec, input, (UIntPtr)(uint)raw, target, (UIntPtr)(uint)raw, out var size))
                return Math.Min(raw, checked((int)size.ToUInt64()));
            if (Marshal.GetLastWin32Error() == 122) return raw; // No savings.
            throw new IOException("Windows 초고속 압축에 실패했습니다.");
        }
        finally { CloseCompressor(codec); }
    }

    // The fast path never needs to load a managed compatibility codec.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int EncodeZstd(byte[] input, int raw, byte[] target, int level)
    {
        using var codec = new ZstdSharp.Compressor(level);
        return codec.TryWrap(input, 0, raw, target, 0, raw, out int stored) ? stored : raw;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool DecodeZstd(byte[] packed, int length, byte[] output, int raw)
    {
        try
        {
            using var codec = new ZstdSharp.Decompressor();
            return codec.Unwrap(packed, 0, length, output, 0, raw) == raw;
        }
        catch (ZstdSharp.ZstdException) { return false; }
    }

    private static bool DecodeTurbo(byte[] packed, int length, byte[] output, int raw)
    {
        if (!CreateDecompressor(XpressHuff, IntPtr.Zero, out var codec))
            throw new IOException("Windows 압축 기능을 초기화하지 못했습니다.");
        try
        {
            return Decompress(codec, packed, (UIntPtr)(uint)length, output, (UIntPtr)(uint)raw, out var decoded) &&
                decoded.ToUInt64() == (ulong)raw;
        }
        finally { CloseDecompressor(codec); }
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

    internal static void Decode(Stream source, byte[] packed, byte[] output, int length, int raw, uint crc, bool turbo, CancellationToken token, bool readBack = false)
    {
        if (length <= 0 || length > raw || raw > output.Length || length > packed.Length)
            throw new InvalidDataException("MOA 블록 크기가 잘못되었습니다.");
        ReadExactly(source, length == raw ? output : packed, length, token);
        if (length != raw)
        {
            if (!(turbo ? DecodeTurbo(packed, length, output, raw) : DecodeZstd(packed, length, output, raw)))
                throw new InvalidDataException("MOA 압축 데이터가 손상되었습니다.");
        }
        if (!readBack && Deflate.Crc32(0, output, raw) != crc) throw new InvalidDataException("MOA 데이터 무결성 검사에 실패했습니다.");
    }
}
