using System;
using System.Collections.Generic;

namespace HowlCast.Player
{
    public enum Codec { Unknown, Mp3, Aac }

    /// <summary>Format of the audio frames found in a stream.</summary>
    public sealed record AudioFormatInfo(Codec Codec, int SampleRate, int Channels, int BitrateKbps, int AacProfile)
    {
        public string MimeType => Codec == Codec.Aac ? "audio/mp4a-latm" : "audio/mpeg";
        public override string ToString() => $"{(Codec == Codec.Aac ? "AAC" : "MP3")} {SampleRate} Hz {(Channels == 1 ? "mono" : "stereo")}{(BitrateKbps > 0 ? $" {BitrateKbps} kbps" : "")}";

        /// <summary>AAC AudioSpecificConfig (csd-0) for decoders that want raw AAC.</summary>
        public byte[] AacConfig()
        {
            int sfi = Array.IndexOf(FrameParser.AacRates, SampleRate);
            if (sfi < 0) sfi = 4;
            int objectType = AacProfile + 1;   // ADTS profile 0..3 -> object type 1..4 (2 = AAC-LC)
            return new[] { (byte)((objectType << 3) | (sfi >> 1)), (byte)(((sfi & 1) << 7) | (Channels << 3)) };
        }
    }

    /// <summary>One complete MP3 or AAC frame.</summary>
    public readonly struct AudioFrame
    {
        public readonly byte[] Data;     // for AAC: the raw frame without the ADTS header
        public readonly double Seconds;
        public AudioFrame(byte[] d, double s) { Data = d; Seconds = s; }
    }

    public static class FrameParser
    {
        private static readonly int[,] Mp3Bitrates =
        {
            { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448 },
            { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384 },
            { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320 },
            { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256 },
            { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160 },
        };
        private static readonly int[] Mp3Rates = { 44100, 48000, 32000 };
        internal static readonly int[] AacRates = { 96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350 };

        /// <summary>Parses a frame header at offset <paramref name="i"/>. Returns the total frame length or 0.</summary>
        public static int Parse(ReadOnlySpan<byte> b, int i, out AudioFormatInfo? fmt, out double seconds, out int headerLen)
        {
            fmt = null; seconds = 0; headerLen = 0;
            if (i + 7 > b.Length || b[i] != 0xFF || (b[i + 1] & 0xE0) != 0xE0) return 0;
            int ver = (b[i + 1] >> 3) & 3, layer = (b[i + 1] >> 1) & 3;
            if (layer == 0 && (b[i + 1] & 0xF6) == 0xF0)
            {
                int profile = (b[i + 2] >> 6) & 3;
                int sfi = (b[i + 2] >> 2) & 0xF;
                int ch = ((b[i + 2] & 1) << 2) | (b[i + 3] >> 6);
                if (sfi >= AacRates.Length || ch == 0) return 0;
                int len = ((b[i + 3] & 3) << 11) | (b[i + 4] << 3) | (b[i + 5] >> 5);
                bool crc = (b[i + 1] & 1) == 0;
                headerLen = crc ? 9 : 7;
                if (len <= headerLen) return 0;
                int blocks = (b[i + 6] & 3) + 1;
                int sr = AacRates[sfi];
                seconds = 1024.0 * blocks / sr;
                fmt = new AudioFormatInfo(Codec.Aac, sr, ch, (int)(len * 8 / seconds / 1000), profile);
                return len;
            }
            if (ver == 1 || layer == 0) return 0;
            int bri = (b[i + 2] >> 4) & 0xF, sri = (b[i + 2] >> 2) & 3, pad = (b[i + 2] >> 1) & 1;
            if (bri == 0 || bri == 15 || sri == 3) return 0;
            bool v1 = ver == 3;
            int L = 4 - layer;
            int row = v1 ? L - 1 : (L == 1 ? 3 : 4);
            int kbps = Mp3Bitrates[row, bri];
            int rate = Mp3Rates[sri] >> (v1 ? 0 : ver == 2 ? 1 : 2);
            int samples = L == 1 ? 384 : (L == 3 && !v1 ? 576 : 1152);
            int length = L == 1 ? (12 * kbps * 1000 / rate + pad) * 4 : samples / 8 * kbps * 1000 / rate + pad;
            int chMode = (b[i + 3] >> 6) & 3;
            seconds = samples / (double)rate;
            fmt = new AudioFormatInfo(Codec.Mp3, rate, chMode == 3 ? 1 : 2, kbps, 0);
            return length;
        }
    }

    /// <summary>
    /// Re-assembles complete frames from arbitrary chunks of stream data, locking on to the frame sync and
    /// skipping garbage (ID3 tags, partial frames at the start). Detects the format from the first frames.
    /// </summary>
    public sealed class FrameAssembler
    {
        private byte[] buf = new byte[65536];
        private int len;
        private bool locked;
        public AudioFormatInfo? Format { get; private set; }
        public long BytesSkipped { get; private set; }

        public void Reset() { len = 0; locked = false; Format = null; }

        /// <summary>Adds data and returns the complete frames now available.</summary>
        public List<AudioFrame> Push(ReadOnlySpan<byte> data)
        {
            if (len + data.Length > buf.Length) Array.Resize(ref buf, Math.Max(buf.Length * 2, len + data.Length));
            data.CopyTo(buf.AsSpan(len));
            len += data.Length;
            var frames = new List<AudioFrame>();
            int i = 0;
            while (i + 10 <= len)
            {
                int flen = FrameParser.Parse(buf.AsSpan(0, len), i, out var fmt, out var secs, out int hdr);
                bool ok = flen > 0 && fmt != null && (Format == null || (fmt.Codec == Format.Codec && fmt.SampleRate == Format.SampleRate));
                if (ok && !locked)
                {
                    // require a second consecutive frame header before locking on
                    if (i + flen + 4 > len) break;
                    ok = FrameParser.Parse(buf.AsSpan(0, len), i + flen, out var f2, out _, out _) > 0 && f2!.Codec == fmt!.Codec && f2.SampleRate == fmt.SampleRate;
                }
                if (!ok) { i++; BytesSkipped++; locked = false; continue; }
                if (i + flen > len) break; // need more data
                locked = true;
                Format ??= fmt;
                var frame = fmt!.Codec == Codec.Aac ? buf.AsSpan(i + hdr, flen - hdr).ToArray() : buf.AsSpan(i, flen).ToArray();
                frames.Add(new AudioFrame(frame, secs));
                i += flen;
            }
            if (i > 0) { Buffer.BlockCopy(buf, i, buf, 0, len - i); len -= i; }
            if (len > 1 << 20) { len = 0; locked = false; } // garbage protection
            return frames;
        }
    }
}
