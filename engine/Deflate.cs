using System;
using System.Runtime.InteropServices;

namespace MoaEngine;

// libdeflate operates on whole buffers. Pin disjoint regions of the batch for
// the duration of each native call, without copying or allocating per file.
internal static unsafe class Deflate
{
    private const DllImportSearchPath Search = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;

    [DllImport("libdeflate.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern uint libdeflate_crc32(uint crc, byte* data, UIntPtr length);

    [DllImport("libdeflate.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern IntPtr libdeflate_alloc_compressor(int level);

    [DllImport("libdeflate.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    internal static extern void libdeflate_free_compressor(IntPtr compressor);

    [DllImport("libdeflate.dll", CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    [DefaultDllImportSearchPaths(Search)]
    private static extern UIntPtr libdeflate_deflate_compress(IntPtr compressor, byte* source,
        UIntPtr length, byte* destination, UIntPtr capacity);

    internal static IntPtr NewCompressor()
    {
        IntPtr result = libdeflate_alloc_compressor(1);
        return result == IntPtr.Zero ? throw new OutOfMemoryException() : result;
    }

    internal static uint Crc32(uint crc, byte[] data, int count) => Crc32(crc, data, 0, count);

    internal static uint Crc32(uint crc, byte[] data, int offset, int count)
    {
        if (count < 0 || offset < 0 || offset > data.Length - count)
            throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return crc;
        fixed (byte* ptr = &data[offset]) return libdeflate_crc32(crc, ptr, (UIntPtr)(uint)count);
    }

    internal static int Compress(IntPtr compressor, byte[] source, byte[] destination, int offset, int count)
    {
        if (count <= 0 || offset < 0 || offset > source.Length - count || offset > destination.Length - count)
            throw new ArgumentOutOfRangeException(nameof(count));
        // A zero return means the stream couldn't get smaller. Store it as Copy.
        fixed (byte* input = &source[offset], output = &destination[offset])
            return (int)libdeflate_deflate_compress(compressor, input, (UIntPtr)(uint)count,
                output, (UIntPtr)(uint)(count - 1)).ToUInt32();
    }
}
