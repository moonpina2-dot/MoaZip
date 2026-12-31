using System;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace MoaZip.Core;

internal sealed partial class BlockArchive
{
    private void ParsePma(BinaryReader reader)
    {
        // PMarc uses level-0 headers and pads CP/M disk records with SUB.
        while (source.Position < source.Length)
        {
            token.ThrowIfCancellationRequested();
            int length = reader.ReadByte();
            if (length == 0)
            {
                while (source.Position < source.Length)
                {
                    if (reader.ReadByte() is not (0 or 26)) throw Invalid();
                    token.ThrowIfCancellationRequested();
                }
                break;
            }
            int check = reader.ReadByte();
            byte[] data = Read(reader, length);
            foreach (byte b in data) check -= b;
            if (length < 23 || (check & 255) != 0 || data[0] != '-' || data[1] != 'p' || data[2] != 'm' ||
                data[4] != '-' || data[18] != 0 || data[19] == 0 || data[19] > length - 22) throw Invalid();
            int method = data[3] - '0';
            if (method is < 0 or > 2) throw new InvalidDataException("이 PMA의 압축 방식은 지원하지 않습니다.");
            string name = ArchiveText.Name(data, 20, data[19], codePage);
            // CP/M writes a separator even when the extension is empty.
            if (name.EndsWith(".", StringComparison.Ordinal)) name = name.Substring(0, name.Length - 1);
            var block = new Block
            {
                Method = method == 0 ? (byte)0 : (byte)12, Hint = (byte)method,
                Arc = true, Packed = BitConverter.ToUInt32(data, 5), Size = BitConverter.ToUInt32(data, 9),
                Crc = BitConverter.ToUInt16(data, 20 + data[19]), Start = source.Position
            };
            var group = new Group();
            groups.Add(group);
            AddFile(group, new Entry { Size = block.Size }, name);
            group.AddBlock(block);
            Skip(reader, block.Packed);
        }
        if (groups.Count == 0) throw Invalid();
    }

    private sealed class PmaStream : DecoderStream
    {
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate UIntPtr Input(IntPtr target, UIntPtr size, IntPtr context);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr Create(int method, Input read, long size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate int DecodeBytes(IntPtr decoder, [Out] byte[] buffer, int size);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate void CloseDecoder(IntPtr decoder);

        private static readonly Create? Open = Accelerated.Lookup<Create>("MoaPmaOpen");
        private static readonly DecodeBytes? Unpack = Accelerated.Lookup<DecodeBytes>("MoaPmaRead");
        private static readonly CloseDecoder? CloseNative = Accelerated.Lookup<CloseDecoder>("MoaPmaFree");

        private readonly Input read;
        private readonly Stream source;
        private readonly byte[] scratch = new byte[65536];
        private readonly CancellationToken token;
        private IntPtr decoder;
        private ExceptionDispatchInfo? error;

        public PmaStream(Stream source, long size, int method, CancellationToken token)
        {
            this.source = source;
            this.token = token;
            read = Supply;
            if (Open == null || Unpack == null || CloseNative == null)
                throw new InvalidDataException("PMA는 모아집 Windows 배포판으로 열어 주세요.");
            decoder = Open(method, read, size);
            if (decoder == IntPtr.Zero) throw Invalid();
        }

        private UIntPtr Supply(IntPtr destination, UIntPtr length, IntPtr _)
        {
            if (error != null) return UIntPtr.Zero;
            try
            {
                token.ThrowIfCancellationRequested();
                int n = source.Read(scratch, 0, (int)Math.Min(length.ToUInt64(), (ulong)scratch.Length));
                if (n > 0) Marshal.Copy(scratch, 0, destination, n);
                return (UIntPtr)(uint)n;
            }
            catch (Exception e) { error = ExceptionDispatchInfo.Capture(e); return UIntPtr.Zero; }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var data = offset == 0 ? buffer : new byte[count];
            int n = Unpack!(decoder, data, count);
            GC.KeepAlive(read);
            error?.Throw();
            if ((uint)n > count) throw Invalid();
            if (offset != 0) Buffer.BlockCopy(data, 0, buffer, offset, n);
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (decoder != IntPtr.Zero)
            {
                CloseNative!(decoder);
                decoder = IntPtr.Zero;
            }
            if (disposing) source.Dispose();
            base.Dispose(disposing);
        }
    }
}
