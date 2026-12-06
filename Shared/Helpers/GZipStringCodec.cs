using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Shared.Helpers
{
    /// <summary>
    /// Length-prefixed Base64+GZip UTF-8 string codec safe under .NET 6-10 CoreCLR
    /// (loops <see cref="Stream.Read(byte[], int, int)"/> instead of assuming a single call fills the buffer).
    /// </summary>
    public static class GZipStringCodec
    {
        public const int MaxDecompressedBytes = 16 * 1024 * 1024;

        public static void ReadExact(Stream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read == 0)
                    throw new EndOfStreamException($"Unexpected EOF while reading stream ({offset}/{buffer.Length} bytes).");
                offset += read;
            }
        }

        public static string CompressString(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;

            byte[] buffer = Encoding.UTF8.GetBytes(text);
            using (var memoryStream = new MemoryStream())
            {
                using (var gZipStream = new GZipStream(memoryStream, CompressionMode.Compress, true))
                {
                    gZipStream.Write(buffer, 0, buffer.Length);
                }

                int compressedLength = (int)memoryStream.Length;
                var gZipBuffer = new byte[compressedLength + 4];
                Buffer.BlockCopy(BitConverter.GetBytes(buffer.Length), 0, gZipBuffer, 0, 4);
                Buffer.BlockCopy(memoryStream.GetBuffer(), 0, gZipBuffer, 4, compressedLength);
                return Convert.ToBase64String(gZipBuffer);
            }
        }

        public static string DecompressString(string compressedText)
        {
            if (string.IsNullOrEmpty(compressedText)) return string.Empty;

            try
            {
                byte[] gZipBuffer = Convert.FromBase64String(compressedText);
                if (gZipBuffer.Length < 4) return string.Empty;

                int dataLength = BitConverter.ToInt32(gZipBuffer, 0);
                if (dataLength < 0 || dataLength > MaxDecompressedBytes) return string.Empty;
                if (dataLength == 0) return string.Empty;

                using (var memoryStream = new MemoryStream(gZipBuffer, 4, gZipBuffer.Length - 4, writable: false))
                using (var gZipStream = new GZipStream(memoryStream, CompressionMode.Decompress))
                {
                    var buffer = new byte[dataLength];
                    ReadExact(gZipStream, buffer);
                    return Encoding.UTF8.GetString(buffer);
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }
    }
}
