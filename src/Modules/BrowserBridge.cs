using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Sill
{
    public class BridgeTab
    {
        public string TabId = "", Title = "", Artist = "", App = "", ArtUrl = "", VideoId = "";
        public bool Playing;
        public double PositionMs, DurationMs;
        public DateTime UpdatedUtc;
    }

    public class BridgeLyricLine
    {
        public double TimeMs;
        public string Text = "";
    }

    public class BridgeLyrics
    {
        public string TrackKey = "", Source = "", Plain = "";
        public bool HasLyrics, Synced;
        public int ActiveIndex = -1;
        public long Version;
        public List<BridgeLyricLine> Lines = new List<BridgeLyricLine>();
    }

    public static class BrowserBridge
    {
        const int Port = 47891;
        const string Token = "sill_3b93cb8df2ff6e54339d09a62f4ef2f1";
        // Token/header cu cua extension truoc khi doi ten Hien -> Sill (giu de tab cu chua kip reload van gui duoc).
        const string LegacyToken = "hien_3b93cb8df2ff6e54339d09a62f4ef2f1";
        // Có thể siết chặt thành "chrome-extension://bokpkenopnnedkmilmcepmnidkkoeklc" nếu muốn khóa cứng 1 ID
        const string AllowedOriginPrefix = "chrome-extension://";
        // Nếu YouTube đổi yêu cầu phiên bản client ANDROID_MUSIC, chỉ cần sửa 1 hằng số này
        const string AndroidMusicClientVersion = "7.27.52";
        const string WebRemixClientVersionFallback = "1.20260101.01.00";

        static readonly object sync = new object();
        static readonly Dictionary<string, BridgeTab> tabs = new Dictionary<string, BridgeTab>();
        static readonly Dictionary<string, BridgeLyrics> lyricsByTab = new Dictionary<string, BridgeLyrics>();
        static readonly Dictionary<string, BridgeLyrics> lyricsByTrack = new Dictionary<string, BridgeLyrics>();
        static bool lyricsCacheLoaded;
        static readonly Dictionary<string, string> pendingCmds = new Dictionary<string, string>();
        static readonly Dictionary<string, string> pendingLyricCmds = new Dictionary<string, string>();
        static readonly Dictionary<string, DateTime> spotifyColorAsked = new Dictionary<string, DateTime>();
        static readonly Dictionary<string, DateTime> ytmAttempted = new Dictionary<string, DateTime>();
        static readonly List<string> ytmAttemptOrder = new List<string>();
        static long lyricSeq;
        static int ytmActiveCount;

        static TcpListener listener;
        static Thread thread;
        static volatile bool running;
        static Action onChange;

        public static void Start(Action changed)
        {
            if (running) return;
            onChange = changed;
            lock (sync) { EnsureLyricsCacheLoaded(); }
            try { ServicePointManager.SecurityProtocol |= (SecurityProtocolType)3072; } catch { }   // TLS 1.2
            try
            {
                listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start();
                running = true;
                thread = new Thread(AcceptLoop) { IsBackground = true, Name = "SillBridge" };
                thread.Start();
            }
            catch (Exception e) { running = false; Store.Log(e); }
        }

        public static void Stop()
        {
            running = false;
            try { if (listener != null) listener.Stop(); } catch { }
        }

        public static List<BridgeTab> Snapshot()
        {
            var list = new List<BridgeTab>();
            DateTime now = DateTime.UtcNow;
            // Hidden/paused tabs get timer-throttled (down to ~1 push/min); keep their tab+lyrics alive long enough.
            DateTime cutoff = now.AddSeconds(-180);
            lock (sync)
            {
                var stale = new List<string>();
                foreach (var kv in tabs)
                {
                    if (kv.Value.UpdatedUtc < cutoff) { stale.Add(kv.Key); continue; }
                    list.Add(new BridgeTab
                    {
                        TabId = kv.Value.TabId,
                        Title = kv.Value.Title,
                        Artist = kv.Value.Artist,
                        App = kv.Value.App,
                        ArtUrl = kv.Value.ArtUrl,
                        VideoId = kv.Value.VideoId,
                        Playing = kv.Value.Playing && (now - kv.Value.UpdatedUtc) <= TimeSpan.FromSeconds(12),
                        PositionMs = kv.Value.PositionMs,
                        DurationMs = kv.Value.DurationMs,
                        UpdatedUtc = kv.Value.UpdatedUtc
                    });
                }
                for (int i = 0; i < stale.Count; i++)
                {
                    tabs.Remove(stale[i]);
                    lyricsByTab.Remove(stale[i]);
                }
            }
            return list;
        }

        public static BridgeTab GetTab(string tabId)
        {
            if (string.IsNullOrEmpty(tabId)) return null;
            lock (sync)
            {
                BridgeTab t;
                if (!tabs.TryGetValue(tabId, out t) || t == null) return null;
                return new BridgeTab
                {
                    TabId = t.TabId,
                    Title = t.Title,
                    Artist = t.Artist,
                    App = t.App,
                    ArtUrl = t.ArtUrl,
                    VideoId = t.VideoId,
                    Playing = t.Playing,
                    PositionMs = t.PositionMs,
                    DurationMs = t.DurationMs,
                    UpdatedUtc = t.UpdatedUtc
                };
            }
        }

        public static BridgeLyrics GetLyrics(string tabId, string title, string artist, string app)
        {
            string t = (title ?? "").Trim();
            string a = (artist ?? "").Trim();
            string expectedKey = (app ?? "") + "|" + t + "|" + a;
            lock (sync)
            {
                EnsureLyricsCacheLoaded();
                // Uu tien ban synced cua cung bai (khop title+artist, bat ke app prefix) truoc ban plain cua tab
                BridgeLyrics synced;
                if (TryGetCachedSyncedLocked(expectedKey, out synced)) return synced;
                BridgeLyrics lyr;
                if (!string.IsNullOrEmpty(tabId) && lyricsByTab.TryGetValue(tabId, out lyr) && lyr != null &&
                    string.Equals(lyr.TrackKey, expectedKey, StringComparison.OrdinalIgnoreCase))
                    return lyr;
                BridgeLyrics cached;
                if (lyricsByTrack.TryGetValue(expectedKey, out cached) && cached != null && cached.HasLyrics)
                    return cached;
                if (t.Length > 0)
                {
                    // SMTC/Edge co the hien cung bai voi app khac (vd "Microsoft Edge" vs "Spotify Web")
                    string suffix = "|" + t + "|" + a;
                    foreach (var kv in lyricsByTrack)
                    {
                        if (kv.Value == null || !kv.Value.HasLyrics) continue;
                        if (kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) return kv.Value;
                    }
                }
                return null;
            }
        }

        // Tim ban synced trong cache cho cung bai: khop exact key hoac cung "|title|artist" (khac app prefix).
        static bool TryGetCachedSyncedLocked(string key, out BridgeLyrics synced)
        {
            synced = null;
            if (string.IsNullOrEmpty(key)) return false;
            BridgeLyrics exact;
            if (lyricsByTrack.TryGetValue(key, out exact) && exact != null &&
                exact.HasLyrics && exact.Synced && exact.Lines != null && exact.Lines.Count > 0)
            {
                synced = exact;
                return true;
            }
            int first = key.IndexOf('|');
            if (first > 0)
            {
                string suffix = key.Substring(first);
                BridgeLyrics any = null;
                foreach (var kv in lyricsByTrack)
                {
                    BridgeLyrics v = kv.Value;
                    if (v == null || !v.HasLyrics || !v.Synced || v.Lines == null || v.Lines.Count == 0) continue;
                    if (!kv.Key.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) continue;
                    // Uu tien ban color-lyrics cua Spotify (timestamp goc) hon LRCLIB.
                    if (!string.IsNullOrEmpty(v.Source) && v.Source.StartsWith("spotify-color", StringComparison.OrdinalIgnoreCase))
                    {
                        synced = v;
                        return true;
                    }
                    if (any == null) any = v;
                }
                if (any != null) { synced = any; return true; }
            }
            return false;
        }

        // ---- Spotify desktop: nho extension (tab Spotify Web) lay color-lyrics qua Spotify Web API ----
        // Extension tra ket qua ve /slyrics-result voi key "Spotify|title|artist" (khong qua lyricsByTab).
        public static void QueueSpotifyColorLyrics(string title, string artist, double durationMs)
        {
            string t = CleanCmdPart(title);
            if (t.Length == 0) return;
            string a = CleanCmdPart(artist);
            string key = "Spotify|" + t + "|" + a;
            string target = null;
            DateTime now = DateTime.UtcNow;
            lock (sync)
            {
                EnsureLyricsCacheLoaded();
                BridgeLyrics cached;
                if (lyricsByTrack.TryGetValue(key, out cached) && cached != null && cached.HasLyrics &&
                    !string.IsNullOrEmpty(cached.Source) && cached.Source.StartsWith("spotify-color", StringComparison.OrdinalIgnoreCase))
                    return;
                BridgeLyrics shared;
                if (TryGetCachedSyncedLocked(key, out shared) && shared != null &&
                    !string.IsNullOrEmpty(shared.Source) && shared.Source.StartsWith("spotify-color", StringComparison.OrdinalIgnoreCase))
                    return;

                DateTime last;
                if (spotifyColorAsked.TryGetValue(key, out last) && (now - last).TotalSeconds < 45) return;

                // Uu tien tab Spotify Web, sau do bat ky tab extension nao (background service worker xu ly lenh).
                string fallback = null; DateTime fallbackAt = DateTime.MinValue;
                string playFallback = null; DateTime playFallbackAt = DateTime.MinValue;
                foreach (var kv in tabs)
                {
                    BridgeTab tb = kv.Value;
                    if (tb == null || tb.UpdatedUtc < now.AddSeconds(-120)) continue;
                    if (string.IsNullOrEmpty(tb.Title)) continue;
                    bool isSp = string.Equals(tb.App, "Spotify Web", StringComparison.OrdinalIgnoreCase);
                    bool tkNewer = fallback == null || tb.UpdatedUtc > fallbackAt;
                    if (isSp && tb.Playing) { target = kv.Key; break; }
                    if (isSp && (target == null || !IsPlayTab(target) || tb.UpdatedUtc > TabTime(target))) target = kv.Key;
                    if (!isSp)
                    {
                        if (tb.Playing && (playFallback == null || tb.UpdatedUtc > playFallbackAt)) { playFallback = kv.Key; playFallbackAt = tb.UpdatedUtc; }
                        if (tkNewer) { fallback = kv.Key; fallbackAt = tb.UpdatedUtc; }
                    }
                }
                if (target == null) target = playFallback ?? fallback;
                if (target == null) return;

                if (spotifyColorAsked.Count > 128) spotifyColorAsked.Clear();
                spotifyColorAsked[key] = now;
                long dur = (long)Math.Round(Math.Max(0, durationMs));
                pendingLyricCmds[target] = "slyrics\t" + t + "\t" + a + "\t" + dur.ToString(CultureInfo.InvariantCulture);
            }
        }

        static bool IsPlayTab(string tabId)
        {
            BridgeTab tb;
            return tabs.TryGetValue(tabId, out tb) && tb != null && tb.Playing;
        }

        static DateTime TabTime(string tabId)
        {
            BridgeTab tb;
            return tabs.TryGetValue(tabId, out tb) && tb != null ? tb.UpdatedUtc : DateTime.MinValue;
        }

        static string CleanCmdPart(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string r = s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
            return r.Length > 200 ? r.Substring(0, 200) : r;
        }

        // Tim cover theo ten bai + ca si khi nguon phat khong tra artwork (SMTC thumbnail null).
        // Uu tien Deezer (tra dung ca ban remix/EP), sau do iTunes; bat buoc khop ca title lan artist.
        public static void FetchSearchArt(string title, string artist, Action<byte[]> cb)
        {
            string t = (title ?? "").Trim();
            if (t.Length == 0) { cb(null); return; }
            string a = (artist ?? "").Trim();
            Task.Run(delegate
            {
                string art = "";
                try { art = FindDeezerCover(t, a); } catch { art = ""; }
                if (art.Length == 0)
                {
                    try { art = FindItunesCover(t, a); } catch { art = ""; }
                }
                if (art.Length == 0) { cb(null); return; }
                FetchArt(art, cb);
            });
        }

        static string FindDeezerCover(string title, string artist)
        {
            string q = Uri.EscapeDataString(title + (artist.Length > 0 ? " " + artist : ""));
            string json = LrclibGet("https://api.deezer.com/search?q=" + q + "&limit=8", 1);
            var root = MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null) return "";
            object dataObj;
            if (!root.TryGetValue("data", out dataObj)) return "";
            var data = dataObj as List<object>;
            if (data == null) return "";
            string fuzzy = "";
            for (int i = 0; i < data.Count; i++)
            {
                var item = data[i] as Dictionary<string, object>;
                if (item == null) continue;
                string ct = GetStr(item, "title");
                if (!LrcTitlesMatch(title, ct)) continue;
                object artistObj;
                var ar = item.TryGetValue("artist", out artistObj) ? artistObj as Dictionary<string, object> : null;
                string ca = GetStr(ar, "name");
                if (artist.Length > 0 && (ca.Length == 0 || !LrcArtistsOverlap(artist, ca))) continue;
                object albumObj;
                var album = item.TryGetValue("album", out albumObj) ? albumObj as Dictionary<string, object> : null;
                string cover = GetStr(album, "cover_big");
                if (cover.Length == 0) cover = GetStr(album, "cover_xl");
                if (cover.Length == 0) cover = GetStr(album, "cover_medium");
                if (cover.Length == 0) continue;
                if (NormLrcText(CleanLrcTitle(title)) == NormLrcText(CleanLrcTitle(ct))) return cover;
                if (fuzzy.Length == 0) fuzzy = cover;
            }
            return fuzzy;
        }

        static string FindItunesCover(string title, string artist)
        {
            string q = Uri.EscapeDataString(title + (artist.Length > 0 ? " " + artist : ""));
            string json = LrclibGet("https://itunes.apple.com/search?term=" + q + "&media=music&entity=song&limit=8", 1);
            var root = MiniJson.Parse(json) as Dictionary<string, object>;
            if (root == null) return "";
            object resObj;
            if (!root.TryGetValue("results", out resObj)) return "";
            var rows = resObj as List<object>;
            if (rows == null) return "";
            string fuzzy = "";
            for (int i = 0; i < rows.Count; i++)
            {
                var item = rows[i] as Dictionary<string, object>;
                if (item == null) continue;
                string ct = GetStr(item, "trackName");
                if (!LrcTitlesMatch(title, ct)) continue;
                string ca = GetStr(item, "artistName");
                if (artist.Length > 0 && (ca.Length == 0 || !LrcArtistsOverlap(artist, ca))) continue;
                string cover = GetStr(item, "artworkUrl100");
                if (cover.Length == 0) continue;
                cover = cover.Replace("100x100bb", "600x600bb");
                if (NormLrcText(CleanLrcTitle(title)) == NormLrcText(CleanLrcTitle(ct))) return cover;
                if (fuzzy.Length == 0) fuzzy = cover;
            }
            return fuzzy;
        }

        // ---- Lyrics cho app desktop (SMTC, vd Spotify.exe): tra LRCLIB khi cache khong co ----
        static readonly HashSet<string> smtcLyricsQueued = new HashSet<string>();

        public static void QueueSmtcLyrics(string trackKey, string title, string artist, string app)
        {
            string t = (title ?? "").Trim();
            if (t.Length == 0 || string.IsNullOrEmpty(trackKey)) return;
            string a = (artist ?? "").Trim();
            string expectedKey = (app ?? "") + "|" + t + "|" + a;
            lock (sync)
            {
                EnsureLyricsCacheLoaded();
                if (smtcLyricsQueued.Contains(trackKey)) return;
                BridgeLyrics cached;
                if (lyricsByTrack.TryGetValue(expectedKey, out cached) && cached != null && cached.HasLyrics)
                {
                    // Da co ban synced thi thoi; plain (vd ytm-web-plain/lrclib-plain) van thu LRCLIB de co timestamp.
                    if (cached.Synced && cached.Lines != null && cached.Lines.Count > 0) return;
                }
                if (smtcLyricsQueued.Count > 256) smtcLyricsQueued.Clear();
                smtcLyricsQueued.Add(trackKey);
            }
            Task.Run(delegate
            {
                List<BridgeLyricLine> synced = null;
                string plain = "";
                try { synced = TryFetchLrclibSynced(t, a, 0); } catch { synced = null; }
                if (synced == null || synced.Count == 0)
                {
                    try { plain = TryFetchLrclibPlain(t, a); } catch { plain = ""; }
                }
                bool isSynced = synced != null && synced.Count > 0;
                if (!isSynced && string.IsNullOrWhiteSpace(plain)) return;
                var entry = new BridgeLyrics
                {
                    TrackKey = expectedKey,
                    Version = Interlocked.Increment(ref lyricSeq),
                    HasLyrics = true,
                    Synced = isSynced,
                    Source = isSynced ? "lrclib" : "lrclib-plain",
                    Plain = isSynced ? "" : plain
                };
                if (isSynced) entry.Lines = synced;
                lock (sync)
                {
                    BridgeLyrics existing;
                    if (lyricsByTrack.TryGetValue(expectedKey, out existing) && existing != null)
                    {
                        // Khong ghi de color-lyrics synced that (nguon chinh cua Spotify desktop) bang LRCLIB.
                        if (existing.HasLyrics && existing.Synced && !string.IsNullOrEmpty(existing.Source) &&
                            existing.Source.StartsWith("spotify-color", StringComparison.OrdinalIgnoreCase)) return;
                        if (existing.Synced && !isSynced) return;
                    }
                    lyricsByTrack[expectedKey] = entry;
                    SaveLyricsCache();
                }
            });
        }

        static string TryFetchLrclibPlain(string title, string artist)
        {
            try
            {
                string qTitle = CleanLrcTitle(title);
                string qArtist = NormalizeLrcArtist(artist);
                if (qTitle.Length == 0) return "";
                string query = "track_name=" + Uri.EscapeDataString(qTitle);
                if (qArtist.Length > 0) query += "&artist_name=" + Uri.EscapeDataString(qArtist);
                string json = LrclibGet("https://lrclib.net/api/get?" + query, 2);
                if (json.Length == 0 && qArtist.Length > 0) json = LrclibGet("https://lrclib.net/api/search?" + query, 1);
                if (json.Length == 0) return "";
                var rows = new List<Dictionary<string, object>>();
                object parsed = MiniJson.Parse(json);
                var one = parsed as Dictionary<string, object>;
                if (one != null) rows.Add(one);
                var many = parsed as List<object>;
                if (many != null)
                {
                    for (int i = 0; i < many.Count; i++)
                    {
                        var row = many[i] as Dictionary<string, object>;
                        if (row != null) rows.Add(row);
                    }
                }
                for (int i = 0; i < rows.Count; i++)
                {
                    string rTitle = GetStr(rows[i], "trackName");
                    if (!LrcTitlesMatch(qTitle, rTitle)) continue;
                    string rArtist = GetStr(rows[i], "artistName");
                    if (qArtist.Length > 0 && rArtist.Length > 0 && !LrcArtistsOverlap(qArtist, rArtist)) continue;
                    string plain = GetStr(rows[i], "plainLyrics");
                    if (!string.IsNullOrWhiteSpace(plain)) return plain;
                }
                return "";
            }
            catch { return ""; }
        }

        static void EnsureLyricsCacheLoaded()
        {
            if (lyricsCacheLoaded) return;
            lyricsCacheLoaded = true;
            try
            {
                var saved = Store.Load<Dictionary<string, BridgeLyrics>>("bridge-lyrics");
                if (saved == null) return;
                foreach (var kv in saved)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null || !kv.Value.HasLyrics) continue;
                    // ytm-dom co the la loi bai cu con sot tren trang YTM: khong nap lai.
                    if (string.Equals(kv.Value.Source, "ytm-dom", StringComparison.OrdinalIgnoreCase)) continue;
                    lyricsByTrack[kv.Key] = kv.Value;
                }
            }
            catch { }
        }

        static void SaveLyricsCache()
        {
            try { Store.Save("bridge-lyrics", new Dictionary<string, BridgeLyrics>(lyricsByTrack)); } catch { }
        }

        public static void EnqueueCmd(string tabId, string cmd)
        {
            if (string.IsNullOrEmpty(tabId) || string.IsNullOrEmpty(cmd)) return;
            lock (sync) pendingCmds[tabId] = cmd;
        }

        public static void FetchArt(string url, Action<byte[]> cb)
        {
            Task.Run(delegate
            {
                if (string.IsNullOrEmpty(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                { cb(null); return; }
                try
                {
                    string reqUrl = url;
                    try
                    {
                        var uri = new Uri(url);
                        string host = uri.Host.ToLowerInvariant();
                        // YouTube artwork URLs carry sqp/rs params that make ytimg return AVIF; WPF cannot decode AVIF.
                        // Use mqdefault.jpg (16:9, no letterbox bars, ~half size of hqdefault) so square crop is clean and light.
                        if (host == "ytimg.com" || host.EndsWith(".ytimg.com") ||
                            host == "youtube.com" || host.EndsWith(".youtube.com"))
                        {
                            string path = uri.AbsolutePath;
                            int slash = path.LastIndexOf('/');
                            string file = slash >= 0 ? path.Substring(slash + 1).ToLowerInvariant() : "";
                            bool ytThumb = file == "default.jpg" || file == "mqdefault.jpg" || file == "hqdefault.jpg" ||
                                           file == "sddefault.jpg" || file == "maxresdefault.jpg" ||
                                           file.StartsWith("hq720") || file.StartsWith("maxres");
                            if (ytThumb)
                                reqUrl = "https://" + uri.Authority + (slash >= 0 ? path.Substring(0, slash + 1) : "/") + "mqdefault.jpg";
                            else if (uri.Query.Length > 0)
                                reqUrl = uri.GetLeftPart(UriPartial.Path);
                        }
                    }
                    catch { }
                    var req = (HttpWebRequest)WebRequest.Create(reqUrl);
                    req.Timeout = 5000;
                    req.ReadWriteTimeout = 5000;
                    req.UserAgent = "Sill/1.1";
                    req.Accept = "image/jpeg,image/png,image/gif;q=0.9,*/*;q=0.1";
                    using (var resp = req.GetResponse())
                    using (var s = resp.GetResponseStream())
                    using (var ms = new MemoryStream())
                    {
                        byte[] buf = new byte[8192];
                        int n, total = 0;
                        while ((n = s.Read(buf, 0, buf.Length)) > 0)
                        {
                            total += n;
                            if (total > 4 * 1024 * 1024) { cb(null); return; }
                            ms.Write(buf, 0, n);
                        }
                        cb(ms.ToArray());
                    }
                }
                catch (Exception e) { Store.Log(e); cb(null); }
            });
        }

        static void AcceptLoop()
        {
            while (running)
            {
                try
                {
                    var client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(delegate { Handle(client); });
                }
                catch (SocketException) { if (!running) break; }
                catch (Exception e) { Store.Log(e); }
            }
        }

        static void Handle(TcpClient client)
        {
            using (client)
            {
                try
                {
                    client.ReceiveTimeout = 2500;
                    client.SendTimeout = 2500;
                    var ns = client.GetStream();
                    int headerEnd;
                    byte[] raw = ReadHttpRequest(ns, out headerEnd);
                    if (raw == null || headerEnd <= 0) return;

                    string head = Encoding.ASCII.GetString(raw, 0, headerEnd - 4);
                    string[] lines = head.Split(new[] { "\r\n" }, StringSplitOptions.None);
                    if (lines.Length == 0) { WriteReply(ns, "400 Bad Request", "", null); return; }

                    string[] reqLine = lines[0].Split(' ');
                    if (reqLine.Length < 2) { WriteReply(ns, "400 Bad Request", "", null); return; }
                    string method = reqLine[0];
                    string path = reqLine[1];
                    int qIdx = path.IndexOf('?');
                    if (qIdx >= 0) path = path.Substring(0, qIdx);

                    string origin = "", token = "";
                    for (int i = 1; i < lines.Length; i++)
                    {
                        int col = lines[i].IndexOf(':');
                        if (col <= 0) continue;
                        string k = lines[i].Substring(0, col).Trim();
                        string v = lines[i].Substring(col + 1).Trim();
                        if (k.Equals("Origin", StringComparison.OrdinalIgnoreCase)) origin = v;
                        else if (k.Equals("X-Sill-Token", StringComparison.OrdinalIgnoreCase) ||
                                 k.Equals("X-Hien-Token", StringComparison.OrdinalIgnoreCase)) token = v;
                    }

                    if (origin.Length > 0 && !origin.StartsWith(AllowedOriginPrefix, StringComparison.OrdinalIgnoreCase))
                    { WriteReply(ns, "403 Forbidden", "", null); return; }

                    if (method == "OPTIONS")
                    {
                        if (origin.Length == 0) { WriteReply(ns, "403 Forbidden", "", null); return; }
                        WriteReply(ns, "204 No Content", "", origin);
                        return;
                    }

                    if (method != "POST") { WriteReply(ns, "405 Method Not Allowed", "", null); return; }
                    if (token != Token && token != LegacyToken) { WriteReply(ns, "403 Forbidden", "", null); return; }

                    string body = raw.Length > headerEnd ? Encoding.UTF8.GetString(raw, headerEnd, raw.Length - headerEnd) : "";
                    var form = ParseForm(body);
                    string tabId;
                    if (!form.TryGetValue("tabId", out tabId) || tabId.Length == 0)
                    { WriteReply(ns, "400 Bad Request", "", origin); return; }

                    string replyCmd = "";
                    if (path == "/close")
                    {
                        lock (sync)
                        {
                            tabs.Remove(tabId);
                            lyricsByTab.Remove(tabId);
                            pendingCmds.Remove(tabId);
                            pendingLyricCmds.Remove(tabId);
                        }
                        if (onChange != null) onChange();
                    }
                    else if (path == "/media")
                    {
                        string title = Get(form, "title");
                        lock (sync)
                        {
                            if (title.Length == 0)
                            {
                                tabs.Remove(tabId);
                                lyricsByTab.Remove(tabId);
                                pendingCmds.Remove(tabId);
                                pendingLyricCmds.Remove(tabId);
                            }
                            else
                            {
                                double pos = 0, dur = 0;
                                double.TryParse(Get(form, "pos"), NumberStyles.Any, CultureInfo.InvariantCulture, out pos);
                                double.TryParse(Get(form, "dur"), NumberStyles.Any, CultureInfo.InvariantCulture, out dur);
                                tabs[tabId] = new BridgeTab
                                {
                                    TabId = tabId,
                                    Title = title,
                                    Artist = Get(form, "artist"),
                                    App = Get(form, "app"),
                                    ArtUrl = Get(form, "art"),
                                    VideoId = Get(form, "vid"),
                                    Playing = Get(form, "playing") == "1",
                                    PositionMs = pos,
                                    DurationMs = dur,
                                    UpdatedUtc = DateTime.UtcNow
                                };
                                if (pendingCmds.TryGetValue(tabId, out replyCmd)) pendingCmds.Remove(tabId);
                                else replyCmd = "";
                                string lyricCmd;
                                if (pendingLyricCmds.TryGetValue(tabId, out lyricCmd) && !string.IsNullOrEmpty(lyricCmd))
                                {
                                    pendingLyricCmds.Remove(tabId);
                                    replyCmd = replyCmd.Length > 0 ? replyCmd + "\n" + lyricCmd : lyricCmd;
                                }
                            }
                        }
                        if (onChange != null) onChange();
                    }
                    else if (path == "/lyrics")
                    {
                        string key = Get(form, "key");
                        bool hasLyrics = Get(form, "hasLyrics") == "1";
                        bool synced = Get(form, "synced") == "1";
                        string source = Get(form, "source");
                        string linesRaw = Get(form, "lines");
                        string plain = Get(form, "plain");
                        int activeIdx = -1;
                        int.TryParse(Get(form, "activeIdx"), out activeIdx);
                        // DOM scrape cua YTM hay dinh loi bai truoc -> bo, roi xin lai LRCLIB/Android.
                        bool staleYtmDom = string.Equals(source, "ytm-dom", StringComparison.OrdinalIgnoreCase);
                        if (staleYtmDom) { hasLyrics = false; plain = ""; }

                        var parsed = (hasLyrics && synced) ? ParseTimedLines(linesRaw) : new List<BridgeLyricLine>();
                        bool effectiveSynced = hasLyrics && synced && parsed.Count > 0;
                        if (synced && parsed.Count == 0) hasLyrics = false;

                        bool needYtmFallback = false;
                        lock (sync)
                        {
                            BridgeLyrics existing;
                            bool hasExisting = lyricsByTab.TryGetValue(tabId, out existing) && existing != null;
                            bool sameTrack = hasExisting && string.Equals(existing.TrackKey, key, StringComparison.OrdinalIgnoreCase);
                            bool allowReplace =
                                string.Equals(source, "spotify-clear", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(source, "spotify-dom", StringComparison.OrdinalIgnoreCase) ||
                                (hasExisting && string.Equals(existing.Source, "spotify-color-tentative", StringComparison.OrdinalIgnoreCase));

                            BridgeLyrics trackSynced;
                            bool cachedSynced = TryGetCachedSyncedLocked(key, out trackSynced);

                            // Không để bản plain/rỗng (vd từ DOM hoặc WEB_REMIX) ghi đè bản synced đã có của cùng bài hát
                            bool keepExistingSynced = !effectiveSynced && !allowReplace &&
                                ((sameTrack && existing.Synced) || cachedSynced);
                            needYtmFallback = hasLyrics && !effectiveSynced && !keepExistingSynced &&
                                !string.IsNullOrEmpty(key) && source.StartsWith("ytm-", StringComparison.OrdinalIgnoreCase);
                            bool changed = false;
                            if (!keepExistingSynced)
                            {
                                string newPlain = (hasLyrics && !effectiveSynced) ? plain : "";
                                bool identical = hasExisting && sameTrack &&
                                    existing.HasLyrics == hasLyrics &&
                                    existing.Synced == effectiveSynced &&
                                    existing.ActiveIndex == activeIdx &&
                                    string.Equals(existing.Source ?? "", source ?? "", StringComparison.OrdinalIgnoreCase) &&
                                    string.Equals(existing.Plain ?? "", newPlain, StringComparison.Ordinal) &&
                                    SameLyricLines(existing.Lines, parsed);
                                if (!identical)
                                {
                                    var entry = new BridgeLyrics
                                    {
                                        TrackKey = key,
                                        Source = source,
                                        HasLyrics = hasLyrics,
                                        Synced = effectiveSynced,
                                        Lines = parsed,
                                        Plain = newPlain,
                                        ActiveIndex = activeIdx,
                                        Version = Interlocked.Increment(ref lyricSeq)
                                    };
                                    lyricsByTab[tabId] = entry;
                                    changed = true;
                                    if (!string.IsNullOrEmpty(key))
                                    {
                                        if (hasLyrics)
                                            lyricsByTrack[key] = entry;
                                        else
                                            lyricsByTrack.Remove(key);
                                        SaveLyricsCache();
                                    }
                                }
                            }
                            if (changed && onChange != null) onChange();
                        }
                        if (needYtmFallback || staleYtmDom)
                        {
                            string fbVid = "";
                            BridgeTab fbTab;
                            lock (sync)
                            {
                                if (tabs.TryGetValue(tabId, out fbTab) && fbTab != null) fbVid = fbTab.VideoId ?? "";
                            }
                            if (fbVid.Length > 0) QueueYtmAndroidLyrics(tabId, key, fbVid, "", "", "");
                        }
                    }
                    else if (path == "/lyrics-idx")
                    {
                        string key = Get(form, "key");
                        int activeIdx = -1;
                        int.TryParse(Get(form, "activeIdx"), out activeIdx);
                        bool updated = false;
                        lock (sync)
                        {
                            BridgeLyrics cur;
                            if (lyricsByTab.TryGetValue(tabId, out cur) &&
                                cur != null &&
                                cur.HasLyrics &&
                                !cur.Synced &&
                                string.Equals(cur.TrackKey, key, StringComparison.OrdinalIgnoreCase) &&
                                cur.ActiveIndex != activeIdx)
                            {
                                cur.ActiveIndex = activeIdx;
                                cur.Version = Interlocked.Increment(ref lyricSeq);
                                updated = true;
                            }
                        }
                        if (updated && onChange != null) onChange();
                    }
                    else if (path == "/slyrics-result")
                    {
                        // Ket qua color-lyrics cho Spotify desktop (extension fetch roi gui ve).
                        string key = Get(form, "key");
                        bool hasLyrics = Get(form, "hasLyrics") == "1";
                        bool synced = Get(form, "synced") == "1";
                        string source = Get(form, "source");
                        string linesRaw = Get(form, "lines");
                        string plain = Get(form, "plain");
                        if (!hasLyrics || string.IsNullOrEmpty(key) ||
                            !key.StartsWith("Spotify|", StringComparison.OrdinalIgnoreCase) ||
                            string.IsNullOrEmpty(source) ||
                            !source.StartsWith("spotify-color", StringComparison.OrdinalIgnoreCase))
                        { WriteReply(ns, "200 OK", "", origin); return; }

                        var parsed = synced ? ParseTimedLines(linesRaw) : new List<BridgeLyricLine>();
                        bool effectiveSynced = synced && parsed.Count > 0;
                        if (!effectiveSynced && string.IsNullOrWhiteSpace(plain))
                        { WriteReply(ns, "200 OK", "", origin); return; }

                        bool changed = false;
                        lock (sync)
                        {
                            EnsureLyricsCacheLoaded();
                            BridgeLyrics existing;
                            lyricsByTrack.TryGetValue(key, out existing);
                            bool existingColor = existing != null && existing.HasLyrics &&
                                !string.IsNullOrEmpty(existing.Source) &&
                                existing.Source.StartsWith("spotify-color", StringComparison.OrdinalIgnoreCase);
                            // Plain khong ghi de ban synced (LRCLIB hay color).
                            if (!effectiveSynced && existing != null && existing.HasLyrics && existing.Synced)
                            { WriteReply(ns, "200 OK", "", origin); return; }
                            string newPlain = effectiveSynced ? "" : plain;
                            bool identical = existingColor && existing.Synced == effectiveSynced &&
                                string.Equals(existing.Source ?? "", source ?? "", StringComparison.OrdinalIgnoreCase) &&
                                string.Equals(existing.Plain ?? "", newPlain, StringComparison.Ordinal) &&
                                SameLyricLines(existing.Lines, parsed);
                            if (!identical)
                            {
                                var entry = new BridgeLyrics
                                {
                                    TrackKey = key,
                                    Source = source,
                                    HasLyrics = true,
                                    Synced = effectiveSynced,
                                    Lines = parsed,
                                    Plain = newPlain,
                                    ActiveIndex = -1,
                                    Version = Interlocked.Increment(ref lyricSeq)
                                };
                                lyricsByTrack[key] = entry;
                                SaveLyricsCache();
                                changed = true;
                            }
                        }
                        if (changed && onChange != null) onChange();
                    }
                    else if (path == "/ytm-fallback")
                    {
                        string key = Get(form, "key");
                        string vid = Get(form, "vid");
                        string browseId = Get(form, "browseId");
                        string ytKey = Get(form, "ytKey");
                        string ytVer = Get(form, "ytVer");
                        if (vid.Length > 0 && key.Length > 0)
                        {
                            QueueYtmAndroidLyrics(tabId, key, vid, browseId, ytKey, ytVer);
                        }
                    }
                    else { WriteReply(ns, "404 Not Found", "", origin); return; }

                    WriteReply(ns, "200 OK", replyCmd, origin);
                }
                catch { }
            }
        }

        // ---- YOUTUBE / YOUTUBE MUSIC ANDROID_MUSIC SYNCED LYRICS FETCHER ----
        static void QueueYtmAndroidLyrics(string tabId, string trackKey, string vid, string browseId, string ytKey, string ytVer)
        {
            string dedupeKey = tabId + "|" + vid;
            string tabTitle = "", tabArtist = "";
            double tabDurMs = 0;
            lock (sync)
            {
                BridgeLyrics existing;
                if (lyricsByTab.TryGetValue(tabId, out existing) &&
                    existing != null &&
                    existing.Synced &&
                    string.Equals(existing.TrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
                BridgeLyrics cachedSynced;
                if (TryGetCachedSyncedLocked(trackKey, out cachedSynced))
                {
                    return;
                }
                if (ytmAttempted.ContainsKey(dedupeKey)) return;
                ytmAttempted[dedupeKey] = DateTime.UtcNow;
                ytmAttemptOrder.Add(dedupeKey);
                while (ytmAttemptOrder.Count > 40)
                {
                    string old = ytmAttemptOrder[0];
                    ytmAttemptOrder.RemoveAt(0);
                    ytmAttempted.Remove(old);
                }

                BridgeTab tb;
                if (tabs.TryGetValue(tabId, out tb) && tb != null)
                {
                    string tbKey = (tb.App ?? "") + "|" + (tb.Title ?? "") + "|" + (tb.Artist ?? "");
                    if (string.IsNullOrEmpty(trackKey) || string.Equals(tbKey, trackKey, StringComparison.OrdinalIgnoreCase))
                    {
                        tabTitle = tb.Title ?? "";
                        tabArtist = tb.Artist ?? "";
                        tabDurMs = tb.DurationMs;
                    }
                }
            }
            if (tabTitle.Length == 0 && !string.IsNullOrEmpty(trackKey))
            {
                string[] parts = trackKey.Split(new char[] { '|' }, 3);
                if (parts.Length >= 3)
                {
                    tabTitle = parts[1];
                    tabArtist = parts[2];
                }
            }

            if (Interlocked.Increment(ref ytmActiveCount) > 2)
            {
                Interlocked.Decrement(ref ytmActiveCount);
                return;
            }

            Task.Run(delegate
            {
                try
                {
                    // Nguồn chính: LRCLIB (lời đồng bộ LRC khớp tên bài + ca sĩ + thời lượng).
                    List<BridgeLyricLine> timed = TryFetchLrclibSynced(tabTitle, tabArtist, tabDurMs);
                    bool usedLrc = timed != null && timed.Count > 0;
                    string plain = "";

                    if (!usedLrc)
                    {
                        timed = new List<BridgeLyricLine>();
                        try
                        {
                            string bid = browseId ?? "";
                            if (bid.Length == 0)
                            {
                                string ver = string.IsNullOrEmpty(ytVer) ? WebRemixClientVersionFallback : ytVer;
                                string nextUrl = "https://music.youtube.com/youtubei/v1/next" +
                                    (!string.IsNullOrEmpty(ytKey) ? ("?key=" + Uri.EscapeDataString(ytKey)) : "");
                                string nextBody = "{\"context\":{\"client\":{\"clientName\":\"WEB_REMIX\",\"clientVersion\":\"" +
                                    JsonEscape(ver) + "\",\"hl\":\"vi\"}},\"videoId\":\"" + JsonEscape(vid) + "\"}";
                                string nextJson = PostJson(nextUrl, nextBody, "https://music.youtube.com");
                                if (!string.IsNullOrEmpty(nextJson))
                                {
                                    object root = MiniJson.Parse(nextJson);
                                    bid = FindBrowseId(root, 0) ?? "";
                                }
                            }

                            if (bid.Length > 0)
                            {
                                string browseUrl = "https://music.youtube.com/youtubei/v1/browse" +
                                    (!string.IsNullOrEmpty(ytKey) ? ("?key=" + Uri.EscapeDataString(ytKey)) : "");
                                string browseBody = "{\"context\":{\"client\":{\"clientName\":\"ANDROID_MUSIC\",\"clientVersion\":\"" +
                                    AndroidMusicClientVersion + "\",\"hl\":\"vi\"}},\"browseId\":\"" + JsonEscape(bid) + "\"}";
                                string browseJson = PostJson(browseUrl, browseBody, "https://music.youtube.com");
                                if (!string.IsNullOrEmpty(browseJson))
                                {
                                    object browseRoot = MiniJson.Parse(browseJson);
                                    timed = ExtractTimedLyrics(browseRoot);
                                    if (timed.Count == 0) plain = ExtractPlainRuns(browseRoot);
                                }
                            }
                        }
                        catch (Exception e) { Store.Log(e); }
                    }

                    bool foundSynced = timed != null && timed.Count > 0;
                    if (!foundSynced) timed = new List<BridgeLyricLine>();
                    if (!foundSynced && string.IsNullOrEmpty(plain)) return;

                    bool applied = false;
                    lock (sync)
                    {
                        BridgeTab curTab;
                        if (!tabs.TryGetValue(tabId, out curTab) || curTab == null) return;
                        if (!string.Equals(curTab.VideoId, vid, StringComparison.Ordinal)) return;

                        BridgeLyrics existing;
                        if (!foundSynced &&
                            lyricsByTab.TryGetValue(tabId, out existing) &&
                            existing != null &&
                            existing.HasLyrics &&
                            string.Equals(existing.TrackKey, trackKey, StringComparison.OrdinalIgnoreCase))
                        {
                            return;
                        }

                        var entry = new BridgeLyrics
                        {
                            TrackKey = trackKey,
                            Source = foundSynced ? (usedLrc ? "lrclib" : "ytm-android") : "ytm-android-plain",
                            HasLyrics = true,
                            Synced = foundSynced,
                            Lines = timed,
                            Plain = plain,
                            ActiveIndex = -1,
                            Version = Interlocked.Increment(ref lyricSeq)
                        };
                        lyricsByTab[tabId] = entry;
                        if (!string.IsNullOrEmpty(trackKey))
                        {
                            lyricsByTrack[trackKey] = entry;
                            SaveLyricsCache();
                        }
                        applied = true;
                    }
                    if (applied && onChange != null) onChange();
                }
                catch (Exception e) { Store.Log(e); }
                finally { Interlocked.Decrement(ref ytmActiveCount); }
            });
        }

        static string GetStr(Dictionary<string, object> d, string key)
        {
            object v;
            if (d != null && d.TryGetValue(key, out v) && v is string) return (string)v;
            return "";
        }

        static string NormLrcText(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            bool space = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsLetterOrDigit(c))
                {
                    if (space && sb.Length > 0) sb.Append(' ');
                    sb.Append(char.ToLowerInvariant(c));
                    space = false;
                }
                else if (c == '\'' || c == '\u2019')
                {
                    // bỏ dấu nháy để "don't" khớp "dont"
                }
                else space = true;
            }
            return sb.ToString();
        }

        static string NormalizeLrcArtist(string artist)
        {
            string s = (artist ?? "").Trim();
            if (s.Length == 0) return "";
            // YTM VN hien thi "A và B" -> LRCLIB chi khop "A, B".
            return s.Replace(" và ", ", ").Replace(" Và ", ", ").Replace(" VÀ ", ", ");
        }

        static string CleanLrcTitle(string title)
        {
            string s = (title ?? "").Trim();
            if (s.Length == 0) return "";
            var sb = new StringBuilder();
            int i = 0;
            while (i < s.Length)
            {
                char c = s[i];
                if (c == '(' || c == '[' || c == '{')
                {
                    char close = c == '(' ? ')' : (c == '[' ? ']' : '}');
                    int end = s.IndexOf(close, i + 1);
                    if (end > i)
                    {
                        string inner = s.Substring(i + 1, end - i - 1).ToLowerInvariant();
                        if (inner.Contains("official") || inner.Contains("lyric") || inner.Contains("audio") ||
                            inner.Contains("video") || inner.Contains("visualizer") || inner.Contains("m/v") ||
                            inner.Contains("remaster") || inner.Contains("color coded"))
                        {
                            i = end + 1;
                            continue;
                        }
                    }
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString().Trim();
        }

        static bool LrcTitlesMatch(string query, string candidate)
        {
            string a = NormLrcText(CleanLrcTitle(query));
            string b = NormLrcText(CleanLrcTitle(candidate));
            if (a.Length == 0 || b.Length == 0) return false;
            if (a == b) return true;
            string shorter = a.Length <= b.Length ? a : b;
            string longer = a.Length <= b.Length ? b : a;
            if (shorter.Length < 4) return false;
            return longer.StartsWith(shorter + " ", StringComparison.Ordinal) ||
                   longer.EndsWith(" " + shorter, StringComparison.Ordinal) ||
                   longer.Contains(" " + shorter + " ");
        }

        static string[] SplitLrcArtists(string artist)
        {
            string t = " " + (artist ?? "").ToLowerInvariant() + " ";
            t = t.Replace(" feat. ", ",").Replace(" feat ", ",").Replace(" ft. ", ",")
                 .Replace(" ft ", ",").Replace(" x ", ",");
            return t.Split(new char[] { ',', ';', '&', '/' }, StringSplitOptions.RemoveEmptyEntries);
        }

        static bool LrcArtistsOverlap(string a, string b)
        {
            string na = NormLrcText(a), nb = NormLrcText(b);
            if (na.Length == 0 || nb.Length == 0) return true;
            if (na == nb) return true;
            if (na.Length >= 3 && nb.Length >= 3 && (na.Contains(nb) || nb.Contains(na))) return true;
            string[] pa = SplitLrcArtists(a), pb = SplitLrcArtists(b);
            for (int i = 0; i < pa.Length; i++)
            {
                string x = NormLrcText(pa[i]);
                if (x.Length < 2) continue;
                for (int j = 0; j < pb.Length; j++)
                {
                    string y = NormLrcText(pb[j]);
                    if (y.Length < 2) continue;
                    if (x == y || (x.Length >= 3 && y.Length >= 3 && (x.Contains(y) || y.Contains(x)))) return true;
                }
            }
            return false;
        }

        static bool TryParseLrcTime(string tag, out double ms)
        {
            ms = 0;
            if (string.IsNullOrEmpty(tag)) return false;
            int colon = tag.IndexOf(':');
            if (colon <= 0 || colon >= tag.Length - 1) return false;
            int min;
            if (!int.TryParse(tag.Substring(0, colon), NumberStyles.Integer, CultureInfo.InvariantCulture, out min)) return false;
            string rest = tag.Substring(colon + 1).Replace(':', '.').Replace(',', '.');
            double sec;
            if (!double.TryParse(rest, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out sec)) return false;
            if (min < 0 || sec < 0 || sec >= 60) return false;
            ms = min * 60000.0 + sec * 1000.0;
            return true;
        }

        static List<BridgeLyricLine> ParseLrc(string lrc)
        {
            var list = new List<BridgeLyricLine>();
            if (string.IsNullOrEmpty(lrc)) return list;
            string[] rows = lrc.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            int offsetMs = 0;
            for (int i = 0; i < rows.Length; i++)
            {
                string t = rows[i].Trim();
                if (t.StartsWith("[offset:", StringComparison.OrdinalIgnoreCase))
                {
                    int end = t.IndexOf(']');
                    if (end > 8)
                    {
                        int off;
                        if (int.TryParse(t.Substring(8, end - 8).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out off))
                            offsetMs = off;
                    }
                }
            }

            for (int r = 0; r < rows.Length; r++)
            {
                string row = rows[r];
                int pos = 0;
                var times = new List<double>();
                while (pos < row.Length && row[pos] == '[')
                {
                    int end = row.IndexOf(']', pos + 1);
                    if (end < 0) break;
                    string tag = row.Substring(pos + 1, end - pos - 1).Trim();
                    double ms;
                    if (!TryParseLrcTime(tag, out ms)) break;
                    times.Add(Math.Max(0, ms + offsetMs));
                    pos = end + 1;
                }
                if (times.Count == 0 || pos >= row.Length) continue;
                string text = row.Substring(pos).Replace('\t', ' ').Trim();
                if (text.Length == 0) continue;
                for (int k = 0; k < times.Count; k++)
                {
                    list.Add(new BridgeLyricLine { TimeMs = times[k], Text = text });
                }
            }
            list.Sort(delegate(BridgeLyricLine a, BridgeLyricLine b) { return a.TimeMs.CompareTo(b.TimeMs); });
            var dedup = new List<BridgeLyricLine>(list.Count);
            BridgeLyricLine prev = null;
            for (int i = 0; i < list.Count; i++)
            {
                BridgeLyricLine cur = list[i];
                if (prev != null && Math.Abs(prev.TimeMs - cur.TimeMs) < 1 && string.Equals(prev.Text, cur.Text, StringComparison.Ordinal))
                    continue;
                dedup.Add(cur);
                prev = cur;
            }
            return dedup;
        }

        static string LrclibGet(string url, int attempts)
        {
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                try
                {
                    string s = Net.Get(url).GetAwaiter().GetResult();
                    if (!string.IsNullOrEmpty(s)) return s;
                }
                catch { }
            }
            return "";
        }

        static List<BridgeLyricLine> PickLrclibMatch(object root, string qTitle, string qArtist, double durationMs)
        {
            var rows = new List<Dictionary<string, object>>();
            var one = root as Dictionary<string, object>;
            if (one != null) rows.Add(one);
            var many = root as List<object>;
            if (many != null)
            {
                for (int i = 0; i < many.Count; i++)
                {
                    var row = many[i] as Dictionary<string, object>;
                    if (row != null) rows.Add(row);
                }
            }

            double wantDur = durationMs > 0 ? durationMs / 1000.0 : 0;
            List<BridgeLyricLine> best = null;
            double bestScore = double.MaxValue;
            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                string rTitle = GetStr(row, "trackName");
                string rArtist = GetStr(row, "artistName");
                string synced = GetStr(row, "syncedLyrics");
                if (synced.Length < 8) continue;
                if (!LrcTitlesMatch(qTitle, rTitle)) continue;
                if (qArtist.Length > 0 && rArtist.Length > 0 && !LrcArtistsOverlap(qArtist, rArtist)) continue;

                double rDur = 0;
                double.TryParse(GetStr(row, "duration"), NumberStyles.Any, CultureInfo.InvariantCulture, out rDur);
                double score = 0;
                if (wantDur > 1)
                {
                    if (rDur > 1)
                    {
                        score = Math.Abs(wantDur - rDur);
                        if (score > Math.Max(12.0, wantDur * 0.12)) continue;
                    }
                    else score = 20;
                }
                if (score >= bestScore) continue;
                var lines = ParseLrc(synced);
                if (lines.Count < 2) continue;
                bestScore = score;
                best = lines;
            }
            return best;
        }

        static List<BridgeLyricLine> TryFetchLrclibSynced(string title, string artist, double durationMs)
        {
            try
            {
                string qTitle = CleanLrcTitle(title);
                string qArtist = NormalizeLrcArtist(artist);
                if (qTitle.Length == 0) return null;
                string query = "track_name=" + Uri.EscapeDataString(qTitle);
                if (qArtist.Length > 0) query += "&artist_name=" + Uri.EscapeDataString(qArtist);

                // /api/get trả về 1 kết quả nhỏ (vài KB) nên nhanh và ổn định hơn /api/search.
                string json = LrclibGet("https://lrclib.net/api/get?" + query, 2);
                if (json.Length > 0)
                {
                    var best = PickLrclibMatch(MiniJson.Parse(json), qTitle, qArtist, durationMs);
                    if (best != null && best.Count > 0) return best;
                }
                if (qArtist.Length > 0)
                {
                    json = LrclibGet("https://lrclib.net/api/search?" + query, 1);
                    if (json.Length > 0)
                    {
                        var best = PickLrclibMatch(MiniJson.Parse(json), qTitle, qArtist, durationMs);
                        if (best != null && best.Count > 0) return best;
                    }
                }
                return null;
            }
            catch { return null; }
        }

        static string PostJson(string url, string jsonBody, string origin)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Method = "POST";
            req.ContentType = "application/json; charset=utf-8";
            req.Timeout = 8000;
            req.ReadWriteTimeout = 8000;
            req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
            req.UserAgent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36";
            if (!string.IsNullOrEmpty(origin)) req.Headers["Origin"] = origin;

            byte[] data = Encoding.UTF8.GetBytes(jsonBody);
            req.ContentLength = data.Length;
            using (var rs = req.GetRequestStream()) rs.Write(data, 0, data.Length);

            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var s = resp.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                byte[] buf = new byte[8192];
                int n, total = 0;
                while ((n = s.Read(buf, 0, buf.Length)) > 0)
                {
                    total += n;
                    if (total > 1536 * 1024) return null; // giới hạn 1.5 MB tránh tốn RAM
                    ms.Write(buf, 0, n);
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        static string JsonEscape(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '"') sb.Append("\\\"");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\t') sb.Append("\\t");
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static string FindBrowseId(object node, int depth)
        {
            if (node == null || depth > 50) return null;
            var dict = node as Dictionary<string, object>;
            if (dict != null)
            {
                object v;
                if (dict.TryGetValue("browseId", out v))
                {
                    string bid = v as string;
                    if (bid != null && bid.StartsWith("MPLYt_", StringComparison.Ordinal)) return bid;
                }
                foreach (var kv in dict)
                {
                    string found = FindBrowseId(kv.Value, depth + 1);
                    if (found != null) return found;
                }
                return null;
            }
            var arr = node as List<object>;
            if (arr != null)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    string found = FindBrowseId(arr[i], depth + 1);
                    if (found != null) return found;
                }
            }
            return null;
        }

        static List<object> FindArrayProp(object node, string propName, int depth)
        {
            if (node == null || depth > 50) return null;
            var dict = node as Dictionary<string, object>;
            if (dict != null)
            {
                object v;
                if (dict.TryGetValue(propName, out v))
                {
                    var arr = v as List<object>;
                    if (arr != null && arr.Count > 0) return arr;
                }
                foreach (var kv in dict)
                {
                    var found = FindArrayProp(kv.Value, propName, depth + 1);
                    if (found != null) return found;
                }
                return null;
            }
            var list = node as List<object>;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var found = FindArrayProp(list[i], propName, depth + 1);
                    if (found != null) return found;
                }
            }
            return null;
        }

        static List<BridgeLyricLine> ExtractTimedLyrics(object root)
        {
            var result = new List<BridgeLyricLine>();
            var arr = FindArrayProp(root, "timedLyricsData", 0);
            if (arr == null) return result;
            for (int i = 0; i < arr.Count; i++)
            {
                var item = arr[i] as Dictionary<string, object>;
                if (item == null) continue;
                object lineObj, cueObj;
                if (!item.TryGetValue("lyricLine", out lineObj)) continue;
                string line = (lineObj as string ?? "").Replace("\r", " ").Replace("\n", " ").Replace("\t", " ").Trim();
                if (line.Length == 0) continue;

                double ms = -1;
                if (item.TryGetValue("cueRange", out cueObj))
                {
                    var cue = cueObj as Dictionary<string, object>;
                    object msObj;
                    if (cue != null && cue.TryGetValue("startTimeMilliseconds", out msObj))
                    {
                        double.TryParse(Convert.ToString(msObj, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out ms);
                    }
                }
                if (ms < 0) continue;
                result.Add(new BridgeLyricLine { TimeMs = ms, Text = line });
            }
            return result;
        }

        static string ExtractPlainRuns(object root)
        {
            return FindDescriptionText(root, 0) ?? "";
        }

        static string FindDescriptionText(object node, int depth)
        {
            if (node == null || depth > 50) return null;
            var dict = node as Dictionary<string, object>;
            if (dict != null)
            {
                object shelfObj;
                if (dict.TryGetValue("musicDescriptionShelfRenderer", out shelfObj))
                {
                    var shelf = shelfObj as Dictionary<string, object>;
                    object descObj, runsObj;
                    if (shelf != null && shelf.TryGetValue("description", out descObj))
                    {
                        var desc = descObj as Dictionary<string, object>;
                        if (desc != null && desc.TryGetValue("runs", out runsObj))
                        {
                            var runs = runsObj as List<object>;
                            if (runs != null)
                            {
                                var sb = new StringBuilder();
                                for (int i = 0; i < runs.Count; i++)
                                {
                                    var r = runs[i] as Dictionary<string, object>;
                                    object tObj;
                                    if (r != null && r.TryGetValue("text", out tObj) && tObj is string)
                                        sb.Append((string)tObj);
                                }
                                string txt = sb.ToString().Trim();
                                if (txt.Length >= 12) return txt.Length > 14000 ? txt.Substring(0, 14000) : txt;
                            }
                        }
                    }
                }
                foreach (var kv in dict)
                {
                    string found = FindDescriptionText(kv.Value, depth + 1);
                    if (found != null) return found;
                }
                return null;
            }
            var list = node as List<object>;
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    string found = FindDescriptionText(list[i], depth + 1);
                    if (found != null) return found;
                }
            }
            return null;
        }

        static bool SameLyricLines(List<BridgeLyricLine> a, List<BridgeLyricLine> b)
        {
            int ac = a == null ? 0 : a.Count;
            int bc = b == null ? 0 : b.Count;
            if (ac != bc) return false;
            for (int i = 0; i < ac; i++)
            {
                var x = a[i];
                var y = b[i];
                if (x == null || y == null) { if (!ReferenceEquals(x, y)) return false; continue; }
                if (x.TimeMs != y.TimeMs || !string.Equals(x.Text ?? "", y.Text ?? "", StringComparison.Ordinal)) return false;
            }
            return true;
        }

        static List<BridgeLyricLine> ParseTimedLines(string raw)
        {
            var list = new List<BridgeLyricLine>();
            if (string.IsNullOrEmpty(raw)) return list;
            string[] rows = raw.Split(new[] { "\n" }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < rows.Length; i++)
            {
                string row = rows[i].TrimEnd('\r');
                int tab = row.IndexOf('\t');
                if (tab <= 0) continue;
                double ms;
                if (!double.TryParse(row.Substring(0, tab), NumberStyles.Any, CultureInfo.InvariantCulture, out ms)) continue;
                string txt = row.Substring(tab + 1).Trim();
                if (txt.Length == 0) continue;
                list.Add(new BridgeLyricLine { TimeMs = ms, Text = txt });
            }
            return list;
        }

        // ---- HTTP HELPERS ----
        static byte[] ReadHttpRequest(NetworkStream ns, out int headerEnd)
        {
            headerEnd = -1;
            var buf = new byte[4096];
            using (var ms = new MemoryStream())
            {
                int contentLen = 0;
                while (true)
                {
                    int n = ns.Read(buf, 0, buf.Length);
                    if (n <= 0) break;
                    ms.Write(buf, 0, n);
                    byte[] cur = ms.ToArray();
                    if (headerEnd < 0)
                    {
                        if (cur.Length > 16384) return null;
                        string head = Encoding.ASCII.GetString(cur);
                        int sep = head.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                        if (sep >= 0)
                        {
                            headerEnd = sep + 4;
                            string[] lines = head.Substring(0, sep).Split(new[] { "\r\n" }, StringSplitOptions.None);
                            for (int i = 1; i < lines.Length; i++)
                            {
                                if (lines[i].StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                    int.TryParse(lines[i].Substring(15).Trim(), out contentLen);
                            }
                            if (contentLen < 0 || contentLen > 262144) return null; // 256 KB
                        }
                    }
                    if (headerEnd >= 0 && cur.Length - headerEnd >= contentLen) return cur;
                }
                return headerEnd >= 0 ? ms.ToArray() : null;
            }
        }

        static void WriteReply(NetworkStream ns, string status, string body, string origin)
        {
            byte[] b = Encoding.UTF8.GetBytes(body ?? "");
            var sb = new StringBuilder();
            sb.Append("HTTP/1.1 ").Append(status).Append("\r\n");
            sb.Append("Content-Type: text/plain; charset=utf-8\r\n");
            sb.Append("Content-Length: ").Append(b.Length).Append("\r\n");
            if (!string.IsNullOrEmpty(origin))
            {
                sb.Append("Access-Control-Allow-Origin: ").Append(origin).Append("\r\n");
                sb.Append("Access-Control-Allow-Headers: Content-Type, X-Sill-Token, X-Hien-Token\r\n");
                sb.Append("Access-Control-Allow-Methods: POST, OPTIONS\r\n");
                sb.Append("Access-Control-Allow-Private-Network: true\r\n");
            }
            sb.Append("Connection: close\r\n\r\n");
            byte[] hb = Encoding.ASCII.GetBytes(sb.ToString());
            ns.Write(hb, 0, hb.Length);
            if (b.Length > 0) ns.Write(b, 0, b.Length);
        }

        static Dictionary<string, string> ParseForm(string body)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(body)) return d;
            string[] pairs = body.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                int eq = pairs[i].IndexOf('=');
                if (eq <= 0) continue;
                try
                {
                    string k = UrlDecodeUtf8(pairs[i].Substring(0, eq));
                    string v = UrlDecodeUtf8(pairs[i].Substring(eq + 1));
                    d[k] = v;
                }
                catch { }
            }
            return d;
        }

        static string UrlDecodeUtf8(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var ms = new MemoryStream(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '+') ms.WriteByte((byte)' ');
                else if (c == '%' && i + 2 < s.Length)
                {
                    int h1 = HexVal(s[i + 1]);
                    int h2 = HexVal(s[i + 2]);
                    if (h1 >= 0 && h2 >= 0)
                    {
                        ms.WriteByte((byte)((h1 << 4) | h2));
                        i += 2;
                    }
                    else ms.WriteByte((byte)c);
                }
                else
                {
                    if (c < 128) ms.WriteByte((byte)c);
                    else
                    {
                        byte[] utf = Encoding.UTF8.GetBytes(c.ToString());
                        ms.Write(utf, 0, utf.Length);
                    }
                }
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        static int HexVal(char c)
        {
            if (c >= '0' && c <= '9') return c - '0';
            if (c >= 'a' && c <= 'f') return c - 'a' + 10;
            if (c >= 'A' && c <= 'F') return c - 'A' + 10;
            return -1;
        }

        static string Get(Dictionary<string, string> d, string k)
        {
            string v;
            return d.TryGetValue(k, out v) ? v : "";
        }

        // ---- TINY ZERO-DEPENDENCY JSON PARSER (C# 5) ----
        class MiniJson
        {
            string src;
            int idx;

            public static object Parse(string json)
            {
                if (string.IsNullOrEmpty(json)) return null;
                var p = new MiniJson { src = json, idx = 0 };
                try { return p.ParseValue(0); } catch { return null; }
            }

            void SkipWs()
            {
                while (idx < src.Length)
                {
                    char c = src[idx];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') idx++;
                    else break;
                }
            }

            object ParseValue(int depth)
            {
                if (depth > 64) throw new InvalidOperationException();
                SkipWs();
                if (idx >= src.Length) return null;
                char c = src[idx];
                if (c == '{') return ParseObject(depth + 1);
                if (c == '[') return ParseArray(depth + 1);
                if (c == '"') return ParseString();
                if (c == 't' && Match("true")) return true;
                if (c == 'f' && Match("false")) return false;
                if (c == 'n' && Match("null")) return null;
                return ParseNumber();
            }

            bool Match(string word)
            {
                if (idx + word.Length > src.Length) return false;
                for (int i = 0; i < word.Length; i++)
                    if (src[idx + i] != word[i]) return false;
                idx += word.Length;
                return true;
            }

            Dictionary<string, object> ParseObject(int depth)
            {
                var d = new Dictionary<string, object>(StringComparer.Ordinal);
                idx++; // '{'
                SkipWs();
                if (idx < src.Length && src[idx] == '}') { idx++; return d; }
                while (idx < src.Length)
                {
                    SkipWs();
                    if (idx >= src.Length || src[idx] != '"') break;
                    string key = ParseString();
                    SkipWs();
                    if (idx >= src.Length || src[idx] != ':') break;
                    idx++; // ':'
                    d[key] = ParseValue(depth);
                    SkipWs();
                    if (idx < src.Length && src[idx] == ',') { idx++; continue; }
                    if (idx < src.Length && src[idx] == '}') { idx++; break; }
                    break;
                }
                return d;
            }

            List<object> ParseArray(int depth)
            {
                var list = new List<object>();
                idx++; // '['
                SkipWs();
                if (idx < src.Length && src[idx] == ']') { idx++; return list; }
                while (idx < src.Length)
                {
                    list.Add(ParseValue(depth));
                    SkipWs();
                    if (idx < src.Length && src[idx] == ',') { idx++; continue; }
                    if (idx < src.Length && src[idx] == ']') { idx++; break; }
                    break;
                }
                return list;
            }

            string ParseString()
            {
                idx++; // '"'
                var sb = new StringBuilder();
                while (idx < src.Length)
                {
                    char c = src[idx++];
                    if (c == '"') return sb.ToString();
                    if (c == '\\' && idx < src.Length)
                    {
                        char e = src[idx++];
                        if (e == '"' || e == '\\' || e == '/') sb.Append(e);
                        else if (e == 'b') sb.Append('\b');
                        else if (e == 'f') sb.Append('\f');
                        else if (e == 'n') sb.Append('\n');
                        else if (e == 'r') sb.Append('\r');
                        else if (e == 't') sb.Append('\t');
                        else if (e == 'u' && idx + 4 <= src.Length)
                        {
                            int code;
                            if (int.TryParse(src.Substring(idx, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out code))
                                sb.Append((char)code);
                            idx += 4;
                        }
                    }
                    else sb.Append(c);
                }
                return sb.ToString();
            }

            string ParseNumber()
            {
                int start = idx;
                while (idx < src.Length)
                {
                    char c = src[idx];
                    if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') idx++;
                    else break;
                }
                return src.Substring(start, idx - start);
            }
        }
    }
}
