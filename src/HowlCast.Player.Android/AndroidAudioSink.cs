using System;
using Android.Media;
using Java.Nio;
using HowlCast.Player;

namespace HowlCast.Player.Droid
{
    /// <summary>Decodes MP3/AAC frames with the hardware/software MediaCodec and plays the PCM through AudioTrack.</summary>
    public sealed class AndroidAudioSink : IAudioSink
    {
        private readonly object sync = new();
        private MediaCodec? codec;
        private AudioTrack? track;
        private MediaCodec.BufferInfo info = new();
        private byte[] pcm = new byte[16384];
        private long framesWritten;          // PCM frames written to the AudioTrack
        private int sampleRate = 44100, channels = 2;
        private bool startRequested;
        private long ptsUs;
        private float volume = 1f, duck = 1f, level;

        public float Volume { get => volume; set { volume = Math.Clamp(value, 0f, 1f); ApplyVolume(); } }
        /// <summary>0..1 multiplier used for audio-focus ducking.</summary>
        public float Duck { get => duck; set { duck = value; ApplyVolume(); } }
        public float Level => level;

        public double BufferedSeconds
        {
            get
            {
                var t = track;
                if (t == null) return 0;
                try { return Math.Max(0, (framesWritten - (t.PlaybackHeadPosition & 0xFFFFFFFFL)) / (double)sampleRate); } catch { return 0; }
            }
        }

        public void Open(AudioFormatInfo f)
        {
            lock (sync)
            {
                ReleaseAll();
                var fmt = MediaFormat.CreateAudioFormat(f.MimeType, f.SampleRate, f.Channels)!;
                if (f.Codec == Codec.Aac)
                {
                    fmt.SetInteger(MediaFormat.KeyIsAdts, 0);
                    fmt.SetByteBuffer("csd-0", ByteBuffer.Wrap(f.AacConfig()));
                }
                fmt.SetInteger(MediaFormat.KeyMaxInputSize, 16384);
                codec = MediaCodec.CreateDecoderByType(f.MimeType);
                codec.Configure(fmt, null, null, MediaCodecConfigFlags.None);
                codec.Start();
                sampleRate = f.SampleRate; channels = f.Channels;
                ptsUs = 0; framesWritten = 0; startRequested = false;
            }
        }

        public void Write(AudioFrame frame)
        {
            MediaCodec? c;
            lock (sync) c = codec;
            if (c == null) return;
            try { Feed(c, frame); }
            catch (Java.Lang.IllegalStateException) { /* decoder was released by Stop() */ }
        }

        private void Feed(MediaCodec c, AudioFrame frame)
        {
            // feed the decoder (retry while it is busy, draining output in between)
            for (int tries = 0; tries < 200; tries++)
            {
                int idx = c.DequeueInputBuffer(5000);
                if (idx >= 0)
                {
                    var buf = c.GetInputBuffer(idx)!;
                    buf.Clear();
                    buf.Put(frame.Data);
                    c.QueueInputBuffer(idx, 0, frame.Data.Length, ptsUs, MediaCodecBufferFlags.None);
                    ptsUs += (long)(frame.Seconds * 1_000_000);
                    break;
                }
                Drain(c);
            }
            Drain(c);
        }

        /// <summary>Moves decoded PCM to the AudioTrack. AudioTrack.Write blocks when full, which paces the stream.</summary>
        private void Drain(MediaCodec c)
        {
            while (true)
            {
                int o;
                try { o = c.DequeueOutputBuffer(info, 0); } catch (Java.Lang.IllegalStateException) { return; }
                if (o == (int)MediaCodecInfoState.OutputFormatChanged)
                {
                    var of = c.OutputFormat;
                    sampleRate = of.GetInteger(MediaFormat.KeySampleRate);
                    channels = of.GetInteger(MediaFormat.KeyChannelCount);
                    lock (sync) CreateTrack();
                    continue;
                }
                if (o < 0) return; // TryAgainLater or buffers changed
                var ob = c.GetOutputBuffer(o);
                int size = info.Size;
                if (ob != null && size > 0)
                {
                    if (pcm.Length < size) pcm = new byte[size];
                    ob.Position(info.Offset);
                    ob.Get(pcm, 0, size);
                    MeasureLevel(size);
                    AudioTrack? t;
                    lock (sync) { if (track == null) CreateTrack(); t = track; }
                    if (t != null)
                    {
                        int off = 0;
                        while (off < size)
                        {
                            int n = t.Write(pcm, off, size - off);
                            if (n <= 0) break;
                            off += n;
                        }
                        framesWritten += size / (2 * channels);
                    }
                }
                c.ReleaseOutputBuffer(o, false);
            }
        }

        private void MeasureLevel(int size)
        {
            int peak = 0;
            for (int i = 0; i + 1 < size; i += 8)
            {
                int s = Math.Abs((short)(pcm[i] | (pcm[i + 1] << 8)));
                if (s > peak) peak = s;
            }
            float l = peak / 32768f;
            level = Math.Max(l, level * 0.85f);
        }

        private void CreateTrack()
        {
            if (track != null) { try { track.Release(); } catch { } track = null; }
            var chMask = channels == 1 ? ChannelOut.Mono : ChannelOut.Stereo;
            int min = AudioTrack.GetMinBufferSize(sampleRate, chMask, Encoding.Pcm16bit);
            int size = Math.Max(min * 4, sampleRate * channels * 2 / 2); // ~0.5 s
            track = new AudioTrack.Builder()
                .SetAudioAttributes(new AudioAttributes.Builder().SetUsage(AudioUsageKind.Media)!.SetContentType(AudioContentType.Music)!.Build()!)!
                .SetAudioFormat(new AudioFormat.Builder().SetEncoding(Encoding.Pcm16bit)!.SetSampleRate(sampleRate)!.SetChannelMask(chMask)!.Build()!)!
                .SetBufferSizeInBytes(size)!
                .SetTransferMode(AudioTrackMode.Stream)!
                .Build()!;
            framesWritten = 0;
            ApplyVolume();
            if (startRequested) track.Play();
        }

        private void ApplyVolume()
        {
            try { track?.SetVolume(volume * duck); } catch { }
        }

        public void Start()
        {
            lock (sync)
            {
                startRequested = true;
                try { track?.Play(); } catch { }
            }
        }

        public void Stop()
        {
            lock (sync) ReleaseAll();
            level = 0;
        }

        private void ReleaseAll()
        {
            startRequested = false;
            if (track != null)
            {
                try { track.Pause(); track.Flush(); } catch { }
                try { track.Release(); } catch { }
                track = null;
            }
            if (codec != null)
            {
                try { codec.Stop(); } catch { }
                try { codec.Release(); } catch { }
                codec = null;
            }
        }
    }
}
