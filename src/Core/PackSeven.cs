using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using MoaEngine;
using SharpCompress.Compressors.LZMA;
using Header = MoaEngine.SevenZipWriter.Header;

namespace MoaZip.Core;

public static partial class Archives
{
    // Standard modes use one solid LZMA stream, or Copy for the store setting.
    // The file table and start header are shared with the independent turbo writer.
    private static void PackSeven(Stream output, IReadOnlyList<SourceItem> items, PackLevel level,
        string? password, PackInput source, CancellationToken token)
    {
        long start = output.Position;
        output.Write(new byte[32], 0, 32);
        var checksums = new List<uint>();
        byte[]? lzma = null, dataEncryption = null;
        long compressedLength;
        using (var cipher = password == null || source.Total == 0 ? null : new PackCipher(output, password, token))
        {
            dataEncryption = cipher?.Properties;
            using var counter = new PackCounter(cipher?.Stream ?? output);
            using var buffer = new BufferedStream(counter, 65536);
            using (var encoder = level == PackLevel.Store || source.Total == 0 ? null :
                LzmaStream.Create(PackLzmaSettings(level, source.Total), false, buffer))
            {
                lzma = encoder?.Properties;
                foreach (var item in items)
                {
                    uint crc = source.Copy(item, (Stream?)encoder ?? buffer, true);
                    if (item.Size > 0) checksums.Add(crc);
                }
            }
            buffer.Flush();
            compressedLength = counter.Length;
        }

        token.ThrowIfCancellationRequested();
        long dataLength = output.Position - start - 32;
        long headerStart = output.Position;
        uint headerCrc;
        int headerLength;
        byte[]? headerEncryption;
        using (var cipher = password == null ? null : new PackCipher(output, password, token))
        {
            headerEncryption = cipher?.Properties;
            var h = new Header(cipher?.Stream ?? output, token);
            h.Byte(0x01); // Header
            if (checksums.Count != 0)
            {
                h.Byte(0x04); // MainStreamsInfo
                PackFolder(h, 0, dataLength, compressedLength, source.Total, dataEncryption, lzma);
                h.Byte(0); // End UnPackInfo
                h.Byte(0x08); // SubStreamsInfo
                if (checksums.Count > 1)
                {
                    h.Byte(0x0D); h.Number(checksums.Count);
                    h.Byte(0x09); // The last stream size is implicit.
                    int left = checksums.Count;
                    foreach (var item in items)
                    {
                        if (item.Size == 0) continue;
                        if (--left == 0) break;
                        h.Number(item.Size);
                    }
                }
                h.Byte(0x0A); h.Byte(1);
                foreach (uint crc in checksums) h.UInt32(crc);
                h.Byte(0); // End SubStreamsInfo
                h.Byte(0); // End MainStreamsInfo
            }
            SevenZipWriter.WriteFilesInfo(h, items);
            headerCrc = h.Flush();
            headerLength = h.Length;
        }

        if (headerEncryption != null)
        {
            // Only this decoder description is visible before entering a password.
            long stored = output.Position - headerStart;
            headerStart = output.Position;
            var descriptor = new Header(output, token);
            descriptor.Byte(0x17); // EncodedHeader
            PackFolder(descriptor, dataLength, stored, headerLength, headerLength, headerEncryption, null);
            descriptor.Byte(0x0A); descriptor.Byte(1); descriptor.UInt32(headerCrc);
            descriptor.Byte(0); descriptor.Byte(0);
            headerCrc = descriptor.Flush();
        }
        SevenZipWriter.WriteSignature(output, start, headerStart, headerCrc);
    }

    private static LzmaEncoderProperties PackLzmaSettings(PackLevel level, long size)
    {
        var (max, fastBytes) = level switch
        {
            PackLevel.Fast => (1 << 20, 16),
            PackLevel.Normal => (4 << 20, 32),
            PackLevel.Maximum => (16 << 20, 64),
            _ => throw new ArgumentOutOfRangeException(nameof(level))
        };
        int dictionary = 1 << 16;
        while (dictionary < max && dictionary < size) dictionary <<= 1;
        return new LzmaEncoderProperties(false, dictionary, fastBytes);
    }

