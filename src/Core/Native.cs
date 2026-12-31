using System;
using System.IO;
using System.Runtime.InteropServices;

namespace MoaZip.Core;

// 7-Zip SDK's Windows COM ABI. All callbacks preserve HRESULT so exceptions can
// be delivered on the caller's thread after the native operation has unwound.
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

    [DllImport("7z.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    internal static extern int CreateObject(ref Guid cls, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out object result);

    [DllImport("7z.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    internal static extern int GetNumberOfFormats(out uint count);

    [DllImport("7z.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32)]
    internal static extern int GetHandlerProperty2(uint index, uint property, out NativeVariant result);

    [DllImport("ole32.dll", ExactSpelling = true)]
    internal static extern int PropVariantClear(ref NativeVariant value);
}

// PROPVARIANT is 24 bytes in a 64-bit process. Payload types share the same union.
[StructLayout(LayoutKind.Explicit, Size = 24)]
internal struct NativeVariant
{
    [FieldOffset(0)] private ushort type;
    public VarEnum Type { get => (VarEnum)type; set => type = (ushort)value; }
    [FieldOffset(8)] public IntPtr Pointer;
    [FieldOffset(8)] public long Value;
    [FieldOffset(8)] public ulong Unsigned;
    [FieldOffset(8)] public uint UInt32;
    [FieldOffset(8)] public short Bool;
}

[ComImport, Guid("23170F69-40C1-278A-0000-000300030000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeInput
{
    [PreserveSig] int Read(IntPtr data, uint size, IntPtr processed);
    [PreserveSig] int Seek(long offset, SeekOrigin origin, IntPtr position);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000300020000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeOutput
{
    [PreserveSig] int Write(IntPtr data, uint size, IntPtr processed);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000500100000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativePassword
{
    [PreserveSig] int CryptoGetTextPassword(out IntPtr password);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000300010000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeSequentialInput
{
    [PreserveSig] int Read(IntPtr data, uint size, IntPtr processed);
}

[ComImport, Guid("23170F69-40C1-278A-0000-000600030000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface INativeProperties
{
    [PreserveSig] int SetProperties(
        [In, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] names,
        [In, MarshalAs(UnmanagedType.LPArray)] NativeVariant[] values, uint count);
}
