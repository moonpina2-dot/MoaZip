using System;
using System.IO;
using System.Threading;

namespace MoaEngine;

/// <summary>Checks each sequential write range on the staging handle before publication.</summary>
public static class VerifiedOutput
{
    public static FileStream Open(string path, FileMode mode, CancellationToken token) =>
        new CheckedFile(path, mode, token);

    // Synchronous output only. A seek closes the previous range, so rewriting
    // the 7z signature verifies both the initial payload and the final header.
    private sealed class CheckedFile(string path, FileMode mode, CancellationToken token)
        : FileStream(path, mode, FileAccess.ReadWrite, FileShare.None, 65536)
    {
        [ThreadStatic] private static byte[]? scratch;
        private long written;
        private uint expected;

        public override void Write(byte[] buffer, int offset, int count)
        {
            token.ThrowIfCancellationRequested();
            uint next = Deflate.Crc32(expected, buffer, offset, count);
            base.Write(buffer, offset, count);
            expected = next;
            written += count;
        }

        public override void WriteByte(byte value) => Write(new[] { value }, 0, 1);

        private void Verify()
        {
            if (written == 0 || token.IsCancellationRequested) return;
            long remaining = written;
            written = 0;
            base.Flush();
            base.Seek(-remaining, SeekOrigin.Current);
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
            if (expected != actual)
                throw new InvalidDataException("저장한 데이터가 원래 출력과 달라 작업을 중단했습니다.");
            expected = 0;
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
