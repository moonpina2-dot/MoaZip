using System;
using System.IO;
using System.Collections.Generic;
using System.Threading;

namespace MoaEngine;

/// <summary>Checks each sequential write range on the staging handle before publication.</summary>
public static class VerifiedOutput
{
    public static FileStream Open(string path, FileMode mode, CancellationToken token) =>
        new CheckedFile(path, mode, token);

    // Use a member's archive CRC (or a worker's compressed CRC) directly
    // during readback. A memory preview or a split stream checks bytes itself.
    internal static bool Expect(Stream? output, long count, uint crc)
    {
        if (output is not CheckedFile file || count < 65536) return false;
        file.Expect(count, crc);
        return true;
    }

    // Synchronous output only. A seek closes the previous range, so rewriting
    // the 7z signature verifies both the initial payload and the final header.
    private sealed class CheckedFile(string path, FileMode mode, CancellationToken token)
        : FileStream(path, mode, FileAccess.ReadWrite, FileShare.None, 65536)
    {
        [ThreadStatic] private static byte[]? scratch;
        private long written;
        private uint expected;
        private long start, pending;
        private List<(long Length, uint Crc)>? ranges;

        internal void Expect(long count, uint crc)
        {
            if (pending != 0) throw new IOException("저장 범위가 맞지 않습니다.");
            ranges ??= new List<(long, uint)>();
            if (written > start) ranges.Add((written - start, expected));
            ranges.Add((count, crc));
            expected = 0;
            pending = count;
            start = checked(written + count);
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            if (pending != 0)
            {
                if (count > pending) throw new IOException("저장 범위를 초과했습니다.");
                pending -= count;
            }
            else expected = Deflate.Crc32(expected, buffer, offset, count);
            base.Write(buffer, offset, count);
            written += count;
        }

        public override void WriteByte(byte value) => Write(new[] { value }, 0, 1);

        private void Verify()
        {
            if (written == 0 || token.IsCancellationRequested) return;
            long size = written;
            written = 0;
            if (pending != 0) throw new InvalidDataException("저장한 파일이 예상보다 짧습니다.");
            base.Flush();
            base.Seek(-size, SeekOrigin.Current);
            if (ranges != null)
            {
                foreach (var range in ranges) VerifyRange(range.Length, range.Crc);
                ranges.Clear();
            }
            if (size > start) VerifyRange(size - start, expected);
            start = 0;
            expected = 0;
        }

        private void VerifyRange(long remaining, uint target)
        {
            byte[] buffer = scratch ??= new byte[256 * 1024];
            uint actual = 0;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int n = base.Read(buffer, 0, (int)Math.Min(remaining, buffer.Length));
                if (n <= 0) throw new IOException("저장한 파일을 끝까지 읽지 못했습니다.");
                actual = Deflate.Crc32(actual, buffer, n);
                remaining -= n;
            }
            if (target != actual)
                throw new InvalidDataException("저장한 데이터가 원래 출력과 달라 작업을 중단했습니다.");
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Verify();
            return base.Seek(offset, origin);
        }

        public override long Position
        {
            get => base.Position;
            set { Verify(); base.Position = value; }
        }

        protected override void Dispose(bool disposing)
        {
            try { if (disposing) Verify(); }
            finally { base.Dispose(disposing); }
        }
    }
}
