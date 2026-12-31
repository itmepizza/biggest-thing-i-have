using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Sill
{
    // Read-only usage stats from local Claude Code, Codex, AntiGravity, OpenCode and local LLM logs.
    public partial class AiCodingTool : Module
    {
        public class Agg { public int Day, Hour, Msgs; public string Source, Model; public long In, Out, Cc, Cr; public double Cost; }
        public class SessRef { public int Day; public string Id; }

        public class UsageEntry
        {
            public string Source, Model, Session, Key;
            public DateTime Utc;
            public long In, Out, CacheWrite, CacheRead, CacheWrite1h;
            public double Cost;
        }

        class FileData
        {
            public long Len, Offset; public DateTime Wt;
            public int CutoffDay;
            public List<Agg> Aggs = new List<Agg>();
            public List<SessRef> Sess = new List<SessRef>();
            public Dictionary<string, UsageEntry> ByKey = new Dictionary<string, UsageEntry>();
            public Dictionary<string, string> TurnModels = new Dictionary<string, string>();
        }
        class ModelRow { public string Name; public long Tokens; }
        class Snap
        {
            public bool Exists, HasData, FocusIsToday;
            public int FocusDay;
            public long TodayTok, TodayIn, TodayOut, TodayCache, MonthTok;
            public int TodayMsgs, TodaySess, Streak;
            public double TodayCost, MonthCost;
            public List<ModelRow> Models = new List<ModelRow>();
            public long[] Hours = new long[24];
        }

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        // Rough USD per million tokens: input, output, cache write, cache read. Only an estimate for Claude.
        static readonly string[] PriceKeys = { "opus", "sonnet", "haiku", "claude" };
        static readonly double[][] Prices =
        {
            new double[] { 15, 75, 18.75, 1.5 },
            new double[] { 3, 15, 3.75, 0.3 },
            new double[] { 1, 5, 1.25, 0.1 },
            new double[] { 3, 15, 3.75, 0.3 }
        };
        static readonly string[] LocalTimeKeys = { "timestamp", "time", "ts", "created_at", "created", "date" };

        readonly JavaScriptSerializer js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        readonly Dictionary<string, FileData> cache = new Dictionary<string, FileData>();
        bool scanning;
        DateTime lastScan = DateTime.MinValue;
        Snap last;

        Grid content;
        TextBlock empty, statusTx;
        Border todayHost, modelHost, hourHost;

        public override string Title { get { return "AI Coding"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 140; } }
        public override string Keywords { get { return "token claude lập trình"; } }
        public override bool HomeEmpty { get { return last == null || !last.HasData; } }

        // Implemented by an optional partial companion (e.g. AiCoding.OpenCode.cs).
        partial void ScanOpenCode(int cutoffDay, List<Agg> aggs, List<SessRef> sess, ref bool exists);

        public override FrameworkElement CreateView()
        {
            todayHost = new Border(); modelHost = new Border(); hourHost = new Border();
            todayHost.Margin = new Thickness(4); modelHost.Margin = new Thickness(4); hourHost.Margin = new Thickness(4);
            content = UI.Cols("230,*,*", todayHost, modelHost, hourHost);
            empty = UI.T("Chưa thấy log AI coding", 14, UI.Muted);
            empty.HorizontalAlignment = HorizontalAlignment.Center; empty.Visibility = Visibility.Collapsed;
            statusTx = UI.T("Đang quét...", 11, UI.Muted);
            var root = new Grid { Margin = new Thickness(-4) };   // the cards carry their own gap
            root.Children.Add(content); root.Children.Add(empty);
            todayHost.Child = UI.CardBox(statusTx, "Hôm nay");
            return root;
        }

        public override void OnShow()
        {
            if (content == null || scanning) return;
            if ((DateTime.Now - lastScan).TotalSeconds < 5 && last != null) return;
            scanning = true;
            if (statusTx != null) statusTx.Text = "Đang quét...";
            var disp = content.Dispatcher;
            Task.Run(delegate
            {
                Snap snap;
                try { snap = Scan(); }
                catch (Exception e) { Store.Log(e); snap = new Snap { Exists = AnyRootExists() || LocalFiles().Count > 0 }; }
                disp.BeginInvoke(new Action(delegate
                {
                    scanning = false; last = snap; lastScan = DateTime.Now;
                    try { Render(snap); } catch (Exception e) { Store.Log(e); }
                }));
            });
        }

        static string[] Roots()
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return new[]
            {
                System.IO.Path.Combine(home, ".claude", "projects"),
                System.IO.Path.Combine(home, ".codex", "sessions"),
                System.IO.Path.Combine(home, ".gemini", "antigravity", "brain")
            };
        }

        static bool AnyRootExists()
        {
            try { return Roots().Any(Directory.Exists); } catch { return false; }
        }

        // shortcut: local LLMs (Ollama / llama.cpp) keep no standard usage history, so they need a JSONL log/proxy in one of these paths.
        static List<string> LocalFiles()
        {
            var res = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = delegate(string p)
            {
                if (string.IsNullOrEmpty(p)) return;
                if (!seen.Add(p)) return;
                try { if (File.Exists(p)) res.Add(p); } catch { }
            };
            try
            {
                add(System.IO.Path.Combine(Store.Dir, "ai-local.jsonl"));
                add(System.IO.Path.Combine(Store.Dir, "ai-usage.jsonl"));
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                add(System.IO.Path.Combine(local, "LocalLlm", "usage.jsonl"));
                AddDirJsonl(add, System.IO.Path.Combine(local, "Ollama"));
                AddDirJsonl(add, System.IO.Path.Combine(home, ".ollama"));
                AddDirJsonl(add, System.IO.Path.Combine(local, "llama.cpp"));
                AddDirJsonl(add, System.IO.Path.Combine(home, ".llama.cpp"));
            }
            catch { }
            return res;
        }

        static void AddDirJsonl(Action<string> add, string dir)
        {
            try
            {
                if (!Directory.Exists(dir)) return;
                foreach (var p in Directory.EnumerateFiles(dir, "*.jsonl", SearchOption.TopDirectoryOnly)) add(p);
            }
            catch { }
        }

        static int DayKey(DateTime d) { return d.Year * 10000 + d.Month * 100 + d.Day; }

        // ---------- background scan ----------
        static object Get(Dictionary<string, object> d, string k)
        {
            object v; return d.TryGetValue(k, out v) ? v : null;
        }

        static long Num(Dictionary<string, object> d, string k)
        {
            var v = Get(d, k);
            if (v == null) return 0;
            try { return Convert.ToInt64(v, Inv); } catch { return 0; }
        }

        static double NumDouble(Dictionary<string, object> d, string k)
        {
            var v = Get(d, k);
            if (v == null) return 0;
            try { return Convert.ToDouble(v, Inv); } catch { return 0; }
        }

        static string TrimFraction(string s)
        {
            int dot = s.IndexOf('.');
            if (dot < 0) return s;
            int i = dot + 1;
            while (i < s.Length && s[i] >= '0' && s[i] <= '9') i++;
            if (i - (dot + 1) > 7) return s.Substring(0, dot + 8) + s.Substring(i);
            return s;
        }

        static bool TryIso(string s, out DateTime utc)
        {
            utc = DateTime.MinValue;
            if (string.IsNullOrEmpty(s)) return false;
            s = TrimFraction(s.Trim());
            if (!DateTime.TryParse(s, Inv, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc)) return false;
            if (utc.Kind == DateTimeKind.Local) utc = utc.ToUniversalTime();
            else if (utc.Kind != DateTimeKind.Utc) utc = DateTime.SpecifyKind(utc, DateTimeKind.Utc);
            return true;
        }

        static bool FromUnix(double n, out DateTime utc)
        {
            utc = DateTime.MinValue;
            if (double.IsNaN(n) || double.IsInfinity(n) || n <= 0) return false;
            try
            {
                if (n >= 1e11) n /= 1000.0;
                utc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(n);
                return true;
            }
            catch { return false; }
        }

        static bool TryClock(object v, out DateTime utc)
        {
            utc = DateTime.MinValue;
            if (v == null) return false;
            string s = v as string;
            if (s != null)
            {
                s = s.Trim();
                if (s.Length == 0) return false;
                double num;
                if (double.TryParse(s, NumberStyles.Float, Inv, out num)) return FromUnix(num, out utc);
                return TryIso(s, out utc);
            }
            try
            {
                if (v is DateTime) { utc = ((DateTime)v).ToUniversalTime(); return true; }
                return FromUnix(Convert.ToDouble(v, Inv), out utc);
            }
            catch { return false; }
        }

        static bool TryTime(string ts, DateTime cutoff, out DateTime utc)
        {
            if (!TryIso(ts, out utc)) return false;
            return utc.ToLocalTime() >= cutoff;
        }

        static void ResetFd(FileData fd)
        {
            fd.Len = 0; fd.Offset = 0; fd.Wt = DateTime.MinValue;
            fd.Aggs.Clear(); fd.Sess.Clear(); fd.ByKey.Clear(); fd.TurnModels.Clear();
        }

        static void Rebuild(FileData fd)
        {
            fd.Aggs.Clear(); fd.Sess.Clear();
            var map = new Dictionary<string, Agg>();
            var seenSess = new HashSet<string>();
            foreach (var r in fd.ByKey.Values)
            {
                if (r.In + r.Out + r.CacheWrite + r.CacheRead <= 0) continue;
                DateTime lt = r.Utc.ToLocalTime();
                int day = DayKey(lt);
                string key = day + "|" + lt.Hour + "|" + r.Source + "|" + r.Model;
                Agg a;
                if (!map.TryGetValue(key, out a))
                {
                    a = new Agg { Day = day, Hour = lt.Hour, Source = r.Source, Model = r.Model };
                    map[key] = a; fd.Aggs.Add(a);
                }
                a.In += r.In; a.Out += r.Out; a.Cc += r.CacheWrite; a.Cr += r.CacheRead;
                a.Cost += r.Cost; a.Msgs++;
                if (seenSess.Add(day + "|" + r.Source + "|" + r.Session))
                    fd.Sess.Add(new SessRef { Day = day, Id = r.Source + "|" + r.Session });
            }
        }

        // ---------- line parsers ----------
        UsageEntry ParseClaudeLine(string line, string path, long lineOffset, DateTime cutoff)
        {
            if (line.IndexOf("\"usage\"", StringComparison.Ordinal) < 0) return null;
            try
            {
                var o = js.DeserializeObject(line) as Dictionary<string, object>;
                if (o == null) return null;
                var msg = Get(o, "message") as Dictionary<string, object>;
                if (msg == null) return null;
                var u = Get(msg, "usage") as Dictionary<string, object>;
                if (u == null) return null;
                string model = Get(msg, "model") as string;
                if (string.IsNullOrEmpty(model) || model[0] == '<') return null;
                DateTime utc;
                if (!TryTime(Get(o, "timestamp") as string, cutoff, out utc)) return null;
                string id = Get(msg, "id") as string;
                string key = path + "|claude|" + (string.IsNullOrEmpty(id) ? "off:" + lineOffset.ToString(Inv) : "id:" + id);
                string sess = Get(o, "sessionId") as string;
                if (string.IsNullOrEmpty(sess)) sess = System.IO.Path.GetFileNameWithoutExtension(path);
                long cc1h = 0;
                var ccr = Get(u, "cache_creation") as Dictionary<string, object>;
                if (ccr != null) cc1h = Num(ccr, "ephemeral_1h_input_tokens");
                return new UsageEntry
                {
                    Source = "Claude", Model = string.Intern(model), Utc = utc, Session = sess, Key = key,
                    In = Num(u, "input_tokens"), Out = Num(u, "output_tokens"),
                    CacheWrite = Num(u, "cache_creation_input_tokens"), CacheRead = Num(u, "cache_read_input_tokens"),
                    CacheWrite1h = cc1h, Cost = 0
                };
            }
            catch { return null; }
        }

        UsageEntry ParseCodexLine(string line, string path, long lineOffset, DateTime cutoff, Dictionary<string, string> turnModels)
        {
            bool ctx = line.IndexOf("\"turn_context\"", StringComparison.Ordinal) >= 0;
            bool use = line.IndexOf("\"token_usage_record\"", StringComparison.Ordinal) >= 0;
            if (!ctx && !use) return null;
            try
            {
                var o = js.DeserializeObject(line) as Dictionary<string, object>;
                if (o == null) return null;
                var p = Get(o, "payload") as Dictionary<string, object>;
                if (p == null) return null;
                if (ctx)
                {
                    string tid = Get(p, "turn_id") as string, ctxModel = Get(p, "model") as string;
                    if (!string.IsNullOrEmpty(tid) && !string.IsNullOrEmpty(ctxModel) && turnModels != null)
                        turnModels[tid] = ctxModel;
                    return null;
                }
                DateTime utc;
                if (!TryTime(Get(o, "timestamp") as string, cutoff, out utc)) return null;
                var u = Get(p, "usage") as Dictionary<string, object>;
                if (u == null) return null;
                string turn = Get(p, "turn_id") as string;
                string model;
                if (string.IsNullOrEmpty(turn) || turnModels == null || !turnModels.TryGetValue(turn, out model)) model = "codex";
                string sess = (Get(p, "session_id") as string) ?? (Get(p, "thread_id") as string);
                if (string.IsNullOrEmpty(sess)) sess = System.IO.Path.GetFileNameWithoutExtension(path);
                // Codex cached_input_tokens is a subset of input_tokens: subtract to keep In+Out+Cc+Cr additive.
                long cached = Num(u, "cached_input_tokens");
                long input = Num(u, "input_tokens");
                long inTok = input - cached;
                if (inTok < 0) inTok = 0;
                return new UsageEntry
                {
                    Source = "Codex", Model = string.Intern(model), Utc = utc, Session = sess,
                    Key = path + "|codex|off:" + lineOffset.ToString(Inv),
                    In = inTok, Out = Num(u, "output_tokens"),
                    CacheWrite = Num(u, "cache_write_input_tokens"), CacheRead = cached, Cost = 0
                };
            }
            catch { return null; }
        }

        UsageEntry ParseAntiLine(string line, string path, long lineOffset, DateTime cutoff)
        {
            if (line.IndexOf("\"PLANNER_RESPONSE\"", StringComparison.Ordinal) < 0 || line.IndexOf("\"input_tokens\"", StringComparison.Ordinal) < 0) return null;
            try
            {
                var o = js.DeserializeObject(line) as Dictionary<string, object>;
                if (o == null) return null;
                string model = Get(o, "model") as string;
                if (string.IsNullOrEmpty(model)) return null;
                DateTime utc;
                if (!TryTime(Get(o, "created_at") as string, cutoff, out utc)) return null;
                // brain\<session>\...\transcript_full.jsonl
                string sess = System.IO.Path.GetFileNameWithoutExtension(path);
                try
                {
                    var fi = new FileInfo(path);
                    var dir = fi.Directory;
                    while (dir != null && dir.Parent != null && !string.Equals(dir.Parent.Name, "brain", StringComparison.OrdinalIgnoreCase)) dir = dir.Parent;
                    if (dir != null) sess = dir.Name;
                    else if (fi.Directory != null) sess = fi.Directory.Name;
                }
                catch { }
                return new UsageEntry
                {
                    Source = "AntiGravity", Model = string.Intern(model), Utc = utc, Session = sess,
                    Key = path + "|anti|off:" + lineOffset.ToString(Inv),
                    In = Num(o, "input_tokens"), Out = Num(o, "output_tokens"),
                    CacheWrite = 0, CacheRead = Num(o, "cache_read_tokens"), Cost = 0
                };
            }
            catch { return null; }
        }

        static DateTime LocalEntryTime(Dictionary<string, object> o)
        {
            for (int i = 0; i < LocalTimeKeys.Length; i++)
            {
                object v = Get(o, LocalTimeKeys[i]);
                DateTime utc;
                if (v != null && TryClock(v, out utc)) return utc;
            }
            return DateTime.UtcNow;
        }

        static string LocalModel(Dictionary<string, object> o)
        {
            object v = Get(o, "model");
            string s = v as string;
            if (!string.IsNullOrEmpty(s)) return s;
            var md = v as Dictionary<string, object>;
            if (md != null)
            {
                s = Get(md, "id") as string;
                if (string.IsNullOrEmpty(s)) s = Get(md, "name") as string;
                if (!string.IsNullOrEmpty(s)) return s;
            }
            return null;
        }

        UsageEntry ParseLocalLine(string line, string path, long lineOffset, DateTime cutoff)
        {
            if (line == null) return null;
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed[0] != '{') return null;
            try
            {
                var o = js.DeserializeObject(line) as Dictionary<string, object>;
                if (o == null) return null;
                DateTime utc = LocalEntryTime(o);
                if (utc.ToLocalTime() < cutoff) return null;
                string src = Get(o, "source") as string;
                if (string.IsNullOrEmpty(src))
                    src = path.IndexOf("ollama", StringComparison.OrdinalIgnoreCase) >= 0 ? "Ollama" : "llama.cpp";
                string model = LocalModel(o);
                if (string.IsNullOrEmpty(model)) model = src;
                long inTok = 0, outTok = 0, cc = 0, cr = 0;
                bool got = false;

                // Ollama native
                if (o.ContainsKey("prompt_eval_count") || o.ContainsKey("eval_count"))
                {
                    inTok = Num(o, "prompt_eval_count"); outTok = Num(o, "eval_count");
                    got = true;
                }
                // normalized JSONL (ollama-usage-proxy.py / custom logger)
                if (!got && (o.ContainsKey("input_tokens") || o.ContainsKey("output_tokens")))
                {
                    inTok = Num(o, "input_tokens"); outTok = Num(o, "output_tokens");
                    cr = Num(o, "cache_read_tokens");
                    if (cr == 0) cr = Num(o, "cached_input_tokens");
                    cc = Num(o, "cache_write_input_tokens");
                    if (cc == 0) cc = Num(o, "cache_write_tokens");
                    got = true;
                }
                // llama.cpp timings (cache_n is additive on top of prompt_n)
                var timings = Get(o, "timings") as Dictionary<string, object>;
                if (timings != null && (timings.ContainsKey("prompt_n") || timings.ContainsKey("predicted_n") || timings.ContainsKey("cache_n")))
                {
                    inTok = Num(timings, "prompt_n"); outTok = Num(timings, "predicted_n"); cr = Num(timings, "cache_n");
                    cc = 0; got = true;
                }
                else if (!got && (o.ContainsKey("prompt_n") || o.ContainsKey("predicted_n")))
                {
                    inTok = Num(o, "prompt_n"); outTok = Num(o, "predicted_n"); cr = Num(o, "cache_n");
                    got = true;
                }
                // OpenAI-style usage
                var u = Get(o, "usage") as Dictionary<string, object>;
                if (!got && u != null && (u.ContainsKey("prompt_tokens") || u.ContainsKey("completion_tokens")))
                {
                    long prompt = Num(u, "prompt_tokens"), comp = Num(u, "completion_tokens");
                    long cached = 0;
                    var det = Get(u, "prompt_tokens_details") as Dictionary<string, object>;
                    if (det != null) cached = Num(det, "cached_tokens");
                    if (cached == 0) cached = Num(u, "cached_tokens");
                    if (cached == 0) cached = Num(u, "cache_read_input_tokens");
                    inTok = prompt - cached; if (inTok < 0) inTok = 0;
                    outTok = comp; cr = cached; cc = Num(u, "cache_write_input_tokens");
                    got = true;
                }
                if (!got) return null;
                if (inTok + outTok + cc + cr <= 0) return null;

                double cost = NumDouble(o, "cost");
                if (cost == 0) cost = NumDouble(o, "cost_usd");
                if (cost == 0 && u != null)
                {
                    cost = NumDouble(u, "cost");
                    if (cost == 0) cost = NumDouble(u, "cost_usd");
                }
                if (cost < 0) cost = 0;
                string sess = Get(o, "session_id") as string;
                if (string.IsNullOrEmpty(sess)) sess = System.IO.Path.GetFileNameWithoutExtension(path);
                return new UsageEntry
                {
                    Source = src, Model = string.Intern(model), Utc = utc, Session = sess,
                    Key = path + "|local|off:" + lineOffset.ToString(Inv),
                    In = inTok, Out = outTok, CacheWrite = cc, CacheRead = cr, CacheWrite1h = 0, Cost = cost
                };
            }
            catch { return null; }
        }

        // ---------- incremental JSONL scan ----------
        bool ProcessLine(string line, string path, long lineOffset, int kind, FileData fd, DateTime cutoff)
        {
            if (string.IsNullOrEmpty(line)) return false;
            if (line[0] == '\uFEFF') line = line.Substring(1);
            UsageEntry e;
            if (kind == 0) e = ParseClaudeLine(line, path, lineOffset, cutoff);
            else if (kind == 1) e = ParseCodexLine(line, path, lineOffset, cutoff, fd.TurnModels);
            else if (kind == 2) e = ParseAntiLine(line, path, lineOffset, cutoff);
            else e = ParseLocalLine(line, path, lineOffset, cutoff);
            if (e == null) return false;
            if (e.In + e.Out + e.CacheWrite + e.CacheRead <= 0) return false;
            fd.ByKey[e.Key] = e;
            return true;
        }

        bool LooksLikeCompleteJson(string line)
        {
            string t = line.Trim();
            if (t.Length < 2 || t[0] != '{') return false;
            try { return js.DeserializeObject(t) != null; } catch { return false; }
        }

        void UpdateFile(string path, FileInfo fi, FileData fd, int kind, DateTime cutoff)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long len = fs.Length;
                if (len < fd.Offset) ResetFd(fd);
                long start = fd.Offset;
                if (start > 0) fs.Seek(start, SeekOrigin.Begin);
                byte[] data;
                using (var ms = new MemoryStream())
                {
                    byte[] buf = new byte[65536];
                    int r;
                    while ((r = fs.Read(buf, 0, buf.Length)) > 0) ms.Write(buf, 0, r);
                    data = ms.ToArray();
                }
                int pos = 0; long lineOff = start; bool dirty = false;
                while (pos < data.Length)
                {
                    int nl = Array.IndexOf(data, (byte)'\n', pos);
                    if (nl < 0) break;
                    int lineLen = nl - pos;
                    if (lineLen > 0 && data[nl - 1] == (byte)'\r') lineLen--;
                    if (lineLen > 0)
                    {
                        string line = Encoding.UTF8.GetString(data, pos, lineLen);
                        if (ProcessLine(line, path, lineOff, kind, fd, cutoff)) dirty = true;
                    }
                    pos = nl + 1;
                    lineOff = start + pos;
                }
                if (pos < data.Length)
                {
                    // Partial trailing line stays unconsumed unless it is already a complete JSON value.
                    int lineLen = data.Length - pos;
                    if (lineLen > 0 && data[data.Length - 1] == (byte)'\r') lineLen--;
                    if (lineLen > 0)
                    {
                        string tail = Encoding.UTF8.GetString(data, pos, lineLen);
                        if (LooksLikeCompleteJson(tail))
                        {
                            if (ProcessLine(tail, path, lineOff, kind, fd, cutoff)) dirty = true;
                            pos = data.Length;
                        }
                    }
                }
                fd.Offset = start + pos;
                fd.Len = len;
                fd.Wt = fi.LastWriteTimeUtc;
                if (dirty) Rebuild(fd);
            }
        }

        void ScanFile(string p, int kind, DateTime cutoff, int cutoffDay)
        {
            try
            {
                var fi = new FileInfo(p);
                if (!fi.Exists) { cache.Remove(p); return; }
                if (fi.LastWriteTime < cutoff) { cache.Remove(p); return; }
                FileData fd;
                cache.TryGetValue(p, out fd);
                if (fd != null && fd.Len == fi.Length && fd.Wt == fi.LastWriteTimeUtc && fd.CutoffDay == cutoffDay) return;
                if (fd == null) { fd = new FileData(); cache[p] = fd; }
                bool reset = fd.CutoffDay != cutoffDay || fi.Length < fd.Len || fi.Length < fd.Offset ||
                    fi.LastWriteTimeUtc < fd.Wt || (fi.Length == fd.Len && fi.LastWriteTimeUtc != fd.Wt);
                if (reset) ResetFd(fd);
                fd.CutoffDay = cutoffDay;
                UpdateFile(p, fi, fd, kind, cutoff);
            }
            catch (Exception e)
            {
                Store.Log(e);
                cache.Remove(p); // drop stale data on read/parse failure
            }
        }

        Snap Scan()
        {
            var snap = new Snap();
            DateTime now = DateTime.Now;
            int today = DayKey(now);
            DateTime cutoff = now.Date.AddDays(-90);
            int cutoffDay = DayKey(cutoff);
            var roots = Roots();
            bool rootExists = false;
            try { rootExists = roots.Any(Directory.Exists); } catch { }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int ri = 0; ri < roots.Length; ri++)
            {
                string root = roots[ri];
                if (!Directory.Exists(root)) continue;
                string filter = ri == 2 ? "transcript_full.jsonl" : "*.jsonl";
                try
                {
                    foreach (var p in Directory.EnumerateFiles(root, filter, SearchOption.AllDirectories))
                    {
                        seen.Add(p);
                        ScanFile(p, ri, cutoff, cutoffDay);
                    }
                }
                catch (Exception e) { Store.Log(e); }
            }
            foreach (var p in LocalFiles())
            {
                seen.Add(p);
                ScanFile(p, 3, cutoff, cutoffDay);
            }
            foreach (var k in cache.Keys.Where(x => !seen.Contains(x)).ToList()) cache.Remove(k);

            var ocAggs = new List<Agg>();
            var ocSess = new List<SessRef>();
            bool ocExists = false;
            try { ScanOpenCode(cutoffDay, ocAggs, ocSess, ref ocExists); }
            catch (Exception e) { Store.Log(e); }

            snap.Exists = rootExists || seen.Count > 0 || ocExists;
            if (!snap.Exists) return snap;

            var allAggs = new List<Agg>();
            var allSess = new List<SessRef>();
            foreach (var p in seen)
            {
                FileData fd;
                if (!cache.TryGetValue(p, out fd)) continue;
                allAggs.AddRange(fd.Aggs);
                allSess.AddRange(fd.Sess);
            }
            if (ocAggs != null) allAggs.AddRange(ocAggs);
            if (ocSess != null) allSess.AddRange(ocSess);

            var days = new HashSet<int>();
            int maxDay = 0;
            foreach (var a in allAggs)
            {
                if (a == null || a.Day < cutoffDay) continue;
                if (a.In + a.Out + a.Cc + a.Cr <= 0) continue;
                days.Add(a.Day);
                if (a.Day > maxDay) maxDay = a.Day;
            }
            if (maxDay == 0) return snap;   // log exists but has no token usage
            int focusDay = days.Contains(today) ? today : maxDay;
            int focusMonth = focusDay / 100;
            var focusSess = new HashSet<string>();
            var models = new Dictionary<string, ModelRow>();
            foreach (var a in allAggs)
            {
                if (a == null || a.Day < cutoffDay) continue;
                long tok = a.In + a.Out + a.Cc + a.Cr;
                if (tok <= 0) continue;
                double cost = Cost(a);
                if (a.Day == focusDay)
                {
                    snap.TodayTok += tok; snap.TodayIn += a.In; snap.TodayOut += a.Out; snap.TodayCache += a.Cc + a.Cr;
                    snap.TodayMsgs += a.Msgs; snap.Hours[a.Hour] += tok; snap.TodayCost += cost;
                }
                if (a.Day / 100 == focusMonth)
                {
                    snap.MonthTok += tok; snap.MonthCost += cost;
                    ModelRow m;
                    string mk = a.Source + "|" + a.Model;
                    if (!models.TryGetValue(mk, out m)) { m = new ModelRow { Name = a.Source + " · " + ShortModel(a.Model ?? "") }; models[mk] = m; }
                    m.Tokens += tok;
                }
            }
            foreach (var s in allSess) if (s != null && s.Day == focusDay) focusSess.Add(s.Id);
            snap.HasData = true;
            snap.FocusDay = focusDay;
            snap.FocusIsToday = focusDay == today;
            snap.TodaySess = focusSess.Count;
            snap.Models = models.Values.OrderByDescending(x => x.Tokens).Take(6).ToList();
            var d = new DateTime(focusDay / 10000, (focusDay / 100) % 100, focusDay % 100);
            while (days.Contains(DayKey(d))) { snap.Streak++; d = d.AddDays(-1); }
            return snap;
        }

        static double Cost(Agg a)
        {
            if (a.Cost > 0) return a.Cost; // reported cost (OpenCode / local parsers)
            if (!string.Equals(a.Source, "Claude", StringComparison.OrdinalIgnoreCase)) return 0;
            string m = (a.Model ?? "").ToLowerInvariant();
            for (int i = 0; i < PriceKeys.Length; i++)
                if (m.Contains(PriceKeys[i]))
                {
                    var p = Prices[i];
                    return (a.In * p[0] + a.Out * p[1] + a.Cc * p[2] + a.Cr * p[3]) / 1000000.0;
                }
            return 0;
        }

        static string ShortModel(string m)
        {
            if (m.StartsWith("claude-", StringComparison.Ordinal)) m = m.Substring(7);
            if (m.Length > 9 && m[m.Length - 9] == '-' && m.Substring(m.Length - 8).All(char.IsDigit)) m = m.Substring(0, m.Length - 9);
            return m;
        }

        static string Fmt(long n)
        {
            if (n >= 1000000000) return (n / 1e9).ToString("0.0", Inv) + "B";
            if (n >= 1000000) return (n / 1e6).ToString("0.0", Inv) + "M";
            if (n >= 1000) return (n / 1e3).ToString("0.#", Inv) + "K";
            return n.ToString(Inv);
        }

        // ---------- render (UI thread) ----------
        void Render(Snap s)
        {
            content.Visibility = s.HasData ? Visibility.Visible : Visibility.Collapsed;
            empty.Visibility = s.HasData ? Visibility.Collapsed : Visibility.Visible;
            if (!s.HasData)
            {
                empty.Text = s.Exists ? "Chưa có dữ liệu 90 ngày gần đây." : "Chưa thấy log AI coding";
                return;
            }

            var fd = new DateTime(s.FocusDay / 10000, (s.FocusDay / 100) % 100, s.FocusDay % 100);
            int today = DayKey(DateTime.Now);
            bool monthNow = s.FocusDay / 100 == today / 100;
            string dayLabel = s.FocusIsToday ? "Hôm nay" : "Ngày gần nhất · " + fd.ToString("dd/MM/yyyy");
            string monthLabel = monthNow ? "Tháng này" : "Tháng " + fd.ToString("MM/yyyy");
            var t = UI.Col(
                UI.T(Fmt(s.TodayTok) + " token", 24, UI.Primary, true),
                UI.T("vào " + Fmt(s.TodayIn) + " · ra " + Fmt(s.TodayOut) + " · cache " + Fmt(s.TodayCache), 11, UI.Muted),
                UI.Pad(UI.T(s.TodayMsgs + " tin nhắn · " + s.TodaySess + " phiên", 13), 0, 8),
                UI.Pad(UI.T(monthLabel + ": " + Fmt(s.MonthTok) + " token", 13), 0, 4),
                UI.Pad(UI.T("Chuỗi: " + s.Streak + (s.Streak >= 31 ? "+" : "") + " ngày liên tiếp", 13, s.Streak > 0 ? UI.Ok : UI.Muted), 0, 4));
            if (s.TodayCost > 0 || s.MonthCost > 0)
            {
                t.Children.Add(UI.Pad(UI.T("~$" + s.TodayCost.ToString("0.00", Inv) + (s.FocusIsToday ? " hôm nay" : " ngày " + fd.ToString("dd/MM")), 11, UI.Muted), 0, 6));
                t.Children.Add(UI.Pad(UI.T("~$" + s.MonthCost.ToString("0.00", Inv) + " " + monthLabel.ToLowerInvariant() + " (ước tính)", 11, UI.Muted), 0, 2));
            }
            todayHost.Child = UI.CardBox(t, dayLabel);

            var mp = new StackPanel();
            if (s.Models.Count == 0) mp.Children.Add(UI.T("Chưa có dữ liệu", 12, UI.Muted));
            long max = s.Models.Count > 0 ? s.Models[0].Tokens : 1;
            foreach (var m in s.Models)
            {
                double f = Math.Max(0.01, max > 0 ? (double)m.Tokens / max : 0);
                var track = new Grid { Height = 4, Margin = new Thickness(0, 2, 0, 8) };
                track.Children.Add(new Rectangle { Fill = UI.Line, RadiusX = 2, RadiusY = 2 });
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(f, GridUnitType.Star) });
                track.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(0.0001, 1 - f), GridUnitType.Star) });
                var fill = new Rectangle { Fill = UI.Primary, RadiusX = 2, RadiusY = 2 };
                Grid.SetColumn(fill, 0); track.Children.Add(fill);
                Grid.SetColumnSpan(track.Children[0], 2);
                mp.Children.Add(UI.Cols("*,auto", UI.T(m.Name, 12), UI.T(Fmt(m.Tokens), 12, UI.Muted)));
                mp.Children.Add(track);
            }
            modelHost.Child = UI.CardBox(UI.Scroll(mp), "Theo model (" + (monthNow ? "tháng này" : "T" + fd.ToString("MM/yyyy")) + ")");

            const double H = 100;
            long hmax = s.Hours.Max();
            var bars = new Grid { Height = H };
            var labels = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            int nowH = s.FocusIsToday ? DateTime.Now.Hour : -1;
            for (int h = 0; h < 24; h++)
            {
                bars.ColumnDefinitions.Add(new ColumnDefinition());
                labels.ColumnDefinitions.Add(new ColumnDefinition());
                double bh = hmax > 0 && s.Hours[h] > 0 ? Math.Max(2, H * s.Hours[h] / hmax) : 1;
                var r = new Rectangle
                {
                    Height = bh, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(1, 0, 1, 0), RadiusX = 1, RadiusY = 1,
                    Fill = s.Hours[h] == 0 ? UI.Line : (h == nowH ? UI.Accent : UI.Primary),
                    ToolTip = h.ToString("00") + ":00 · " + Fmt(s.Hours[h]) + " token"
                };
                Grid.SetColumn(r, h); bars.Children.Add(r);
                if (h % 6 == 0 || h == 23)
                {
                    var l = UI.T(h + "h", 10, UI.Muted);
                    l.TextTrimming = TextTrimming.None; l.HorizontalAlignment = HorizontalAlignment.Left;
                    // labels are wider than one bar column: let them span three
                    if (h == 23) { l.HorizontalAlignment = HorizontalAlignment.Right; Grid.SetColumn(l, 21); }
                    else Grid.SetColumn(l, h);
                    Grid.SetColumnSpan(l, 3); labels.Children.Add(l);
                }
            }
            hourHost.Child = UI.CardBox(UI.Col(bars, labels), "Theo giờ (" + (s.FocusIsToday ? "hôm nay" : fd.ToString("dd/MM")) + ")");
        }

        public override FrameworkElement HomeTile()
        {
            if (last == null) return UI.T("Mở để xem thống kê", 13, UI.Muted);
            if (!last.HasData) return UI.T(last.Exists ? "Chưa có dữ liệu 90 ngày" : "Chưa thấy log AI coding", 13, UI.Muted);
            var fd = new DateTime(last.FocusDay / 10000, (last.FocusDay / 100) % 100, last.FocusDay % 100);
            return UI.Col(UI.T(Fmt(last.TodayTok) + " token", 18, UI.Primary, true),
                UI.Pad(UI.T(last.TodayMsgs + " tin · " + (last.FocusIsToday ? "chuỗi " + last.Streak + " ngày" : fd.ToString("dd/MM/yyyy")), 12, UI.Muted), 0, 6));
        }
    }
}
