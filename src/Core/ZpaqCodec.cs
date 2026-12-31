using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace MoaZip.Core;

// Only stream callbacks cross the native boundary. Capture and rethrow I/O
// errors on the managed side after unwinding the decoder and its buffers.
internal static class ZpaqCodec
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Read(IntPtr destination, int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate long Begin(IntPtr name, int nameSize, IntPtr comment, int commentSize, long offset, int segment);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Write(IntPtr buffer, int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int End(long size, long offset);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int Run(Read input, Begin begin, Write write, End end, SafeWaitHandle cancel, int single);

    private static readonly Run? Decompress = Accelerated.Lookup<Run>("MoaZpaq");
    internal static InvalidDataException Invalid() =>
        new("ZPAQ 압축 데이터나 무결성 정보가 올바르지 않습니다. 암호화된 ZPAQ는 지원하지 않습니다.");

    private static byte[] Bytes(IntPtr input, int count)
    {
        if ((uint)count > 65536) throw Invalid();
        byte[] buffer = new byte[count];
        if (count != 0) Marshal.Copy(input, buffer, 0, count);
        return buffer;
    }

    internal static void Scan(Stream input, CancellationToken token, bool single, int codePage,
        Func<string, string, long, int, long> begin, Action<byte[], int>? write, Action<long, long> end)
    {
        if (Decompress == null) throw new InvalidDataException("ZPAQ는 모아집 Windows 배포판으로 열어 주세요.");
        token.ThrowIfCancellationRequested();
        long origin = input.Position;
        var scratch = new byte[65536];
        ExceptionDispatchInfo? error = null;

        int Supply(IntPtr target, int count)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                int n = input.Read(scratch, 0, Math.Min(count, scratch.Length));
                if (n != 0) Marshal.Copy(scratch, 0, target, n);
                return n;
            }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); return -1; }
        }

        long Start(IntPtr name, int n, IntPtr comment, int c, long position, int segment)
        {
            try
            {
                token.ThrowIfCancellationRequested();
                return begin(ArchiveText.Name(Bytes(name, n), 0, n, codePage), Encoding.ASCII.GetString(Bytes(comment, c)),
                    checked(origin + position), segment);
            }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); return -2; }
        }

        int Receive(IntPtr bytes, int length)
        {
            try
            {
                while (length > 0)
                {
                    token.ThrowIfCancellationRequested();
                    int n = Math.Min(length, scratch.Length);
                    if (write != null)
                    {
                        Marshal.Copy(bytes, scratch, 0, n);
                        write(scratch, n);
                    }
                    bytes += n;
                    length -= n;
                }
                return 1;
            }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); return 0; }
        }

        int Finish(long count, long position)
        {
            try { end(count, checked(origin + position)); return 1; }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); return 0; }
        }

        int result = Decompress(Supply, Start, Receive, Finish, token.WaitHandle.SafeWaitHandle, single ? 1 : 0);
        token.ThrowIfCancellationRequested();
        error?.Throw();
        if (result != 1) throw Invalid();
    }
}
