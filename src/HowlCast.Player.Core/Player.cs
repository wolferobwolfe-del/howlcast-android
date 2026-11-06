using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HowlCast.Player
{
    public sealed class Station
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
        public string Genre { get; set; } = "";
        public bool Favorite { get; set; }
        public DateTime? LastPlayed { get; set; }
        public int PlayCount { get; set; }
        public override string ToString() => string.IsNullOrWhiteSpace(Name) ? Url : Name;
    }

    public sealed record HistoryItem(DateTime Time, string Station, string Title);

    /// <summary>Stations, played-song history and settings, saved as JSON in the app's private folder.</summary>
    public sealed class PlayerStore
    {
        public List<Station> Stations { get; set; } = new();
        public List<HistoryItem> History { get; set; } = new();
        public string? LastStationId { get; set; }
        public int BufferSeconds { get; set; } = 3;
        public bool ResumeOnHeadset { get; set; }
        public bool KeepScreenOn { get; set; }

        [System.Text.Json.Serialization.JsonIgnore] public string Path { get; private set; } = "";
        private static readonly JsonSerializerOptions Opt = new() { WriteIndented = true };
        private readonly object sync = new();

        public static PlayerStore Load(string path)
        {
            PlayerStore s;
            try { s = File.Exists(path) ? JsonSerializer.Deserialize<PlayerStore>(File.ReadAllText(path)) ?? new() : new(); }
            catch { s = new(); }
            s.Path = path;
            if (s.Stations.Count == 0)
                s.Stations.Add(new Station { Name = "Example: my HowlCast Server", Url = "http://192.168.1.10:8000/stream", Genre = "edit me" });
            return s;
        }

        public void Save()
        {
            lock (sync)
            {
                try
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
                    File.WriteAllText(Path + ".tmp", JsonSerializer.Serialize(this, Opt));
                    File.Move(Path + ".tmp", Path, true);
                }
                catch { }
            }
        }

        public void AddHistory(string station, string title)
        {
            lock (sync)
            {
                if (History.Count > 0 && History[0].Title == title && History[0].Station == station) return;
                History.Insert(0, new HistoryItem(DateTime.Now, station, title));
                if (History.Count > 500) History.RemoveRange(500, History.Count - 500);
            }
        }

        public IEnumerable<Station> Sorted() => Stations.OrderByDescending(s => s.Favorite).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase);
    }

    public enum PlayerState { Stopped, Connecting, Buffering, Playing, Reconnecting, Error }

    /// <summary>
    /// Platform audio output: receives complete MP3/AAC frames, decodes and plays them.
    /// Android implements this with MediaCodec + AudioTrack.
    /// </summary>
    public interface IAudioSink
    {
        /// <summary>Prepare the decoder for this format (called on every (re)connect).</summary>
        void Open(AudioFormatInfo format);
        /// <summary>Queue one frame. May block briefly when the output buffer is full (natural pacing).</summary>
        void Write(AudioFrame frame);
        /// <summary>Seconds of audio buffered but not yet heard.</summary>
        double BufferedSeconds { get; }
        void Start();
        void Stop();
        float Volume { get; set; }
        /// <summary>Peak output level 0..1 for the meter.</summary>
        float Level { get; }
    }

    /// <summary>Connects to a station, strips metadata, assembles frames and feeds the sink. Reconnects automatically.</summary>
    public sealed class PlayerEngine
    {
        private readonly IAudioSink sink;
        private CancellationTokenSource? cts;
        private Task? task;
        public Station? Station { get; private set; }
        public PlayerState State { get; private set; } = PlayerState.Stopped;
        public string Status { get; private set; } = "";
        public string Title { get; private set; } = "";
        public StreamHeaders? Headers { get; private set; }
        public AudioFormatInfo? Format { get; private set; }
        public DateTime? SleepAt { get; set; }
        public double PrebufferSeconds { get; set; } = 3;
        public long BytesReceived { get; private set; }

        public event Action<PlayerEngine>? Changed;
        public event Action<string>? TitleChanged;

        public PlayerEngine(IAudioSink sink) { this.sink = sink; }

        public bool IsActive => task != null && !task.IsCompleted;

        public void Play(Station st)
        {
            // switch without passing through "Stopped" (listeners treat Stopped as the end of playback)
            var old = cts; cts = null;
            if (old != null) { try { old.Cancel(); } catch { } }
            try { sink.Stop(); } catch { }
            Station = st;
            Title = "";
            cts = new CancellationTokenSource();
            var ct = cts.Token;
            task = Task.Run(() => Run(st, ct), ct);
        }

        public void Stop()
        {
            var c = cts; cts = null;
            if (c != null) { try { c.Cancel(); } catch { } }
            try { sink.Stop(); } catch { }
            SleepAt = null;
            if (State != PlayerState.Stopped) Set(PlayerState.Stopped, "Stopped");
        }

        private void Set(PlayerState s, string status)
        {
            State = s; Status = status;
            try { Changed?.Invoke(this); } catch { }
        }

        private async Task Run(Station st, CancellationToken ct)
        {
            int backoff = 1, failures = 0;
            while (!ct.IsCancellationRequested)
            {
                IcyConnection? conn = null;
                try
                {
                    Set(failures == 0 ? PlayerState.Connecting : PlayerState.Reconnecting, failures == 0 ? "Connecting..." : $"Reconnecting (try {failures + 1})...");
                    string url = st.Url.Trim();
                    conn = await IcyConnection.OpenAsync(url, ct);
                    // follow playlist files (.pls/.m3u/.xspf) to the first stream inside
                    for (int depth = 0; depth < 3 && Playlists.IsPlaylist(conn.Headers.FinalUrl, conn.Headers.ContentType); depth++)
                    {
                        string text = await conn.ReadAllTextAsync(ct);
                        var entries = Playlists.Parse(text, conn.Headers.FinalUrl);
                        conn.Dispose();
                        if (entries.Count == 0) throw new IOException("The playlist contains no streams");
                        conn = await IcyConnection.OpenAsync(entries[0].url, ct);
                    }
                    Headers = conn.Headers;
                    var meta = new IcyMetadataReader(conn.Headers.MetaInt);
                    meta.TitleChanged += (t, u) => { if (t != Title) { Title = t; try { TitleChanged?.Invoke(t); } catch { } Changed?.Invoke(this); } };
                    var asm = new FrameAssembler();
                    var buf = new byte[16384];
                    bool opened = false, started = false;
                    var pre = new List<AudioFrame>();
                    double preSecs = 0;
                    Set(PlayerState.Buffering, "Buffering...");
                    DateTime lastData = DateTime.UtcNow;
                    while (!ct.IsCancellationRequested)
                    {
                        if (SleepAt is DateTime sa && DateTime.Now >= sa) { SleepAt = null; Set(PlayerState.Stopped, "Sleep timer"); sink.Stop(); cts?.Cancel(); return; }
                        int n;
                        using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
                        {
                            t.CancelAfter(TimeSpan.FromSeconds(20));
                            try { n = await conn.ReadAsync(buf, t.Token); }
                            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("No data from the server"); }
                        }
                        if (n <= 0) throw new IOException("The server closed the stream");
                        BytesReceived += n;
                        var frames = new List<AudioFrame>();
                        meta.Feed(buf.AsSpan(0, n), d => frames.AddRange(asm.Push(d)));
                        if (frames.Count == 0)
                        {
                            if (asm.BytesSkipped > 256 * 1024 && asm.Format == null) throw new IOException("Unsupported stream format (" + (conn.Headers.ContentType.Length > 0 ? conn.Headers.ContentType : "unknown") + ") - MP3 and AAC are supported");
                            continue;
                        }
                        if (!opened)
                        {
                            Format = asm.Format;
                            sink.Open(asm.Format!);
                            opened = true;
                            failures = 0; backoff = 1;
                        }
                        if (!started)
                        {
                            pre.AddRange(frames);
                            preSecs += frames.Sum(f => f.Seconds);
                            if (preSecs < PrebufferSeconds) { Set(PlayerState.Buffering, $"Buffering {Math.Min(99, (int)(preSecs / PrebufferSeconds * 100))}%"); continue; }
                            foreach (var f in pre) sink.Write(f);
                            pre.Clear();
                            sink.Start();
                            started = true;
                            st.LastPlayed = DateTime.Now; st.PlayCount++;
                            Set(PlayerState.Playing, Format?.ToString() ?? "Playing");
                            continue;
                        }
                        foreach (var f in frames) sink.Write(f);   // blocks when the output is full: paces the download
                        lastData = DateTime.UtcNow;
                        if (State != PlayerState.Playing) Set(PlayerState.Playing, Format?.ToString() ?? "Playing");
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested) break;
                    try { sink.Stop(); } catch { }
                    failures++;
                    if (failures >= 30) { Set(PlayerState.Error, "Giving up: " + ex.Message); break; }
                    Set(PlayerState.Reconnecting, $"{ex.Message} - retrying in {backoff}s");
                    try { await Task.Delay(backoff * 1000, ct); } catch { break; }
                    backoff = Math.Min(30, backoff * 2);
                }
                finally { conn?.Dispose(); }
            }
            if (!ct.IsCancellationRequested && State != PlayerState.Error) Set(PlayerState.Stopped, "Stopped");
        }
    }
}
