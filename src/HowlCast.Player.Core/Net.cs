using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace HowlCast.Player
{
    /// <summary>Station information sent by the server in its icy-/ice- headers.</summary>
    public sealed class StreamHeaders
    {
        public string Name = "", Genre = "", Url = "", Description = "", ContentType = "";
        public int Bitrate, MetaInt;
        public string FinalUrl = "";
    }

    /// <summary>
    /// An open connection to a SHOUTcast / Icecast / HowlCast stream. Uses a raw socket because
    /// SHOUTcast v1 servers answer "ICY 200 OK", which ordinary HTTP clients reject.
    /// </summary>
    public sealed class IcyConnection : IDisposable
    {
        public const string UserAgent = "HowlCastPlayer/1.0 (Android; Lone Wolfe Software)";
        private TcpClient? tcp;
        private Stream? stream;
        private byte[] pending = Array.Empty<byte>();
        public StreamHeaders Headers { get; private set; } = new();

        public static async Task<IcyConnection> OpenAsync(string url, CancellationToken ct)
        {
            for (int hop = 0; hop < 6; hop++)
            {
                var uri = new Uri(url);
                if (uri.Scheme != "http" && uri.Scheme != "https") throw new IOException("Unsupported address: " + url);
                var c = new IcyConnection();
                c.tcp = new TcpClient { NoDelay = true, ReceiveTimeout = 20000 };
                using (var t = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    t.CancelAfter(TimeSpan.FromSeconds(15));
                    await c.tcp.ConnectAsync(uri.Host, uri.Port, t.Token);
                }
                Stream s = c.tcp.GetStream();
                if (uri.Scheme == "https")
                {
                    var ssl = new SslStream(s);
                    await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.Host }, ct);
                    s = ssl;
                }
                c.stream = s;
                string path = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;
                string req = $"GET {path} HTTP/1.0\r\nHost: {uri.Authority}\r\nUser-Agent: {UserAgent}\r\nIcy-MetaData: 1\r\nAccept: */*\r\nConnection: close\r\n\r\n";
                await s.WriteAsync(Encoding.ASCII.GetBytes(req), ct);
                var (status, headers, left) = await ReadHeadAsync(s, ct);
                var parts = status.Split(' ', 3);
                int code = parts.Length > 1 && int.TryParse(parts[1], out var cc) ? cc : 0;
                if (code is 301 or 302 or 303 or 307 or 308 && headers.TryGetValue("location", out var loc))
                {
                    c.Dispose();
                    url = new Uri(uri, loc).ToString();
                    continue;
                }
                if (code != 200) { c.Dispose(); throw new IOException(code == 0 ? "Not a radio stream" : $"Server answered {status.Trim()}"); }
                string G(params string[] k) { foreach (var x in k) if (headers.TryGetValue(x, out var v) && v.Length > 0) return v; return ""; }
                c.Headers = new StreamHeaders
                {
                    Name = G("icy-name", "ice-name"), Genre = G("icy-genre", "ice-genre"), Url = G("icy-url", "ice-url"),
                    Description = G("icy-description", "ice-description"), ContentType = G("content-type").ToLowerInvariant(),
                    Bitrate = int.TryParse(G("icy-br", "ice-bitrate").Split(',')[0], out var br) ? br : 0,
                    MetaInt = int.TryParse(G("icy-metaint"), out var mi) ? mi : 0, FinalUrl = url
                };
                c.pending = left;
                return c;
            }
            throw new IOException("Too many redirects");
        }

        public async Task<int> ReadAsync(Memory<byte> buffer, CancellationToken ct)
        {
            if (pending.Length > 0)
            {
                int n = Math.Min(pending.Length, buffer.Length);
                pending.AsSpan(0, n).CopyTo(buffer.Span);
                pending = pending[n..];
                return n;
            }
            return await stream!.ReadAsync(buffer, ct);
        }

        /// <summary>Reads the whole (small) body, e.g. a playlist file.</summary>
        public async Task<string> ReadAllTextAsync(CancellationToken ct, int max = 256 * 1024)
        {
            var ms = new MemoryStream();
            var b = new byte[8192];
            int n;
            while (ms.Length < max && (n = await ReadAsync(b, ct)) > 0) ms.Write(b, 0, n);
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        internal static async Task<(string status, Dictionary<string, string> headers, byte[] leftover)> ReadHeadAsync(Stream s, CancellationToken ct)
        {
            var acc = new MemoryStream();
            var b = new byte[4096];
            while (acc.Length < 32768)
            {
                int n = await s.ReadAsync(b, ct);
                if (n <= 0) break;
                acc.Write(b, 0, n);
                var a = acc.GetBuffer(); int len = (int)acc.Length;
                for (int i = 0; i < len - 1; i++)
                {
                    int end = -1, skip = 0;
                    if (a[i] == '\n' && a[i + 1] == '\n') { end = i; skip = 2; }
                    else if (i < len - 3 && a[i] == '\r' && a[i + 1] == '\n' && a[i + 2] == '\r' && a[i + 3] == '\n') { end = i; skip = 4; }
                    if (end < 0) continue;
                    var lines = Encoding.UTF8.GetString(a, 0, end).Replace("\r", "").Split('\n');
                    var h = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var l in lines.Skip(1)) { int c = l.IndexOf(':'); if (c > 0) h[l[..c].Trim()] = l[(c + 1)..].Trim(); }
                    return (lines[0], h, a.AsSpan(end + skip, len - end - skip).ToArray());
                }
            }
            throw new IOException("No response from the server");
        }

        public void Dispose()
        {
            try { stream?.Dispose(); } catch { }
            try { tcp?.Close(); } catch { }
        }
    }

    /// <summary>Removes ICY metadata blocks from the audio and reports StreamTitle changes.</summary>
    public sealed class IcyMetadataReader
    {
        private readonly int metaInt;
        private int untilMeta, metaLeft = -1;
        private readonly List<byte> meta = new();
        public event Action<string, string?>? TitleChanged; // title, url

        public IcyMetadataReader(int metaInt) { this.metaInt = metaInt; untilMeta = metaInt; }

        public delegate void AudioSink(ReadOnlySpan<byte> d);

        public void Feed(ReadOnlySpan<byte> data, AudioSink audio)
        {
            if (metaInt <= 0) { audio(data); return; }
            int i = 0;
            while (i < data.Length)
            {
                if (metaLeft == -2)
                {
                    metaLeft = data[i++] * 16; meta.Clear();
                    if (metaLeft == 0) { metaLeft = -1; untilMeta = metaInt; }
                }
                else if (metaLeft < 0)
                {
                    int n = Math.Min(untilMeta, data.Length - i);
                    audio(data.Slice(i, n));
                    i += n; untilMeta -= n;
                    if (untilMeta == 0) metaLeft = -2;
                }
                else
                {
                    int n = Math.Min(metaLeft, data.Length - i);
                    for (int k = 0; k < n; k++) meta.Add(data[i + k]);
                    i += n; metaLeft -= n;
                    if (metaLeft == 0) { Parse(); metaLeft = -1; untilMeta = metaInt; }
                }
            }
        }

        private void Parse()
        {
            string s = DecodeText(meta.ToArray()).TrimEnd('\0');
            string? Field(string key)
            {
                var m = Regex.Match(s, key + "='(.*?)';", RegexOptions.Singleline);
                return m.Success ? m.Groups[1].Value : null;
            }
            var title = Field("StreamTitle");
            if (title != null) TitleChanged?.Invoke(title.Trim(), Field("StreamUrl"));
        }

        /// <summary>Metadata is usually UTF-8, but old encoders send Latin-1.</summary>
        private static string DecodeText(byte[] b)
        {
            try { return new UTF8Encoding(false, true).GetString(b); }
            catch { return Encoding.Latin1.GetString(b); }
        }
    }

    public static class Playlists
    {
        /// <summary>True when the response is a playlist file rather than audio.</summary>
        public static bool IsPlaylist(string url, string contentType)
        {
            string ct = contentType.ToLowerInvariant();
            if (ct.Contains("scpls") || ct.Contains("mpegurl") || ct.Contains("xspf") || ct.Contains("x-ms-asf") || ct.StartsWith("text/")) return true;
            bool audio = ct.StartsWith("audio/") || ct.StartsWith("application/ogg") || ct == "application/octet-stream";
            if (audio && ct.Length > 0) return false;
            string u = url.ToLowerInvariant().Split('?')[0];
            return u.EndsWith(".pls") || u.EndsWith(".m3u") || u.EndsWith(".m3u8") || u.EndsWith(".xspf") || u.EndsWith(".asx");
        }

        /// <summary>Extracts stream entries (url, title) from PLS, M3U/M3U8, XSPF or ASX text.</summary>
        public static List<(string url, string title)> Parse(string text, string baseUrl)
        {
            var list = new List<(string, string)>();
            var t = text.TrimStart('﻿').Trim();
            Uri? b = Uri.TryCreate(baseUrl, UriKind.Absolute, out var bu) ? bu : null;
            string Abs(string u) => Uri.TryCreate(u, UriKind.Absolute, out var a) ? a.ToString() : b != null ? new Uri(b, u).ToString() : u;
            if (t.StartsWith("<"))
            {
                try
                {
                    var x = XDocument.Parse(t);
                    foreach (var tr in x.Descendants().Where(e => e.Name.LocalName == "track"))
                    {
                        var loc = tr.Elements().FirstOrDefault(e => e.Name.LocalName == "location")?.Value;
                        var ti = tr.Elements().FirstOrDefault(e => e.Name.LocalName == "title")?.Value ?? "";
                        if (!string.IsNullOrWhiteSpace(loc)) list.Add((Abs(loc.Trim()), ti));
                    }
                    foreach (var r in x.Descendants().Where(e => e.Name.LocalName.Equals("ref", StringComparison.OrdinalIgnoreCase)))
                    {
                        var href = r.Attributes().FirstOrDefault(a => a.Name.LocalName.Equals("href", StringComparison.OrdinalIgnoreCase))?.Value;
                        if (!string.IsNullOrWhiteSpace(href)) list.Add((Abs(href), ""));
                    }
                }
                catch { }
                return list;
            }
            if (t.StartsWith("[playlist]", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(t, @"^File\d+=", RegexOptions.Multiline | RegexOptions.IgnoreCase))
            {
                var titles = new Dictionary<string, string>();
                foreach (Match m in Regex.Matches(t, @"^Title(\d+)=(.*)$", RegexOptions.Multiline | RegexOptions.IgnoreCase)) titles[m.Groups[1].Value] = m.Groups[2].Value.Trim();
                foreach (Match m in Regex.Matches(t, @"^File(\d+)=(.*)$", RegexOptions.Multiline | RegexOptions.IgnoreCase))
                    list.Add((Abs(m.Groups[2].Value.Trim()), titles.TryGetValue(m.Groups[1].Value, out var ti) ? ti : ""));
                return list;
            }
            string pendingTitle = "";
            foreach (var raw in t.Split('\n'))
            {
                var l = raw.Trim();
                if (l.Length == 0) continue;
                if (l.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase)) { int c = l.IndexOf(','); pendingTitle = c >= 0 ? l[(c + 1)..].Trim() : ""; continue; }
                if (l.StartsWith("#")) continue;
                list.Add((Abs(l), pendingTitle)); pendingTitle = "";
            }
            return list;
        }
    }

    /// <summary>Reads listener counts and stream lists from HowlCast, SHOUTcast and Icecast servers.</summary>
    public static class ServerInfo
    {
        private static readonly HttpClient http = new(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(6) }) { Timeout = TimeSpan.FromSeconds(8) };
        static ServerInfo() { http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; HowlCastPlayer/1.0)"); }

        public sealed record DiscoveredStream(string Name, string Url, string Genre, string Title, int Bitrate, int Listeners, bool Up);

        public static string BaseUrl(string streamUrl)
        {
            var u = new Uri(streamUrl);
            return $"{u.Scheme}://{u.Authority}";
        }

        /// <summary>Lists the streams on a HowlCast, SHOUTcast v2 or Icecast server.</summary>
        public static async Task<List<DiscoveredStream>> DiscoverAsync(string serverUrl, CancellationToken ct)
        {
            if (!serverUrl.Contains("://")) serverUrl = "http://" + serverUrl;
            var b = BaseUrl(serverUrl);
            var result = new List<DiscoveredStream>();
            // HowlCast Server
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync(b + "/api/status", ct));
                foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
                    result.Add(new DiscoveredStream(s.GetProperty("name").GetString() ?? "", b + s.GetProperty("path").GetString(), s.GetProperty("genre").GetString() ?? "",
                        s.GetProperty("title").GetString() ?? "", s.GetProperty("bitrate").GetInt32(), s.GetProperty("listeners").GetInt32(), s.GetProperty("up").GetBoolean()));
                if (result.Count > 0) return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            // Icecast
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync(b + "/status-json.xsl", ct));
                var src = doc.RootElement.GetProperty("icestats");
                if (src.TryGetProperty("source", out var s))
                {
                    IEnumerable<System.Text.Json.JsonElement> items = s.ValueKind == System.Text.Json.JsonValueKind.Array ? s.EnumerateArray() : new[] { s };
                    foreach (var x in items)
                    {
                        string Str(string k) => x.TryGetProperty(k, out var v) ? v.ToString() : "";
                        int Int(string k) => x.TryGetProperty(k, out var v) && int.TryParse(v.ToString(), out var n) ? n : 0;
                        result.Add(new DiscoveredStream(Str("server_name"), Str("listenurl"), Str("genre"), Str("title"), Int("bitrate"), Int("listeners"), true));
                    }
                }
                if (result.Count > 0) return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            // SHOUTcast v2
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync(b + "/statistics?json=1", ct));
                foreach (var s in doc.RootElement.GetProperty("streams").EnumerateArray())
                {
                    string Str(string k) => s.TryGetProperty(k, out var v) ? v.ToString() : "";
                    int Int(string k) => s.TryGetProperty(k, out var v) && int.TryParse(v.ToString(), out var n) ? n : 0;
                    string path = Str("streampath"); if (path.Length == 0) path = "/stream/" + Int("id") + "/";
                    result.Add(new DiscoveredStream(Str("servertitle"), b + path, Str("servergenre"), Str("songtitle"), Int("bitrate"), Int("currentlisteners"), Str("streamstatus") == "1"));
                }
                if (result.Count > 0) return result;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { }
            // single stream at the address given (SHOUTcast v1 or plain stream)
            result.Add(new DiscoveredStream("", serverUrl, "", "", 0, -1, true));
            return result;
        }

        /// <summary>Current listener count for a stream URL, or -1 if the server does not say.</summary>
        public static async Task<int> ListenersAsync(string streamUrl, CancellationToken ct)
        {
            try
            {
                var list = await DiscoverAsync(streamUrl, ct);
                var path = new Uri(streamUrl).AbsolutePath.TrimEnd('/', ';');
                var match = list.FirstOrDefault(s => Uri.TryCreate(s.Url, UriKind.Absolute, out var u) && u.AbsolutePath.TrimEnd('/', ';').Equals(path, StringComparison.OrdinalIgnoreCase))
                            ?? (list.Count == 1 ? list[0] : null);
                return match?.Listeners ?? -1;
            }
            catch { return -1; }
        }
    }
}
