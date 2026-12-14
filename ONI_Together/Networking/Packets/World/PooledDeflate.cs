using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ONI_Together.Networking.Packets.World
{
    /// <summary>
    /// perf/net M5 (B F10): WorldUpdatePacket's raw payload buffer and deflater, reused across packets. Each packet
    /// used to open a new MemoryStream + System DeflateStream (Mono: a fresh native zlib state, ~256 KB, about
    /// 400 times a second on the dedicated host). The deflater is the game's own DotNetZip ZlibCodec in raw mode
    /// (RFC 1951, no zlib header), reset per packet; clients still inflate with System DeflateStream. A one-time
    /// self-test (compress with ZlibCodec, inflate with DeflateStream) guards the format; if it fails or the type
    /// cannot load, the old DeflateStream path is used. Thread-static: packets may serialize off the main thread.
    /// </summary>
    internal static class PooledDeflate
    {
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false, false);
        [ThreadStatic] private static MemoryStream _raw;
        [ThreadStatic] private static BinaryWriter _rawWriter;
        [ThreadStatic] private static byte[] _out;
        [ThreadStatic] private static IonicRawDeflater _deflater;
        private static int _ionicState; // 0 untested, 1 ok, -1 disabled

        /// <summary>A cleared writer over the reused raw buffer; call <see cref="WriteCompressed"/> next.</summary>
        public static BinaryWriter BeginRaw()
        {
            if (_raw == null)
            {
                _raw = new MemoryStream(2048);
                _rawWriter = new BinaryWriter(_raw, Utf8NoBom, leaveOpen: true);
            }
            else
            {
                if (_raw.Capacity > 1 << 20)
                {
                    _raw = new MemoryStream(2048);
                    _rawWriter = new BinaryWriter(_raw, Utf8NoBom, leaveOpen: true);
                }
                _raw.Position = 0;
                _raw.SetLength(0);
            }
            return _rawWriter;
        }

        /// <summary>Deflates the raw buffer and writes [int length][bytes] to <paramref name="outer"/>.</summary>
        public static void WriteCompressed(BinaryWriter outer)
        {
            _rawWriter.Flush();
            byte[] src = _raw.GetBuffer();
            int len = (int)_raw.Length;
            if (TryIonic(src, len, out int compressedLength))
            {
                outer.Write(compressedLength);
                outer.Write(_out, 0, compressedLength);
                return;
            }
            using var ms = new MemoryStream(len / 2 + 64);
            using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, true))
                deflate.Write(src, 0, len);
            outer.Write((int)ms.Length);
            outer.Write(ms.GetBuffer(), 0, (int)ms.Length);
        }

        private static bool TryIonic(byte[] src, int len, out int compressedLength)
        {
            compressedLength = -1;
            if (_ionicState < 0)
                return false;
            try
            {
                if (_ionicState == 0)
                    _ionicState = SelfTest() ? 1 : -1;
                if (_ionicState < 0)
                    return false;
                _deflater ??= new IonicRawDeflater();
                compressedLength = _deflater.Compress(src, len, ref _out);
                return compressedLength >= 0;
            }
            catch (Exception ex)
            {
                _ionicState = -1;
                DebugTools.DebugConsole.LogWarning("[PooledDeflate] ZlibCodec unavailable, using DeflateStream: " + ex.Message);
                return false;
            }
        }

        private static bool SelfTest()
        {
            var sample = new byte[777];
            for (int i = 0; i < sample.Length; i++)
                sample[i] = (byte)((i * 31) ^ (i >> 3));
            var deflater = new IonicRawDeflater();
            byte[] buf = null;
            for (int round = 0; round < 2; round++) // the second round checks the reset
            {
                int n = deflater.Compress(sample, sample.Length, ref buf);
                if (n <= 0)
                    return false;
                using var ms = new MemoryStream(buf, 0, n, false);
                using var inflate = new DeflateStream(ms, CompressionMode.Decompress);
                var back = new byte[sample.Length + 1];
                int read = 0, r;
                while ((r = inflate.Read(back, read, back.Length - read)) > 0)
                    read += r;
                if (read != sample.Length)
                    return false;
                for (int i = 0; i < sample.Length; i++)
                    if (back[i] != sample[i])
                        return false;
            }
            return true;
        }
    }

    /// <summary>Separate class so a missing Ionic.Zip only fails here (caught by PooledDeflate).</summary>
    internal sealed class IonicRawDeflater
    {
        private readonly Ionic.Zlib.ZlibCodec _codec = new Ionic.Zlib.ZlibCodec();

        public IonicRawDeflater()
        {
            int rc = _codec.InitializeDeflate(Ionic.Zlib.CompressionLevel.BestSpeed, false);
            if (rc != 0)
                throw new InvalidOperationException("InitializeDeflate " + rc);
        }

        /// <summary>Compressed length, or -1 when the output did not fit.</summary>
        public int Compress(byte[] src, int len, ref byte[] dst)
        {
            int need = len + (len >> 3) + 128;
            if (dst == null || dst.Length < need)
                dst = new byte[Math.Max(need, 2048)];
            _codec.ResetDeflate();
            _codec.InputBuffer = src;
            _codec.NextIn = 0;
            _codec.AvailableBytesIn = len;
            _codec.OutputBuffer = dst;
            _codec.NextOut = 0;
            _codec.AvailableBytesOut = dst.Length;
            int rc = _codec.Deflate(Ionic.Zlib.FlushType.Finish);
            return rc == 1 ? _codec.NextOut : -1; // 1 = Z_STREAM_END
        }
    }
}
