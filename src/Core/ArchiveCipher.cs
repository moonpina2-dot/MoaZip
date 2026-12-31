using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MoaZip.Core;

// WinZip AES and EGG AES/LEA authenticate the complete encrypted payload.
// Verify it against the supplied password before handing any plaintext
// to the format decoder. All reads use the same open, non-writable handles.
internal sealed class ArchiveCipher : Stream
{
    private readonly Stream data;
    private readonly Aes? aes;
    private readonly ICryptoTransform? encrypt;
    private readonly LEA.engine.LeaEngine? lea;
    private readonly byte[] counters;
    private readonly byte[] keyStream;

    internal static ArchiveCipher Open(Stream data, byte[] metadata, int saltSize, bool useLea,
        string password, CancellationToken token, Encoding? legacy)
    {
        byte[] encoded = ArchiveText.Utf8.GetBytes(password);
        try
        {
            try { return new ArchiveCipher(data, metadata, saltSize, useLea, encoded, token); }
            catch (PasswordRequiredException)
            {
                token.ThrowIfCancellationRequested();
                byte[]? local = legacy?.GetBytes(password);
                if (local == null) throw;
                try { return new ArchiveCipher(data, metadata, saltSize, useLea, local, token); }
                finally { Array.Clear(local, 0, local.Length); }
            }
        }
        finally { Array.Clear(encoded, 0, encoded.Length); }
    }

    private ArchiveCipher(Stream data, byte[] metadata, int saltSize, bool useLea, byte[] password, CancellationToken token)
    {
        this.data = data;
        if (saltSize is not (8 or 12 or 16) || metadata.Length != saltSize + 12) throw new InvalidDataException();
        var salt = new byte[saltSize];
        Buffer.BlockCopy(metadata, 0, salt, 0, saltSize);
        using var kdf = new Rfc2898DeriveBytes(password, salt, 1000, HashAlgorithmName.SHA1);
        byte[] key = kdf.GetBytes(saltSize * 2), auth = kdf.GetBytes(saltSize * 2), check = kdf.GetBytes(2);
        try
        {
            if (((check[0] ^ metadata[saltSize]) | (check[1] ^ metadata[1 + saltSize])) != 0)
                throw new PasswordRequiredException();
            using var hmac = new HMACSHA1(auth);
            byte[] buffer = new byte[65536];
            int count;
            while ((count = data.Read(buffer, 0, buffer.Length)) != 0)
            {
                token.ThrowIfCancellationRequested();
                hmac.TransformBlock(buffer, 0, count, null, 0);
            }
            hmac.TransformFinalBlock(buffer, 0, 0);
            int diff = 0;
            var hash = hmac.Hash!;
            for (int i = 0; i < 10; ++i) diff |= hash[i] ^ metadata[saltSize + 2 + i];
            if (diff != 0) throw new InvalidDataException("압축 파일의 암호화된 데이터 인증에 실패했습니다.");
            data.Position = 0;
            if (!useLea)
            {
                aes = Aes.Create();
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                encrypt = aes.CreateEncryptor(key, new byte[16]);
            }
            else
            {
                lea = new LEA.engine.LeaEngine();
                lea.Init(LEA.BlockCipher.Mode.ENCRYPT, key);
            }
            // Batch the platform AES calls for large files. LEA consumes
            // one counter block at a time. Small entries keep small buffers.
            int batch = encrypt?.CanTransformMultipleBlocks == true && data.Length >= 1024
                ? (int)Math.Min(16384, data.Length / 16 * 16) : 16;
            counters = new byte[batch];
            keyStream = new byte[batch];
        }
        finally
        {
            Array.Clear(key, 0, key.Length);
            Array.Clear(auth, 0, auth.Length);
            Array.Clear(check, 0, check.Length);
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        long start = data.Position;
        int length = data.Read(buffer, offset, count);
        for (int done = 0; done < length;)
        {
            long position = start + done;
            int local = (int)(position & 15);
            int take = Math.Min(length - done, counters.Length - local);
            int bytes = (local + take + 15) & ~15;
            // WinZip AES uses little-endian counters starting at 1.
            // EGG LEA uses big-endian counters starting at 0.
            long index = position / 16 + (encrypt == null ? 0 : 1);
            if (encrypt != null)
            {
                for (int block = 0; block < bytes; block += 16, ++index)
                    for (int i = 0; i < 8; ++i) counters[block + i] = (byte)(index >> (8 * i));
                if (encrypt.TransformBlock(counters, 0, bytes, keyStream, 0) != bytes)
                    throw new InvalidDataException("암호화된 블록의 크기가 올바르지 않습니다.");
            }
            else
            {
                for (int i = 0; i < 8; ++i, index >>= 8) counters[15 - i] = (byte)index;
                lea!.ProcessBlock(counters, 0, keyStream, 0);
            }
            for (int i = 0; i < take; ++i) buffer[offset + done + i] ^= keyStream[local + i];
            done += take;
        }
        return length;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => data.Length;
    public override long Position { get => data.Position; set => data.Position = value; }
    public override long Seek(long offset, SeekOrigin origin) => data.Seek(offset, origin);
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            data.Dispose();
            encrypt?.Dispose();
            aes?.Dispose();
            lea?.Reset();
            Array.Clear(keyStream, 0, keyStream.Length);
        }
        base.Dispose(disposing);
    }
}