    private static void PackFolder(Header h, long offset, long stored, long compressed, long original,
        byte[]? encryption, byte[]? lzma)
    {
        h.Byte(0x06); h.Number(offset); h.Number(1); // PackInfo, one input
        h.Byte(0x09); h.Number(stored); h.Byte(0);
        h.Byte(0x07); h.Byte(0x0B); h.Number(1); h.Byte(0); // UnPackInfo, one inline folder
        bool chain = encryption != null && lzma != null;
        h.Number(chain ? 2 : 1);
        if (encryption != null)
        {
            h.Byte(0x24); h.Byte(0x06); h.Byte(0xF1); h.Byte(0x07); h.Byte(0x01); // 7zAES
            h.Number(encryption.Length);
            foreach (var value in encryption) h.Byte(value);
        }
        if (lzma != null)
        {
            h.Byte(0x23); h.Byte(0x03); h.Byte(0x01); h.Byte(0x01); // LZMA
            h.Number(lzma.Length);
            foreach (var value in lzma) h.Byte(value);
        }
        else if (encryption == null)
        {
            h.Byte(1); h.Byte(0); // Copy
        }
        if (chain) { h.Number(1); h.Number(0); } // LZMA receives the AES output.
        h.Byte(0x0C);
        if (chain) h.Number(compressed);
        h.Number(original);
    }

    // Count compressed plaintext bytes before AES block padding.
    private sealed class PackCounter(Stream destination) : Stream
    {
        private long length;
        public override void Write(byte[] buffer, int offset, int count)
        {
            destination.Write(buffer, offset, count);
            length += count;
        }
        public override long Length => length;
        public override long Position { get => length; set => throw new NotSupportedException(); }
        public override bool CanWrite => true;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override void Flush() => destination.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    // Standard 7zAES properties and key derivation. The framework provides
    // the random bytes, SHA-256, AES-256/CBC and zero padding.
    private sealed class PackCipher : IDisposable
    {
        private const int CyclesPower = 19;
        internal readonly byte[] Properties = new byte[34];
        private readonly ICryptoTransform transform;
        internal readonly CryptoStream Stream;

        internal PackCipher(Stream output, string password, CancellationToken token)
        {
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(Properties);
            Properties[0] = 0xC0 | CyclesPower;
            Properties[1] = 0xFF; // 16-byte salt, then 16-byte IV
            var iv = new byte[16];
            Buffer.BlockCopy(Properties, 18, iv, 0, iv.Length);
            using var aes = Aes.Create();
            aes.Mode = CipherMode.CBC;
            aes.Padding = PaddingMode.Zeros;
            byte[] key = DeriveKey(password, token);
            try { transform = aes.CreateEncryptor(key, iv); }
            finally { Array.Clear(key, 0, key.Length); }
            Stream = new CryptoStream(output, transform, CryptoStreamMode.Write, true);
        }

        private byte[] DeriveKey(string password, CancellationToken token)
        {
            // SHA-256 covers the concatenated salt, UTF-16LE password and
            // little-endian 64-bit counter for each round in the 7z format.
            int record = checked(16 + Encoding.Unicode.GetByteCount(password) + 8);
            int batch = Math.Max(1, Math.Min(256, 65536 / record));
            var bytes = new byte[batch * record];
            using var hash = SHA256.Create();
            try
            {
                for (int i = 0; i < batch; i++)
                {
                    Buffer.BlockCopy(Properties, 2, bytes, i * record, 16);
                    Encoding.Unicode.GetBytes(password, 0, password.Length, bytes, i * record + 16);
                }
                const int rounds = 1 << CyclesPower;
                for (int first = 0; first < rounds; first += batch)
                {
                    token.ThrowIfCancellationRequested();
                    int count = Math.Min(batch, rounds - first);
                    for (int i = 0; i < count; i++)
                    {
                        int offset = (i + 1) * record - 8;
                        int value = first + i;
                        bytes[offset] = (byte)value;
                        bytes[offset + 1] = (byte)(value >> 8);
                        bytes[offset + 2] = (byte)(value >> 16);
                    }
                    hash.TransformBlock(bytes, 0, count * record, null, 0);
                }
                hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                return hash.Hash!;
            }
            finally { Array.Clear(bytes, 0, bytes.Length); }
        }

        public void Dispose()
        {
            try { Stream.Dispose(); }
            finally { transform.Dispose(); }
        }
    }
}
