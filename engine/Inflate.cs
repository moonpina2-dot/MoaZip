using System;
using System.IO;
using System.Runtime.InteropServices;

namespace MoaEngine;

/// <summary>One reusable raw DEFLATE decoder for a single worker.</summary>
internal sealed class Inflate : IDisposable
{
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;

    [DllImport("libdeflate.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern IntPtr libdeflate_alloc_decompressor();

    [DllImport("libdeflate.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern void libdeflate_free_decompressor(IntPtr decoder);

    [DllImport("libdeflate.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern int libdeflate_deflate_decompress_ex(IntPtr decoder, byte[] source, UIntPtr length,
        [Out] byte[] destination, UIntPtr capacity, out UIntPtr consumed, IntPtr actualOutput);

    private IntPtr decoder;

    public void Decompress(byte[] packed, int packedSize, byte[] output, int size)
    {
        if (packedSize <= 0 || packedSize > packed.Length || size <= 0 || size > output.Length ||
            ReferenceEquals(output, packed)) throw new InvalidDataException("압축된 데이터의 크기가 올바르지 않습니다.");
        if (decoder == IntPtr.Zero)
        {
            decoder = libdeflate_alloc_decompressor();
            if (decoder == IntPtr.Zero) throw new OutOfMemoryException();
        }
        // A null actual-output pointer requires an exact decoded byte count.
        int status = libdeflate_deflate_decompress_ex(decoder, packed, (UIntPtr)(uint)packedSize,
            output, (UIntPtr)(uint)size, out var consumed, IntPtr.Zero);
        if (status != 0 || consumed.ToUInt64() != (ulong)packedSize)
            throw new InvalidDataException("압축 데이터가 손상되었거나 길이가 다릅니다.");
    }

    public void Dispose()
    {
        if (decoder == IntPtr.Zero) return;
        libdeflate_free_decompressor(decoder);
        decoder = IntPtr.Zero;
    }
}
