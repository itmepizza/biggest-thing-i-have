using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Sill
{
    // Now playing for whatever plays on this PC (Spotify, browser, any app that reports to Windows media controls).
    public class MusicTool : Module
    {
        static string title = "", artist = "", app = "", shownKey = "", flashedSong = "", liveShort = "";
        static DateTime expandUntil = DateTime.MinValue;
        static DispatcherTimer collapse;
        static bool playing, has, supported = true;
        static BitmapSource art;
        static object activeSmtc;
        static string activeExtTabId;
        public static bool IsPlaying { get { return has && playing; } }
        public static event Action<bool> PlayStateChanged;
        static bool lastPublishedPlaying;

        static void NotifyPlayState()
        {
            bool now = has && playing;
            if (now == lastPublishedPlaying) return;
            lastPublishedPlaying = now;
            var h = PlayStateChanged;
            if (h != null) h(now);
        }
        DispatcherTimer timer, lyricTimer;
        string lastLyricKeyShown = "";
        long lastLyricVersionShown = -1;
        int lastLyricPosSent = -1;
        TextBlock tTitle, tArtist, tApp, tEmpty, playIcon;
        Border artBox; FrameworkElement body, artFallback;
        Button navPrev, navNext;
        int sessionIdx, sessionCount = 1;

        // Decorative visualizer overlay on the cover + album accent (never interactive, never drives playback state).
        const int VizBars = 14;
        Border vizStrip, vizAccentLine;
        Border[] vizBars;
        bool vizFrameOn, vizHooked;
        TimeSpan vizLastTime;
        readonly double[] vizLevels = new double[VizBars];
        SolidColorBrush vizBrush;
        BitmapSource accentArt;
        string accentKey;
        int accentSeq;
        double vizPhase;

        public enum LyricState { Idle, Loading, Empty, Error, Plain, Timed }
        public class LyricLine { public int StartMs, EndMs; public string Text; }

        ScrollViewer lyricScroll;
        StackPanel lyricStack;
        TextBlock lyricStateText;

        static LyricState lyricState = LyricState.Idle;
        static string lyricPlain = "", lyricMsg = "", lyricTrackKey = "";
        static List<LyricLine> lyricLines = new List<LyricLine>();
        static readonly List<TextBlock> lyricViews = new List<TextBlock>();
        static bool lyricDirty = true;
        static int activeLyricIdx = -1;

        class SmtcItem { public object Ref; public string Id; public bool Playing; }
        class TabInfo { public string Key, Title, Proc; public IntPtr Hwnd; }
        class Source { public string Key, Title = "", Artist = "", Proc = ""; public bool Playing, IsTab, IsLegacy; public object Smtc, Thumb; public IntPtr Hwnd; public string ExtTabId, ExtArtUrl, ExtApp; public bool IsExt; }
        class SavedMusicState { public string SelectedKey = ""; }
        static string savedSelectedKey;
        class Cover { public string Artist = ""; public BitmapSource Image; public bool AccentKnown, HasAccent; public Color Accent; }
        static readonly Dictionary<string, Cover> covers = new Dictionary<string, Cover>();   // appId::cleanTitle -> artist/cover seen before
        static List<TabInfo> tabs = new List<TabInfo>();
        static DateTime tabsAt = DateTime.MinValue;
        static DateTime lastTabScan = DateTime.MinValue;
        static int tabsScanning;
        static List<Source> sources = new List<Source>();
        static Source selected;
        static string selectedKey;
        static string pinnedPausedKey;
        static DateTime lastPlayingUtc = DateTime.UtcNow;
        static int selectedIndex, selectedCount, viewSeq;
        static DispatcherTimer infoDebounce;
        static int pendingSeq, pendingIdx, pendingCount;
        static string pendingT, pendingA, pendingId;
        static bool pendingHas, pendingPlay;
        static object pendingThumb;
        static int pollQueued, pollRunning, pollPending;
        static bool viewActive, coverRequested, isFast;
        static object pendingCoverRef;
        static int coverReqSeq, coverChecksLeft;
        static ulong currentThumbSig, prevSongThumbSig;
        static bool coverTentative, coverFallbackTried;
        static DateTime coverNextCheckUtc = DateTime.MinValue;
        static string currentCacheKey = "", pendingCoverCacheKey = "", lastLiveSent;
        static DateTime lastLegacyScan = DateTime.MinValue;
        static Legacy cachedLegacy;

        public override string Title { get { return "Music"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 15; } }
        public override string Keywords { get { return "nhạc bài hát lời spotify youtube"; } }
        public override bool HomeEmpty { get { return !has; } }
        public override string Subtitle { get { return has ? (playing ? "Đang phát" : "Tạm dừng") : ""; } }

        public override void OnShow()
        {
            viewActive = true;
            lastLyricPosSent = -1;
            Render();
            if (lyricTimer != null) lyricTimer.Start();
            if (self != null) Poll();
        }

        public override void OnHide()
        {
            viewActive = false;
            lastLiveSent = null;
            StopVisualizer();
            if (lyricTimer != null) lyricTimer.Stop();
            selectedKey = null;
            pinnedPausedKey = null;
            lastPlayingUtc = DateTime.UtcNow;
            if (self != null) Poll();
        }

        public override void Start()
        {
            self = this;
            try
            {
                var saved = Store.Load<SavedMusicState>("music-state");
                if (saved != null && !string.IsNullOrEmpty(saved.SelectedKey)) { selectedKey = saved.SelectedKey; savedSelectedKey = saved.SelectedKey; }
            }
            catch (Exception e) { Store.Log(e); }
            try { Rt.Init(SchedulePoll); } catch (Exception e) { supported = false; Store.Log(e); }
            try { BrowserBridge.Start(SchedulePoll); } catch (Exception e) { Store.Log(e); }
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
            timer.Tick += delegate { Poll(); };
            timer.Start();
            lyricTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
            lyricTimer.Tick += delegate { UpdateExtLyrics(selected); };
            Poll();
        }

        // One list: Windows media sessions (apps), audible tabs in Edge/Chrome (UIA names), legacy players.
        // Runs on the UI timer, WinRT event threads and the tab scan task.
        void SchedulePoll()
        {
            if (Interlocked.Exchange(ref pollQueued, 1) != 0) return;
            Task.Delay(150).ContinueWith(delegate
            {
                Interlocked.Exchange(ref pollQueued, 0);
                Poll();
            });
        }

        void Poll()
        {
            while (true)
            {
                if (Interlocked.Exchange(ref pollRunning, 1) != 0)
                {
                    Interlocked.Exchange(ref pollPending, 1);
                    return;
                }
                try { PollOnce(); }
                finally { Interlocked.Exchange(ref pollRunning, 0); }
                if (Interlocked.Exchange(ref pollPending, 0) == 0) return;
            }
        }

        void PollOnce()
        {
            AudioState audio = null;
            try { audio = GetAudioState(); } catch (Exception e) { Store.Log(e); audio = new AudioState(); }

            bool scanLegacy = cachedLegacy != null || (DateTime.UtcNow - lastLegacyScan).TotalSeconds >= 3.0;
            if (scanLegacy)
            {
                try { cachedLegacy = FindLegacy(audio.Pids); } catch (Exception e) { Store.Log(e); }
                lastLegacyScan = DateTime.UtcNow;
            }
            Legacy legacy = cachedLegacy;
            legacyHwnd = legacy != null ? legacy.Hwnd : IntPtr.Zero;
            if ((DateTime.UtcNow - lastTabScan).TotalSeconds >= 6.0 || tabs == null)
            {
                RefreshTabs();
                lastTabScan = DateTime.UtcNow;
            }

            var list = new List<Source>();
            var extTabs = BrowserBridge.Snapshot();
            foreach (var et in extTabs)
            {
                list.Add(new Source
                {
                    Key = "ext|" + et.TabId, Title = et.Title, Artist = et.Artist, Proc = et.App,
                    Playing = et.Playing, IsExt = true, ExtTabId = et.TabId, ExtArtUrl = et.ArtUrl, ExtApp = et.App
                });
            }
            List<SmtcItem> smtcs = null;
            if (supported) { try { smtcs = Rt.List(); } catch (Exception e) { Store.Log(e); } }
            var tabsNow = tabs ?? new List<TabInfo>();
            // Có legacy player hoặc tab trình duyệt đang báo loa -> quét mỗi 2s để bắt dừng/mute kịp thời
            Fast(legacy != null || tabsNow.Count > 0);

            var tabProcs = new HashSet<string>();
            foreach (var t in tabsNow) tabProcs.Add(t.Proc);

            var browserSmtc = new Dictionary<string, SmtcItem>();
            if (smtcs != null)
                foreach (var s in smtcs)
                {
                    string proc = ProcName(s.Id);
                    string idLow = (s.Id ?? "").ToLowerInvariant();
                    bool isBrowser = proc == "msedge" || proc == "chrome" ||
                        idLow.Contains("msedge") || idLow.Contains("microsoftedge");
                    if (isBrowser && (extTabs.Count > 0 || tabProcs.Contains(proc)))
                    {
                        SmtcItem prev;
                        if (!browserSmtc.TryGetValue(proc, out prev) || (s.Playing && !prev.Playing))
                            browserSmtc[proc] = s;
                        continue;
                    }
                    list.Add(new Source { Key = "smtc|" + RuntimeHelpers.GetHashCode(s.Ref) + "|" + (s.Id ?? ""), Proc = s.Id, Smtc = s.Ref, Playing = s.Playing });
                }

            var procTabCount = new Dictionary<string, int>();
            foreach (var t in tabsNow)
            {
                int c;
                procTabCount.TryGetValue(t.Proc, out c);
                procTabCount[t.Proc] = c + 1;
            }

            var coveredProcs = new HashSet<string>();
            foreach (var t in tabsNow)
            {
                bool dupExt = false;
                string tn = (t.Title ?? "").ToLowerInvariant();
                for (int ei = 0; ei < extTabs.Count; ei++)
                {
                    var et = extTabs[ei];
                    string etTitle = (et.Title ?? "").Trim();
                    if (TitleMatches(etTitle, t.Title) ||
                        (etTitle.Length >= 3 && tn.Contains(etTitle.ToLowerInvariant())) ||
                        (et.App == "Spotify Web" && tn.Contains("spotify")) ||
                        (et.App == "YouTube Music" && tn.Contains("youtube music")) ||
                        (et.App == "SoundCloud" && tn.Contains("soundcloud")))
                    {
                        dupExt = true;
                        break;
                    }
                }
                if (dupExt) continue;
                SmtcItem b;
                browserSmtc.TryGetValue(t.Proc, out b);
                bool tabAudible = IsProcAudible(t.Proc, audio);
                bool tabPlaying = tabAudible || (b != null && b.Playing);
                if (!tabPlaying) continue;

                // Trình duyệt chỉ có 1 tab báo loa và đang có SMTC Playing (hoặc vừa pause, peak thực = 0):
                // dùng thẳng phiên SMTC để lấy đúng tên bài, nghệ sĩ, ảnh bìa và tránh nháy chữ "YouTube"
                int countInProc = 0;
                procTabCount.TryGetValue(t.Proc, out countInProc);
                if (countInProc == 1 && b != null && (b.Playing || !IsProcAudible(t.Proc, audio)))
                    continue;

                coveredProcs.Add(t.Proc);
                list.Add(new Source { Key = t.Key, Title = t.Title, Proc = t.Proc, Playing = tabPlaying, IsTab = true, Smtc = b != null ? b.Ref : null, Hwnd = t.Hwnd });
            }

            // Giữ lại SMTC của trình duyệt nếu không có tab nào khớp (kể cả khi đang pause để còn hiện trong tab Music)
            foreach (var kv in browserSmtc)
            {
                string kvIdLow = (kv.Value.Id ?? "").ToLowerInvariant();
                if (extTabs.Count > 0 && (kv.Key == "msedge" || kv.Key == "chrome" ||
                    kvIdLow.Contains("msedge") || kvIdLow.Contains("microsoftedge"))) continue;
                if (coveredProcs.Contains(kv.Key)) continue;
                var s = kv.Value;
                list.Add(new Source { Key = "smtc|" + RuntimeHelpers.GetHashCode(s.Ref) + "|" + (s.Id ?? ""), Proc = s.Id, Smtc = s.Ref, Playing = s.Playing });
            }
            if (legacy != null)
                list.Add(new Source { Key = "legacy|" + legacy.Proc + "|" + legacy.Hwnd, Title = legacy.Title, Artist = legacy.Artist, Proc = legacy.Proc, Playing = legacy.Playing, IsLegacy = true, Thumb = legacy.Thumb, Hwnd = legacy.Hwnd });

            if (list.Count == 0)
            {
                sources = list; selected = null; selectedKey = null; pinnedPausedKey = null; selectedIndex = 0; selectedCount = 0;
                int seq0 = Interlocked.Increment(ref viewSeq);
                activeSmtc = null; activeExtTabId = null; useLegacy = false;
                OnInfo(seq0, null, null, null, false, null, 0, 0);
                return;
            }
            int idx = -1;
            if (selectedKey != null)
                for (int i = 0; i < list.Count; i++) if (list[i].Key == selectedKey) { idx = i; break; }
            int playIdx = -1;
            for (int i = 0; i < list.Count; i++) if (list[i].Playing) { playIdx = i; break; }
            if (playIdx >= 0) lastPlayingUtc = DateTime.UtcNow;
            // Giữ bài đang pause một lúc để xem lyric; idle quá lâu thì mới ẩn về trạng thái trống.
            bool pausedRecent = (DateTime.UtcNow - lastPlayingUtc) < TimeSpan.FromSeconds(300);
            bool showIdle = false;
            if (idx < 0)
            {
                if (playIdx >= 0) { idx = playIdx; selectedKey = list[idx].Key; pinnedPausedKey = null; }
                else if (pausedRecent) { idx = 0; selectedKey = list[idx].Key; pinnedPausedKey = null; }
                else showIdle = true;
            }
            else if (list[idx].Playing)
            {
                pinnedPausedKey = null;
            }
            else if (pinnedPausedKey != selectedKey)
            {
                // Nguồn tự chọn mà ngừng phát: có nguồn khác đang phát thì nhảy sang.
                // Nguồn user tự chuyển sang lúc đang pause thì giữ nguyên.
                if (playIdx >= 0) { idx = playIdx; selectedKey = list[idx].Key; }
                else if (!pausedRecent) showIdle = true;
            }
            if (showIdle)
            {
                sources = list; selected = null; selectedIndex = idx < 0 ? 0 : idx; selectedCount = list.Count;
                int seqIdle = Interlocked.Increment(ref viewSeq);
                activeSmtc = null; activeExtTabId = null; useLegacy = false;
                OnInfo(seqIdle, null, null, null, false, null, selectedIndex, list.Count);
                return;
            }
            sources = list; selected = list[idx]; selectedIndex = idx; selectedCount = list.Count;
            if (!string.IsNullOrEmpty(selectedKey) && selectedKey != savedSelectedKey)
            {
                savedSelectedKey = selectedKey;
                try { Store.Save("music-state", new SavedMusicState { SelectedKey = selectedKey }); } catch (Exception e) { Store.Log(e); }
            }
            ShowSelected(selected, idx, list.Count, Interlocked.Increment(ref viewSeq));
        }

        void ShowSelected(Source src, int idx, int count, int seq)
        {
            if (src.IsExt)
            {
                useLegacy = false; activeSmtc = null;
                activeExtTabId = src.ExtTabId;
                object extThumb = !string.IsNullOrEmpty(src.ExtArtUrl) ? (object)("url:" + src.ExtArtUrl) : null;
                OnInfo(seq, src.Title, src.Artist, src.ExtApp, src.Playing, extThumb, idx, count);
                return;
            }
            if (src.IsLegacy)
            {
                activeExtTabId = null;
                useLegacy = true; activeSmtc = null;
                OnInfo(seq, src.Title, src.Artist, src.Proc, src.Playing, src.Thumb, idx, count);
                return;
            }
            if (src.IsTab)
            {
                activeExtTabId = null;
                useLegacy = false; activeSmtc = null;
                string tabTitle = src.Title;
                string tabProc = src.Proc;
                bool tabPlaying = src.Playing;
                string tabChannel = ExtractTabChannel(tabTitle, CleanTabTitle(tabTitle));
                object b = src.Smtc;
                if (b == null)
                {
                    OnInfo(seq, tabTitle, tabChannel, tabProc + ".exe", tabPlaying, null, idx, count);
                    return;
                }
                try
                {
                    Rt.Read(b, delegate(string t, string a, string id, bool play, object thumb)
                    {
                        if (seq != viewSeq) return;
                        if (!TitleMatches(t, tabTitle))
                        {
                            bool matchedOtherTab = false;
                            var listNow = sources;
                            if (listNow != null)
                                for (int i = 0; i < listNow.Count; i++)
                                {
                                    var other = listNow[i];
                                    if (other.IsTab && other.Proc == tabProc && TitleMatches(t, other.Title))
                                    { matchedOtherTab = true; break; }
                                }
                            if (matchedOtherTab || !play || string.IsNullOrWhiteSpace(t))
                            {
                                OnInfo(seq, tabTitle, tabChannel, tabProc + ".exe", tabPlaying, null, idx, count);
                                return;
                            }
                        }
                        activeSmtc = b;
                        OnInfo(seq, t, a, id, play, thumb, idx, count);
                    });
                }
                catch (Exception e) { Store.Log(e); }
                return;
            }
            activeExtTabId = null;
            useLegacy = false; activeSmtc = src.Smtc;
            object s = src.Smtc;
            try
            {
                Rt.Read(s, delegate(string t, string a, string id, bool play, object thumb)
                {
                    if (seq != viewSeq) return;
                    OnInfo(seq, t, a, id, play, thumb, idx, count);
                });
            }
            catch (Exception e) { Store.Log(e); }
        }

        public void Step(int d)
        {
            var list = sources;
            if (list == null || list.Count < 2) return;
            int i = selectedIndex;
            if (i < 0 || i >= list.Count || list[i].Key != selectedKey)
            {
                i = -1;
                for (int j = 0; j < list.Count; j++) if (list[j].Key == selectedKey) { i = j; break; }
            }
            if (i < 0) i = 0;
            var picked = list[(i + d + list.Count) % list.Count];
            selectedKey = picked.Key;
            pinnedPausedKey = picked.Playing ? null : picked.Key;
            Poll();
        }

        static string ProcName(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            string s = id.Contains("!") ? id.Substring(id.LastIndexOf('!') + 1) : id;
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
            s = s.ToLowerInvariant();
            if (s == "msedge" || s == "microsoftedge") return "msedge";
            if (s == "chrome" || s == "googlechrome") return "chrome";
            return s;
        }

        static bool TitleMatches(string a, string b)
        {
            string x = NormTitle(a), y = NormTitle(b);
            if (x.Length == 0 || y.Length == 0) return false;
            return x == y || x.Contains(y) || y.Contains(x);
        }

        static string CleanTabTitle(string raw)
        {
            string s = raw ?? "";
            int p = s.LastIndexOf(" - Memory usage - ", StringComparison.OrdinalIgnoreCase);
            if (p > 0) s = s.Substring(0, p);
            p = s.LastIndexOf(" - ", StringComparison.Ordinal);
            if (p > 0) s = s.Substring(0, p);
            return CleanTitleText(s);
        }

        static string ExtractTabChannel(string raw, string cleanTitle)
        {
            string s = (raw ?? "").Trim();
            int p = s.LastIndexOf(" - Memory usage - ", StringComparison.OrdinalIgnoreCase);
            if (p > 0) s = s.Substring(0, p);
            s = CleanTitleText(s);
            string title = (cleanTitle ?? "").Trim();
            if (title.Length == 0 || !s.StartsWith(title + " - ", StringComparison.Ordinal)) return "";
            string tail = s.Substring(title.Length + 3).Trim();
            if (tail.Equals("YouTube", StringComparison.OrdinalIgnoreCase) ||
                tail.Equals("YouTube Music", StringComparison.OrdinalIgnoreCase) ||
                tail.Equals("SoundCloud", StringComparison.OrdinalIgnoreCase))
                return "";
            return tail;
        }

        // Audible tabs in Edge/Chrome carry an AlertIndicatorButton; tab name holds "title - <audio status>".
        // shortcut: browsers localize that status, so strip the last " - <status>" segment instead of translating it.
        static bool HasBrowserProcess()
        {
            var edge = Process.GetProcessesByName("msedge");
            bool any = edge.Length > 0;
            for (int i = 0; i < edge.Length; i++) edge[i].Dispose();
            if (any) return true;
            var chr = Process.GetProcessesByName("chrome");
            any = chr.Length > 0;
            for (int i = 0; i < chr.Length; i++) chr[i].Dispose();
            return any;
        }

        static bool SameTabs(List<TabInfo> a, List<TabInfo> b)
        {
            if (a == null || b == null) return a == b;
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
                if (a[i].Key != b[i].Key) return false;
            return true;
        }

        static List<TabInfo> ScanBrowserTabs()
        {
            var found = new List<TabInfo>();
            if (!HasBrowserProcess()) return found;
            var keys = new HashSet<string>();
            var wins = AutomationElement.RootElement.FindAll(TreeScope.Children, System.Windows.Automation.Condition.TrueCondition);
            for (int i = 0; i < wins.Count; i++)
            {
                var w = wins[i];
                string cls = "";
                try { cls = w.Current.ClassName ?? ""; } catch (Exception) { continue; }
                if (cls != "Chrome_WidgetWin_1") continue;

                string proc; int hwnd = 0;
                try
                {
                    using (var pr = Process.GetProcessById(w.Current.ProcessId))
                        proc = pr.ProcessName.ToLowerInvariant();
                    if (proc != "chrome" && proc != "msedge") continue;
                    hwnd = w.Current.NativeWindowHandle;
                }
                catch (Exception) { continue; }

                AutomationElementCollection tabEls;
                try
                {
                    tabEls = w.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem));
                }
                catch (Exception) { continue; }
                for (int j = 0; j < tabEls.Count; j++)
                {
                    var tab = tabEls[j];
                    try
                    {
                        if (tab.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ClassNameProperty, "AlertIndicatorButton")) == null) continue;
                        string title = CleanTabTitle(tab.Current.Name);
                        if (title.Length == 0) title = "Đa phương tiện";
                        string key = "tab|" + proc + "|" + hwnd + "|" + title;
                        int dup = 0; string k = key;
                        while (!keys.Add(k)) { dup++; k = key + "|" + dup; }
                        found.Add(new TabInfo { Key = k, Title = title, Proc = proc, Hwnd = (IntPtr)hwnd });
                    }
                    catch (Exception) { }
                }
            }
            return found;
        }

        void RefreshTabs()
        {
            if (DateTime.UtcNow - tabsAt < TimeSpan.FromSeconds(1)) return;
            if (Interlocked.Exchange(ref tabsScanning, 1) != 0) return;
            tabsAt = DateTime.UtcNow;
            Task.Run(delegate
            {
                try
                {
                    var next = ScanBrowserTabs();
                    bool changed = !SameTabs(tabs, next);
                    tabs = next;
                    if (changed && self != null) self.Poll();
                }
                catch (Exception e) { Store.Log(e); }
                finally { tabsScanning = 0; }
            });
        }

        void Fast(bool on)
        {
            if (on == isFast) return;
            isFast = on;
            var want = TimeSpan.FromSeconds(on ? 2 : 10);
            if (Application.Current != null)
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate { if (timer != null && timer.Interval != want) timer.Interval = want; }));
        }

        // Strip the browser's " - YouTube" suffix (spaces optional) before cache/compare/show.
        static string CleanTitleText(string raw)
        {
            string s = System.Text.RegularExpressions.Regex.Replace(raw ?? "", @"\s*[-|]\s*YouTube(\s+Music)?$", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Trim();
            return s;
        }

        // Same song on a browser tab ("... - YouTube") and in SMTC should share one cache entry.
        static string NormTitle(string t)
        {
            return CleanTitleText(t).ToLowerInvariant();
        }

        // Separate cache per app + clean title so Edge and Chrome (or different tracks) never reuse each other's cover.
        static string KeyFor(string id, string cleanTitle)
        {
            return ProcName(id) + "::" + cleanTitle;
        }

        void OnInfo(int seq, string t, string a, string id, bool play, object thumb, int idx, int count)
        {
            // Bỏ LogMeta() đồng bộ để không tốn I/O & quét file mỗi lần đổi bài
            if (Application.Current == null) return;
            Application.Current.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (seq != viewSeq) return;
                pendingSeq = seq; pendingT = t; pendingA = a; pendingId = id;
                pendingPlay = play; pendingThumb = thumb; pendingIdx = idx; pendingCount = count;
                pendingHas = t != null;
                if (infoDebounce == null)
                {
                    infoDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                    infoDebounce.Tick += delegate { infoDebounce.Stop(); ApplyInfo(); };
                }
                infoDebounce.Stop(); infoDebounce.Start();
            }));
        }

        void ApplyInfo()
        {
            if (pendingSeq != viewSeq) return;
            int idx = pendingIdx, count = pendingCount;
            string t = pendingT, a = pendingA, id = pendingId;
            bool play = pendingPlay; object thumb = pendingThumb;
            sessionIdx = idx; sessionCount = count;
            has = pendingHas;
            if (!has)
            {
                playing = false; art = null; shownKey = "";
                currentCacheKey = ""; pendingCoverRef = null; pendingCoverCacheKey = ""; coverRequested = false;
                coverTentative = false; coverChecksLeft = 0; currentThumbSig = 0; prevSongThumbSig = 0;
                coverNextCheckUtc = DateTime.MinValue; coverFallbackTried = false;
                Interlocked.Increment(ref coverReqSeq);
                if (lastLiveSent != null) { lastLiveSent = null; App.Notch.SetLive("music", null); }
                SetVizMeterProcs(null);
                NotifyPlayState();
                ResetLyricsForTrack("", LyricState.Idle);
                if (viewActive) Render();
                return;
            }

            t = CleanTitleText(t);
            if (t.Length == 0) t = "Không rõ tên";
            string cacheKey = KeyFor(id, t);
            Cover c = null;
            covers.TryGetValue(cacheKey, out c);
            string incomingArtist = (a ?? "").Trim();
            string finalArtist;
            if (t != title)
                finalArtist = incomingArtist.Length > 0 ? incomingArtist : (c != null ? c.Artist ?? "" : "");
            else
                finalArtist = incomingArtist.Length > 0 ? incomingArtist : artist;
            if (finalArtist.Length > 0)
            {
                if (c == null) { c = new Cover(); covers[cacheKey] = c; }
                c.Artist = finalArtist;
            }
            bool cachedImg = c != null && c.Image != null;
            title = t; artist = finalArtist; app = AppName(id); playing = play;

            if (cacheKey != currentCacheKey)
            {
                if (currentThumbSig != 0) prevSongThumbSig = currentThumbSig;
                currentCacheKey = cacheKey;
                currentThumbSig = 0;
                art = cachedImg ? c.Image : null;
                coverRequested = false;
                coverTentative = false;
                coverChecksLeft = 2;
                coverNextCheckUtc = DateTime.MinValue;
                coverFallbackTried = false;
                pendingCoverRef = null;
                pendingCoverCacheKey = "";
                Interlocked.Increment(ref coverReqSeq);
                ResetLyricsForTrack(cacheKey, LyricState.Empty);
            }
            if ((!cachedImg || coverTentative) && thumb != null)
            {
                pendingCoverRef = thumb;
                pendingCoverCacheKey = cacheKey;
            }

            var key = cacheKey + "\n" + finalArtist + ((thumb != null || cachedImg) ? "\n+" : "");
            if (key != shownKey)
            {
                shownKey = key;
                art = cachedImg ? c.Image : null;
                var song = t + "\n" + finalArtist;
                if (play && !App.Notch.IsOpen && song != flashedSong) expandUntil = DateTime.UtcNow.AddSeconds(4);
                flashedSong = song;
            }

            EnsureCoverLoaded();

            string artistPart = finalArtist.Length > 0 ? " · " + finalArtist : "";
            liveShort = "♪ " + t + artistPart;
            string liveText = play ? liveShort : null;
            if (liveText != lastLiveSent)
            {
                lastLiveSent = liveText;
                App.Notch.SetLive("music", liveText, UI.Primary);
            }
            SetVizMeterProcs(MeterProcsFor(selected));
            NotifyPlayState();
            if (viewActive) Render();
        }

        void EnsureCoverLoaded()
        {
            if (!viewActive || coverRequested) return;
            if (art != null && !coverTentative) return;
            if (DateTime.UtcNow < coverNextCheckUtc) return;
            object thumbRef = pendingCoverRef;
            if (thumbRef == null && coverFallbackTried) return;

            coverRequested = true;
            int reqId = Interlocked.Increment(ref coverReqSeq);
            string cacheKey = string.IsNullOrEmpty(pendingCoverCacheKey) ? currentCacheKey : pendingCoverCacheKey;
            try
            {
                string urlTag = thumbRef as string;
                if (urlTag != null && urlTag.StartsWith("url:", StringComparison.Ordinal))
                    BrowserBridge.FetchArt(urlTag.Substring(4), delegate(byte[] bytes) { OnThumb(reqId, cacheKey, bytes, true); });
                else if (thumbRef != null)
                    Rt.Thumb(thumbRef, delegate(byte[] bytes) { OnThumb(reqId, cacheKey, bytes, false); });
                else
                {
                    // SMTC co bai khong tra thumbnail (null) -> tim cover theo ten bai + ca si.
                    coverFallbackTried = true;
                    BrowserBridge.FetchSearchArt(title, artist, delegate(byte[] bytes) { OnThumb(reqId, cacheKey, bytes, true); });
                }
            }
            catch (Exception e)
            {
                coverRequested = false;
                Store.Log(e);
            }
        }

        void ScheduleCoverRetry(int reqId, int delayMs, string cacheKey)
        {
            Task.Delay(delayMs).ContinueWith(delegate
            {
                if (reqId == coverReqSeq && viewActive && coverTentative && cacheKey == currentCacheKey && self != null)
                    self.SchedulePoll();
            });
        }

        static ulong ThumbSig(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return 0;
            unchecked
            {
                ulong h = 14695981039346656037UL;
                h ^= (ulong)bytes.Length;
                h *= 1099511628211UL;
                int step = Math.Max(1, bytes.Length / 1024);
                for (int i = 0; i < bytes.Length; i += step)
                {
                    h ^= bytes[i];
                    h *= 1099511628211UL;
                }
                return h;
            }
        }

        void OnThumb(int reqId, string cacheKey, byte[] bytes, bool fromUrl)
        {
            if (Application.Current == null) return;
            if (reqId != coverReqSeq || cacheKey != currentCacheKey) return;

            if (bytes == null || bytes.Length == 0)
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (reqId != coverReqSeq || cacheKey != currentCacheKey) return;
                    coverRequested = false;
                    if (coverChecksLeft > 0)
                    {
                        int delay = coverChecksLeft == 2 ? 800 : 1400;
                        coverChecksLeft--;
                        coverTentative = true;
                        coverNextCheckUtc = DateTime.UtcNow.AddMilliseconds(delay);
                        ScheduleCoverRetry(reqId, delay + 50, cacheKey);
                    }
                }));
                return;
            }

            ulong sig = ThumbSig(bytes);
            if (sig != 0 && sig == currentThumbSig && !coverTentative)
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (reqId == coverReqSeq) coverRequested = false;
                }));
                return;
            }

            // Trùng byte với ảnh bài trước -> nghi Edge chưa cập nhật artwork, chờ retry trước khi chốt cache
            if (!fromUrl && prevSongThumbSig != 0 && sig == prevSongThumbSig && coverChecksLeft > 0)
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (reqId != coverReqSeq || cacheKey != currentCacheKey) return;
                    coverRequested = false;
                    int delay = coverChecksLeft == 2 ? 800 : 1400;
                    coverChecksLeft--;
                    coverTentative = true;
                    coverNextCheckUtc = DateTime.UtcNow.AddMilliseconds(delay);
                    ScheduleCoverRetry(reqId, delay + 50, cacheKey);
                }));
                return;
            }

            BitmapSource bi = null;
            try
            {
                using (var ms = new MemoryStream(bytes))
                {
                    var bmp = new BitmapImage();
                    bmp.BeginInit();
                    bmp.StreamSource = ms;
                    bmp.DecodePixelWidth = 320;
                    bmp.CacheOption = BitmapCacheOption.OnLoad;
                    bmp.EndInit();
                    bmp.Freeze();
                    bi = bmp;
                    if (bi.PixelWidth > 0 && bi.PixelHeight > 0 && bi.PixelWidth != bi.PixelHeight)
                    {
                        int side = Math.Min(bi.PixelWidth, bi.PixelHeight);
                        var cb = new CroppedBitmap(bi, new Int32Rect((bi.PixelWidth - side) / 2, (bi.PixelHeight - side) / 2, side, side));
                        cb.Freeze();
                        bi = cb;
                    }
                }
            }
            catch (Exception e)
            {
                Store.Log(e);
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (reqId == coverReqSeq) coverRequested = false;
                }));
                return;
            }

            Application.Current.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (reqId != coverReqSeq || cacheKey != currentCacheKey) return;
                coverRequested = false;
                coverTentative = false;
                coverChecksLeft = 0;
                currentThumbSig = sig;
                pendingCoverRef = null;
                pendingCoverCacheKey = "";
                Cover c;
                if (!covers.TryGetValue(cacheKey, out c)) { c = new Cover(); covers[cacheKey] = c; }
                c.Image = bi;
                c.AccentKnown = false; c.HasAccent = false;
                art = bi;
                if (viewActive) Render();
            }));
        }

        static string AppName(string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            var s = id.Contains("!") ? id.Substring(id.LastIndexOf('!') + 1) : id;
            if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s.Substring(0, s.Length - 4);
            var low = s.ToLowerInvariant();
            if (low == "msedge") return "Microsoft Edge";
            if (low.StartsWith("mpc-hc")) return "MPC-HC";
            if (low.StartsWith("mpc-be")) return "MPC-BE";
            if (low == "wmplayer") return "Windows Media Player";
            return s.Length > 0 ? char.ToUpper(s[0]) + s.Substring(1) : s;
        }

        public static bool Control(int c)
        {
            if (activeExtTabId != null)
            {
                BrowserBridge.EnqueueCmd(activeExtTabId, c < 0 ? "prev" : c > 0 ? "next" : "toggle");
                return true;
            }
            try
            {
                if (useLegacy && legacyHwnd != IntPtr.Zero)
                {
                    // APPCOMMAND_MEDIA_PREVIOUSTRACK = 12, NEXTTRACK = 11, PLAY_PAUSE = 14, sent to the player window
                    int cmd = c < 0 ? 12 : c > 0 ? 11 : 14;
                    SendMessage(legacyHwnd, 0x0319, legacyHwnd, (IntPtr)(cmd << 16));
                    if (self != null) self.SchedulePoll();
                    return true;
                }
                object s = activeSmtc;
                if (s != null) { Rt.Cmd(s, c); return true; }
            }
            catch (Exception e) { Store.Log(e); }
            return false;
        }

        static void Cmd(int c) { Control(c); }

        // ---- legacy players without SMTC (Windows Media Player, MPC-HC/BE, Winamp) ----
        // Name from the window title; playing = the process has an active audio session in Windows.
        static readonly string[] Players = { "wmplayer", "mpc-hc64", "mpc-hc", "mpc-be64", "mpc-be", "winamp" };
        static readonly HashSet<string> PlayerSet = new HashSet<string>(Players, StringComparer.OrdinalIgnoreCase);
        static readonly string[] MediaExt = { ".mp3", ".mp4", ".mkv", ".avi", ".flac", ".wav", ".m4a", ".wmv", ".wma", ".mov", ".webm", ".ogg", ".aac", ".ts" };
        static volatile bool useLegacy;
        static IntPtr legacyHwnd;

        class Legacy { public string Title, Proc, Artist = ""; public IntPtr Hwnd; public bool Playing; public object Thumb; }

        static MusicTool self;   // lets background scans ask for a refresh

        // ---- WMP: which media file does the process have open? (no SMTC, title has no track name) ----
        static string wmpPath; static int wmpPid; static DateTime wmpScanAt = DateTime.MinValue; static int wmpScanning;

        // Returns the last known file at once; rescans on a background thread (about 35 ms) every 10 s while playing.
        static string WmpFile(int pid, bool playing)
        {
            if (pid != wmpPid) { wmpPid = pid; wmpPath = null; wmpScanAt = DateTime.MinValue; }
            bool due = DateTime.UtcNow - wmpScanAt > TimeSpan.FromSeconds(playing ? 10 : 60);
            if (due && System.Threading.Interlocked.Exchange(ref wmpScanning, 1) == 0)
            {
                wmpScanAt = DateTime.UtcNow;
                System.Threading.Tasks.Task.Run(delegate
                {
                    try
                    {
                        var f = OpenMediaFile(pid);
                        if (f != wmpPath) { wmpPath = f; if (self != null) self.Poll(); }
                    }
                    catch (Exception e) { Store.Log(e); }
                    finally { wmpScanning = 0; }
                });
            }
            return wmpPath;
        }

        // Lists the process's handles, keeps disk files with a media extension. Pipes are skipped with GetFileType,
        // because asking a pipe handle for its name can hang the thread.
        static string OpenMediaFile(int pid)
        {
            int len = 1 << 20, ret; IntPtr buf;
            while (true)
            {
                buf = Marshal.AllocHGlobal(len);
                int st = NtQuerySystemInformation(64, buf, len, out ret);   // SystemExtendedHandleInformation
                if (st == 0) break;
                Marshal.FreeHGlobal(buf);
                if (st != unchecked((int)0xC0000004) || len > (64 << 20)) return null;   // not "buffer too small", or absurd size
                len = Math.Max(len * 2, ret + 65536);
            }
            IntPtr proc = IntPtr.Zero;
            try
            {
                proc = OpenProcess(0x40, false, pid);   // PROCESS_DUP_HANDLE
                if (proc == IntPtr.Zero) return null;
                long count = Marshal.ReadIntPtr(buf).ToInt64();
                int ps = IntPtr.Size, entry = 3 * ps + 16, first = 2 * ps;
                for (long i = 0; i < count; i++)
                {
                    var e = new IntPtr(buf.ToInt64() + first + i * entry);
                    if (Marshal.ReadIntPtr(e, ps).ToInt64() != pid) continue;
                    IntPtr dup;
                    if (!DuplicateHandle(proc, Marshal.ReadIntPtr(e, 2 * ps), GetCurrentProcess(), out dup, 0, false, 2)) continue;
                    try
                    {
                        if (GetFileType(dup) != 1) continue;   // FILE_TYPE_DISK only
                        var sb = new System.Text.StringBuilder(1024);
                        if (GetFinalPathNameByHandle(dup, sb, 1024, 0) <= 0) continue;
                        var path = sb.ToString();
                        if (path.StartsWith(@"\\?\UNC\")) path = @"\\" + path.Substring(8);
                        else if (path.StartsWith(@"\\?\")) path = path.Substring(4);
                        var low = path.ToLowerInvariant();
                        foreach (var ext in MediaExt) if (low.EndsWith(ext)) return path;
                    }
                    finally { CloseHandle(dup); }
                }
                return null;
            }
            finally
            {
                if (proc != IntPtr.Zero) CloseHandle(proc);
                Marshal.FreeHGlobal(buf);
            }
        }

        // Title, artist and cover from the file's own metadata, read once per file. File name until it arrives.
        static string metaPath, metaTitle = "", metaArtist = ""; static object metaThumb;

        static void FillFromFile(Legacy l, string path)
        {
            if (path == null) { l.Title = "Không rõ tên bài"; return; }
            l.Title = CleanTitle(Path.GetFileName(path));
            if (metaPath == path)
            {
                if (metaTitle.Length > 0) l.Title = metaTitle;
                l.Artist = metaArtist; l.Thumb = metaThumb;
                return;
            }
            metaPath = path; metaTitle = ""; metaArtist = ""; metaThumb = null;   // set first: a failed read is not retried every poll
            if (!supported) return;
            try
            {
                Rt.FileInfo(path, delegate(string t, string a, object th)
                {
                    if (metaPath != path) return;   // track changed meanwhile
                    metaTitle = t; metaArtist = a; metaThumb = th;
                    if (self != null) self.Poll();
                });
            }
            catch (Exception e) { Store.Log(e); }
        }

        [DllImport("ntdll.dll")] static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool DuplicateHandle(IntPtr srcProc, IntPtr src, IntPtr dstProc, out IntPtr dst, int access, bool inherit, int options);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
        [DllImport("kernel32.dll")] static extern int GetFileType(IntPtr h);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern int GetFinalPathNameByHandle(IntPtr h, System.Text.StringBuilder sb, int len, int flags);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);

        static Legacy FindLegacy(HashSet<int> active)
        {
            if (active == null) active = new HashSet<int>();
            Legacy best = null;
            Process[] all = null;
            try { all = Process.GetProcesses(); }
            catch (Exception) { return null; }
            for (int i = 0; i < all.Length; i++)
            {
                var p = all[i];
                try
                {
                    string name = p.ProcessName;
                    if (!PlayerSet.Contains(name)) continue;
                    var h = p.MainWindowHandle;
                    if (h == IntPtr.Zero) continue;
                    bool playing = active.Contains(p.Id);
                    string procLow = name.ToLowerInvariant();
                    var l = new Legacy { Title = CleanTitle(p.MainWindowTitle), Proc = procLow, Hwnd = h, Playing = playing };
                    if (l.Title.Length == 0 && procLow == "wmplayer") FillFromFile(l, WmpFile(p.Id, playing));
                    if (l.Title.Length == 0) continue;
                    if (best == null || (l.Playing && !best.Playing)) best = l;
                }
                catch (InvalidOperationException) { }
                catch (Exception) { }
                finally { p.Dispose(); }
            }
            return best;
        }

        static string CleanTitle(string t)
        {
            t = (t ?? "").Trim();
            foreach (var suffix in new[] { " - Windows Media Player", " - MPC-HC", " - MPC-BE", " - Winamp" })
                if (t.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) t = t.Substring(0, t.Length - suffix.Length).Trim();
            var low = t.ToLowerInvariant();
            if (low == "windows media player" || low.StartsWith("mpc-hc") || low.StartsWith("mpc-be") || low.StartsWith("winamp")) return "";
            foreach (var ext in MediaExt)
                if (low.EndsWith(ext)) { t = t.Substring(0, t.Length - ext.Length); break; }
            return t;
        }

        class AudioState
        {
            public HashSet<int> Pids = new HashSet<int>();
            public HashSet<string> ActiveProcs = new HashSet<string>();
            public HashSet<string> AudibleProcs = new HashSet<string>();
        }

        static readonly Dictionary<string, DateTime> lastAudibleAt = new Dictionary<string, DateTime>();
        static readonly Dictionary<int, string> pidNameCache = new Dictionary<int, string>();
        static readonly object audioStateLock = new object();

        static AudioState GetAudioState()
        {
            var st = new AudioState();
            IMMDeviceEnumerator en = null; IMMDevice dev = null; IAudioSessionManager2 mgr = null; IAudioSessionEnumerator list = null;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                if (en.GetDefaultAudioEndpoint(0, 1, out dev) != 0) return st;   // eRender, eMultimedia
                var iid = typeof(IAudioSessionManager2).GUID; object o;
                if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) return st;   // CLSCTX_ALL
                mgr = (IAudioSessionManager2)o;
                if (mgr.GetSessionEnumerator(out list) != 0) return st;
                int n; list.GetCount(out n);
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl2 s;
                    if (list.GetSession(i, out s) != 0 || s == null) continue;
                    try
                    {
                        int state; uint pid;
                        if (s.GetState(out state) >= 0 && state == 1 && s.GetProcessId(out pid) >= 0 && pid != 0)
                        {
                            st.Pids.Add((int)pid);
                            string procName = "";
                            lock (audioStateLock)
                            {
                                if (!pidNameCache.TryGetValue((int)pid, out procName))
                                {
                                    try
                                    {
                                        using (var p = Process.GetProcessById((int)pid))
                                            procName = ProcName(p.ProcessName);
                                    }
                                    catch (Exception) { procName = ""; }
                                    pidNameCache[(int)pid] = procName;
                                }
                            }
                            if (procName.Length > 0) st.ActiveProcs.Add(procName);

                            float peak = 0f;
                            bool metered = false;
                            var meter = s as IAudioMeterInformation;
                            if (meter != null)
                            {
                                try { metered = meter.GetPeakValue(out peak) >= 0; }
                                catch (Exception) { metered = false; }
                            }
                            // Đọc được meter thì cần có tín hiệu âm thanh thật (> 0.0005), tránh nhầm tab im lặng/mute
                            if (procName.Length > 0 && (!metered || peak > 0.0005f))
                                st.AudibleProcs.Add(procName);
                        }
                    }
                    finally { Marshal.ReleaseComObject(s); }
                }
                lock (audioStateLock)
                {
                    var stale = pidNameCache.Keys.Where(k => !st.Pids.Contains(k)).ToList();
                    foreach (var k in stale) pidNameCache.Remove(k);
                }
            }
            catch (Exception e) { Store.Log(e); }
            finally
            {
                if (list != null) Marshal.ReleaseComObject(list);
                if (mgr != null) Marshal.ReleaseComObject(mgr);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
            }
            return st;
        }

        static bool IsProcAudible(string proc, AudioState audio)
        {
            if (string.IsNullOrEmpty(proc) || audio == null) return false;
            string key = ProcName(proc);
            DateTime now = DateTime.UtcNow;
            lock (audioStateLock)
            {
                if (audio.AudibleProcs.Contains(key))
                {
                    lastAudibleAt[key] = now;
                    return true;
                }
                // Giữ 2.5s nếu session vẫn Active để đoạn im lặng ngắn giữa bài không làm nháy pill
                DateTime last;
                if (audio.ActiveProcs.Contains(key) && lastAudibleAt.TryGetValue(key, out last)
                    && (now - last) < TimeSpan.FromSeconds(2.5))
                    return true;
                return false;
            }
        }

        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr h, int msg, IntPtr w, IntPtr l);

        [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumeratorCo { }

        [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDeviceEnumerator
        {
            int EnumAudioEndpoints();   // not used, keeps the vtable order
            [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
        }

        [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IMMDevice
        {
            [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        }

        [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionManager2
        {
            int GetAudioSessionControl();   // IAudioSessionManager, not used
            int GetSimpleAudioVolume();     // IAudioSessionManager, not used
            [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e);
        }

        [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionEnumerator
        {
            [PreserveSig] int GetCount(out int count);
            [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
        }

        [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioSessionControl2
        {
            [PreserveSig] int GetState(out int state);   // IAudioSessionControl starts here
            int GetDisplayName(); int SetDisplayName(); int GetIconPath(); int SetIconPath();
            int GetGroupingParam(); int SetGroupingParam(); int RegisterAudioSessionNotification(); int UnregisterAudioSessionNotification();
            int GetSessionIdentifier(); int GetSessionInstanceIdentifier();   // IAudioSessionControl2 starts here
            [PreserveSig] int GetProcessId(out uint pid);
        }

        [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IAudioMeterInformation
        {
            [PreserveSig] int GetPeakValue(out float peak);
        }

        public override FrameworkElement CreateView()
        {
            // ---- Nửa trái: Music ----
            artFallback = UI.Icon("", 38, UI.Muted);
            artFallback.HorizontalAlignment = HorizontalAlignment.Center;
            artFallback.VerticalAlignment = VerticalAlignment.Center;

            vizBrush = UI.Primary;
            vizBars = new Border[VizBars];
            var barRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 5), IsHitTestVisible = false };
            for (int i = 0; i < VizBars; i++)
            {
                var bar = new Border
                {
                    Width = 4, Height = 3, CornerRadius = new CornerRadius(2), Background = vizBrush,
                    VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(2, 0, 2, 0), Opacity = 0.5, IsHitTestVisible = false
                };
                vizBars[i] = bar;
                barRow.Children.Add(bar);
            }
            vizAccentLine = new Border { Height = 2, VerticalAlignment = VerticalAlignment.Top, Background = vizBrush, Opacity = 0.9, CornerRadius = new CornerRadius(1), IsHitTestVisible = false };
            var stripBg = (SolidColorBrush)UI.Bg;
            var stripBrush = new SolidColorBrush(Color.FromArgb(210, stripBg.Color.R, stripBg.Color.G, stripBg.Color.B));
            stripBrush.Freeze();
            var stripLayer = new Grid { IsHitTestVisible = false };
            stripLayer.Children.Add(vizAccentLine);
            stripLayer.Children.Add(barRow);
            vizStrip = new Border
            {
                Height = 28, VerticalAlignment = VerticalAlignment.Bottom, Background = stripBrush,
                CornerRadius = new CornerRadius(0, 0, 12, 12), IsHitTestVisible = false, Visibility = Visibility.Collapsed, Child = stripLayer
            };
            var artLayer = new Grid { IsHitTestVisible = false };
            artLayer.Children.Add(artFallback);
            artLayer.Children.Add(vizStrip);

            artBox = new Border
            {
                Width = 156,
                Height = 156,
                CornerRadius = new CornerRadius(12),
                Background = UI.Card2,
                HorizontalAlignment = HorizontalAlignment.Left,
                Child = artLayer
            };

            vizPhase = 0;
            if (!vizHooked)
            {
                vizHooked = true;
                // CompositionTarget.Rendering ~60fps thay cho DispatcherTimer 50ms (20fps) de khong giut
                CompositionTarget.Rendering += delegate(object vs, EventArgs ve) { OnVizFrame(ve as RenderingEventArgs); };
            }

            tTitle = UI.T("", 16, null, true);
            tTitle.TextWrapping = TextWrapping.NoWrap;
            tTitle.TextTrimming = TextTrimming.CharacterEllipsis;
            tTitle.MaxHeight = 24;
            tTitle.Margin = new Thickness(0, 6, 0, 0);
            tTitle.HorizontalAlignment = HorizontalAlignment.Stretch;
            tTitle.TextAlignment = TextAlignment.Left;

            tArtist = UI.T("", 12, UI.Muted);
            tArtist.TextTrimming = TextTrimming.CharacterEllipsis;
            tArtist.Margin = new Thickness(0, 1, 0, 0);
            tArtist.HorizontalAlignment = HorizontalAlignment.Stretch;
            tArtist.TextAlignment = TextAlignment.Left;

            tApp = UI.T("", 11, UI.Muted);
            tApp.TextTrimming = TextTrimming.CharacterEllipsis;
            tApp.HorizontalAlignment = HorizontalAlignment.Stretch;
            tApp.TextAlignment = TextAlignment.Left;

            playIcon = UI.Icon("\uE768", 16, UI.OnPrimary);
            var play = new Button { Content = playIcon, Background = UI.Primary, Width = 52, Height = 32, Margin = new Thickness(12, 0, 12, 0), ToolTip = "Phát / dừng" };
            play.Click += delegate { Cmd(0); };
            var prev = UI.IconBtn("\uE892", "Bài trước", delegate { Cmd(-1); });
            var next = UI.IconBtn("\uE893", "Bài sau", delegate { Cmd(1); });
            prev.MinWidth = next.MinWidth = 40;
            prev.MinHeight = next.MinHeight = 32;
            prev.VerticalAlignment = next.VerticalAlignment = play.VerticalAlignment = VerticalAlignment.Center;

            var controls = UI.Row(prev, play, next);
            controls.Margin = new Thickness(0, 6, 0, 0);
            controls.HorizontalAlignment = HorizontalAlignment.Center;

            body = UI.Col(artBox, tTitle, tArtist, tApp, controls);
            body.HorizontalAlignment = HorizontalAlignment.Stretch;
            body.VerticalAlignment = VerticalAlignment.Center;

            tEmpty = UI.T("", 13, UI.Muted);
            tEmpty.TextWrapping = TextWrapping.Wrap;
            tEmpty.TextAlignment = TextAlignment.Center;
            tEmpty.HorizontalAlignment = HorizontalAlignment.Center;
            tEmpty.VerticalAlignment = VerticalAlignment.Center;

            var leftGrid = new Grid { Width = 156 };
            leftGrid.Children.Add(body);
            leftGrid.Children.Add(tEmpty);

            navPrev = UI.IconBtn("\uE76B", "Nội dung trước", delegate { Step(-1); });
            navNext = UI.IconBtn("\uE76C", "Nội dung sau", delegate { Step(1); });
            navPrev.MinWidth = navPrev.MinHeight = navNext.MinWidth = navNext.MinHeight = 32;
            navPrev.VerticalAlignment = navNext.VerticalAlignment = VerticalAlignment.Center;
            navPrev.Margin = new Thickness(0, 0, 4, 0);
            navNext.Margin = new Thickness(4, 0, 0, 0);

            var leftCard = UI.CardBox(UI.Cols("auto,*,auto", navPrev, leftGrid, navNext));
            leftCard.Margin = new Thickness(0, 0, 8, 0);

            // ---- Nửa phải: Lyric ----
            lyricStack = new StackPanel();
            lyricScroll = new ScrollViewer
            {
                Content = lyricStack,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };

            lyricStateText = UI.T("", 13, UI.Muted);
            lyricStateText.TextWrapping = TextWrapping.Wrap;
            lyricStateText.TextAlignment = TextAlignment.Center;
            lyricStateText.HorizontalAlignment = HorizontalAlignment.Center;
            lyricStateText.VerticalAlignment = VerticalAlignment.Center;

            var rightGrid = new Grid();
            rightGrid.Children.Add(lyricScroll);
            rightGrid.Children.Add(lyricStateText);

            var rightCard = UI.CardBox(rightGrid, "Lời bài hát");

            lyricDirty = true;
            paintedArt = null;
            Render();

            var split = UI.Cols("auto,*", leftCard, rightCard);
            split.Margin = new Thickness(0, 4, 0, 4);
            return split;
        }

        BitmapSource paintedArt;
        void Render()
        {
            if (body == null) return;
            bool multi = has && sessionCount > 1;
            navPrev.Visibility = navNext.Visibility = multi ? Visibility.Visible : Visibility.Hidden;
            body.Visibility = has ? Visibility.Visible : Visibility.Hidden;
            tEmpty.Visibility = has ? Visibility.Collapsed : Visibility.Visible;
            tEmpty.Text = supported ? "Chưa có gì đang phát. Mở nhạc ở Spotify, trình duyệt hay app bất kỳ." : "Cần Windows 10 (1809) trở lên để đọc nhạc đang phát.";
            UpdateCoverAccent();
            UpdateVisualizer();
            if (!has) { RenderLyric(); return; }
            string appText = multi ? app + "   ·   " + (sessionIdx + 1) + "/" + sessionCount : app;
            if (tTitle.Text != title) tTitle.Text = title;
            if (tArtist.Text != artist) tArtist.Text = artist;
            if (tApp.Text != appText) tApp.Text = appText;
            playIcon.Text = playing ? "\uE769" : "\uE768";
            if (!ReferenceEquals(paintedArt, art))
            {
                paintedArt = art;
                if (art != null) { artBox.Background = new ImageBrush(art) { Stretch = Stretch.UniformToFill }; artFallback.Visibility = Visibility.Collapsed; }
                else { artBox.Background = UI.Card2; artFallback.Visibility = Visibility.Visible; }
            }
            RenderLyric();
        }

        // ---- Visualizer strip + album accent -------------------------------------------------

        void EnsureVizTimer(bool on)
        {
            vizFrameOn = on;
            if (!on) vizLastTime = TimeSpan.Zero;
        }

        void StopVisualizer()
        {
            EnsureVizTimer(false);
            StopVizMeter();
        }

        void UpdateVisualizer()
        {
            if (vizStrip == null) return;
            if (!viewActive)
            {
                EnsureVizTimer(false);
                StopVizMeter();
                return;
            }
            if (!has)
            {
                EnsureVizTimer(false);
                StopVizMeter();
                vizStrip.Visibility = Visibility.Collapsed;
                return;
            }
            vizStrip.Visibility = Visibility.Visible;
            if (!playing)
            {
                EnsureVizTimer(false);
                StopVizMeter();
                SetVizResting();
                return;
            }
            if (!SystemParameters.ClientAreaAnimation)
            {
                EnsureVizTimer(false);
                StopVizMeter();
                SetVizStatic();
                return;
            }
            EnsureVizTimer(true);
            string[] procs = vizMeterProcs;
            if (procs != null && procs.Length > 0) StartVizMeter(); else StopVizMeter();
        }

        void SetVizResting()
        {
            if (vizBars == null) return;
            for (int i = 0; i < vizBars.Length; i++)
            {
                vizLevels[i] = 0;
                vizBars[i].Height = 3;
                vizBars[i].Opacity = 0.5;
            }
        }

        void SetVizStatic()
        {
            if (vizBars == null) return;
            for (int i = 0; i < vizBars.Length; i++)
            {
                double t = 0.5 + 0.5 * Math.Sin(i * 0.9 + 0.6);
                vizLevels[i] = 0.2 + 0.35 * t;
                vizBars[i].Height = 3 + Math.Round(vizLevels[i] * 14);
                vizBars[i].Opacity = 1;
            }
        }

        void OnVizFrame(RenderingEventArgs e)
        {
            if (e == null || !vizFrameOn) return;
            if (vizBars == null) return;
            double dt = 0.016;
            if (vizLastTime != TimeSpan.Zero)
            {
                dt = (e.RenderingTime - vizLastTime).TotalSeconds;
                if (dt < 0) dt = 0; else if (dt > 0.1) dt = 0.1;
                if (dt <= 0) return;
            }
            vizLastTime = e.RenderingTime;
            if (!viewActive || !has || !playing || !SystemParameters.ClientAreaAnimation)
            {
                UpdateVisualizer();
                return;
            }
            vizPhase += 2.8 * dt;   // nhu cu: 0.14 rad moi 50ms
            float peak = vizPeak;
            bool hasMeter = peak > 0.004f;
            double energy = hasMeter ? Math.Min(1.0, Math.Sqrt(peak) * 1.15) : 0.0;
            // he so lam muoi theo thoi gian that de chuyen dong lien mach o bat ky fps nao
            double rise = 1 - Math.Pow(0.45, dt * 20.0);
            double fall = 1 - Math.Pow(0.75, dt * 20.0);
            for (int i = 0; i < vizBars.Length; i++)
            {
                double target;
                if (energy > 0.02)
                {
                    double wobble = 0.5 + 0.5 * Math.Sin(vizPhase * 1.7 + i * 0.85);
                    target = Math.Min(1.0, energy * (0.55 + 0.45 * wobble));
                }
                else
                {
                    // Decorative fallback wave when there is no usable meter (or silence): keeps motion while playing.
                    double a = 0.5 + 0.5 * Math.Sin(vizPhase + i * 0.55);
                    double b = 0.5 + 0.5 * Math.Sin(vizPhase * 0.63 + i * 1.7);
                    target = 0.22 + 0.2 * a + 0.1 * b;
                }
                double cur = vizLevels[i];
                cur += (target - cur) * (target > cur ? rise : fall);
                if (cur < 0) cur = 0; else if (cur > 1) cur = 1;
                vizLevels[i] = cur;
                vizBars[i].Height = 3 + Math.Round(cur * 14);
                if (vizBars[i].Opacity < 1) vizBars[i].Opacity = 1;
            }
        }

        void SetVizAccent(Color color, bool hasColor)
        {
            SolidColorBrush brush = UI.Primary;
            if (hasColor)
            {
                var b = new SolidColorBrush(color);
                b.Freeze();
                brush = b;
            }
            vizBrush = brush;
            if (vizBars != null)
                for (int i = 0; i < vizBars.Length; i++) vizBars[i].Background = brush;
            if (vizAccentLine != null) vizAccentLine.Background = brush;
        }

        void UpdateCoverAccent()
        {
            if (vizBars == null) return;
            string key = has ? (currentCacheKey ?? "") : "";
            BitmapSource img = has ? art : null;
            if (img == null)
            {
                if (accentArt != null || accentKey != null)
                {
                    accentArt = null;
                    accentKey = null;
                    Interlocked.Increment(ref accentSeq);
                    SetVizAccent(default(Color), false);
                }
                return;
            }
            if (ReferenceEquals(accentArt, img) && accentKey == key) return;   // unchanged art: keep current accent
            accentArt = img;
            accentKey = key;
            int seq = Interlocked.Increment(ref accentSeq);
            Cover cached;
            if (covers.TryGetValue(key, out cached) && cached != null && cached.AccentKnown)
            {
                SetVizAccent(cached.Accent, cached.HasAccent);
                return;
            }
            SetVizAccent(default(Color), false);
            BitmapSource src = img;
            Task.Run(delegate
            {
                bool ok = false;
                Color col = default(Color);
                try { ok = ExtractAccent(src, out col); }
                catch (Exception) { ok = false; }
                if (Application.Current == null) return;
                Application.Current.Dispatcher.BeginInvoke(new Action(delegate
                {
                    Cover c;
                    if (covers.TryGetValue(key, out c) && c != null && ReferenceEquals(c.Image, src))
                    {
                        c.AccentKnown = true; c.HasAccent = ok; c.Accent = col;
                    }
                    if (seq != accentSeq || key != accentKey || !ReferenceEquals(src, accentArt)) return;
                    SetVizAccent(col, ok);
                }));
            });
        }

        // Picks the dominant vivid hue from a small sample of the cover and pushes it into a readable range for the dark strip.
        static bool ExtractAccent(BitmapSource image, out Color accent)
        {
            accent = default(Color);
            if (image == null) return false;
            int w = image.PixelWidth, h = image.PixelHeight;
            if (w <= 0 || h <= 0) return false;
            BitmapSource src = image;
            if (src.Format != PixelFormats.Bgra32 && src.Format != PixelFormats.Pbgra32)
            {
                var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
                conv.Freeze();
                src = conv;
            }
            int stride = w * 4;
            byte[] px = new byte[stride * h];
            try { src.CopyPixels(px, stride, 0); }
            catch (Exception) { return false; }
            double[] wsum = new double[24];
            double[] rs = new double[24], gs = new double[24], bs = new double[24];
            int stepX = Math.Max(1, w / 32), stepY = Math.Max(1, h / 32);
            for (int y = 0; y < h; y += stepY)
            {
                int row = y * stride;
                for (int x = 0; x < w; x += stepX)
                {
                    int i = row + x * 4;
                    if (px[i + 3] < 48) continue;
                    int b = px[i], g = px[i + 1], r = px[i + 2];
                    int mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
                    if (mx < 40) continue;
                    double sat = (mx - mn) / (double)mx;
                    double val = mx / 255.0;
                    if (sat < 0.2 || val < 0.16) continue;   // ignore greys, near-white and near-black
                    double d = mx - mn;
                    double hue;
                    if (mx == r) hue = ((g - b) / d) % 6.0;
                    else if (mx == g) hue = (b - r) / d + 2.0;
                    else hue = (r - g) / d + 4.0;
                    hue *= 60.0;
                    if (hue < 0) hue += 360.0;
                    int bin = (int)(hue / 15.0);
                    if (bin < 0) bin = 0; else if (bin > 23) bin = 23;
                    double weight = sat * sat * (0.3 + val);
                    wsum[bin] += weight;
                    rs[bin] += r * weight; gs[bin] += g * weight; bs[bin] += b * weight;
                }
            }
            int best = -1;
            for (int i = 0; i < 24; i++) if (best < 0 || wsum[i] > wsum[best]) best = i;
            if (best < 0 || wsum[best] <= 0) return false;
            double r0 = rs[best] / wsum[best], g0 = gs[best] / wsum[best], b0 = bs[best] / wsum[best];
            double max0 = Math.Max(r0, Math.Max(g0, b0)), min0 = Math.Min(r0, Math.Min(g0, b0));
            double v0 = max0 / 255.0;
            double s0 = max0 > 0 ? (max0 - min0) / max0 : 0.0;
            double h0 = 0.0, dd = max0 - min0;
            if (dd > 0.0001)
            {
                if (max0 == r0) h0 = ((g0 - b0) / dd) % 6.0;
                else if (max0 == g0) h0 = (b0 - r0) / dd + 2.0;
                else h0 = (r0 - g0) / dd + 4.0;
                h0 *= 60.0;
                if (h0 < 0) h0 += 360.0;
            }
            if (s0 < 0.62) s0 = 0.62;
            if (v0 < 0.78) v0 = 0.78; else if (v0 > 0.96) v0 = 0.96;
            double c = v0 * s0;
            double hp = h0 / 60.0;
            double xx = c * (1 - Math.Abs(hp % 2.0 - 1));
            double m = v0 - c;
            double r1 = 0, g1 = 0, b1 = 0;
            if (hp < 1) { r1 = c; g1 = xx; }
            else if (hp < 2) { r1 = xx; g1 = c; }
            else if (hp < 3) { g1 = c; b1 = xx; }
            else if (hp < 4) { g1 = xx; b1 = c; }
            else if (hp < 5) { r1 = xx; b1 = c; }
            else { r1 = c; b1 = xx; }
            accent = Color.FromRgb((byte)Math.Round((r1 + m) * 255.0), (byte)Math.Round((g1 + m) * 255.0), (byte)Math.Round((b1 + m) * 255.0));
            return true;
        }

        // ---- WASAPI peak for the selected source process (worker thread, ~20 Hz, only while animating) ----

        static Thread vizMeterThread;
        static volatile int vizMeterGen, vizMeterSig;
        static volatile float vizPeak;
        static volatile string[] vizMeterProcs = new string[0];

        static string[] MeterProcsFor(Source src)
        {
            if (src == null) return new string[0];
            if (src.IsExt) return new string[] { "msedge", "chrome" };   // extension tabs play inside a browser process
            string p = ProcName(src.Proc);
            if (p.Length == 0) return new string[0];
            return new string[] { p };
        }

        static void SetVizMeterProcs(string[] procs)
        {
            if (procs == null) procs = new string[0];
            string[] old = vizMeterProcs;
            bool same = old != null && old.Length == procs.Length;
            if (same)
                for (int i = 0; i < procs.Length; i++)
                    if (!string.Equals(old[i], procs[i], StringComparison.Ordinal)) { same = false; break; }
            if (same) return;
            vizMeterProcs = procs;
            vizMeterSig++;
        }

        static void StartVizMeter()
        {
            if (vizMeterThread != null && vizMeterThread.IsAlive) return;
            int gen = ++vizMeterGen;
            var t = new Thread(delegate() { VizMeterLoop(gen); });
            t.IsBackground = true;
            t.Name = "SillMusicMeter";
            vizMeterThread = t;
            t.Start();
        }

        static void StopVizMeter()
        {
            vizMeterGen++;
            vizMeterThread = null;
            vizPeak = 0f;
        }

        static void VizMeterLoop(int gen)
        {
            var sessions = new List<object>();
            int resolvedSig = -1;
            DateTime resolvedAt = DateTime.MinValue;
            bool unanswered = false;
            try
            {
                while (gen == vizMeterGen)
                {
                    try
                    {
                        int sig = vizMeterSig;
                        double age = (DateTime.UtcNow - resolvedAt).TotalMilliseconds;
                        bool due = age >= 1500;
                        // Dead sessions are re-resolved sooner, but never every tick.
                        bool dead = sessions.Count > 0 && age >= 400 && unanswered;
                        if (sig != resolvedSig || due || dead)
                        {
                            ReleaseMeterSessions(sessions);
                            resolvedSig = sig;
                            resolvedAt = DateTime.UtcNow;
                            ResolveMeterSessions(vizMeterProcs, sessions);
                            unanswered = false;
                        }
                        float peak = 0f;
                        bool anyOk = false;
                        for (int i = 0; i < sessions.Count; i++)
                        {
                            try
                            {
                                var meter = sessions[i] as IAudioMeterInformation;
                                float p;
                                if (meter != null && meter.GetPeakValue(out p) >= 0)
                                {
                                    anyOk = true;
                                    if (p > peak) peak = p;
                                }
                            }
                            catch (Exception) { }
                        }
                        if (sessions.Count > 0 && !anyOk) unanswered = true;
                        if (peak < 0f) peak = 0f; else if (peak > 1f) peak = 1f;
                        if (gen == vizMeterGen) vizPeak = peak;
                    }
                    catch (Exception) { }
                    for (int s = 0; s < 5 && gen == vizMeterGen; s++) Thread.Sleep(10);
                }
            }
            finally { ReleaseMeterSessions(sessions); }
        }

        static void ResolveMeterSessions(string[] procs, List<object> sessions)
        {
            if (procs == null || procs.Length == 0) return;
            IMMDeviceEnumerator en = null; IMMDevice dev = null; IAudioSessionManager2 mgr = null; IAudioSessionEnumerator list = null;
            try
            {
                en = (IMMDeviceEnumerator)new MMDeviceEnumeratorCo();
                if (en.GetDefaultAudioEndpoint(0, 1, out dev) != 0) return;   // eRender, eMultimedia
                var iid = typeof(IAudioSessionManager2).GUID; object o;
                if (dev.Activate(ref iid, 23, IntPtr.Zero, out o) != 0) return;   // CLSCTX_ALL
                mgr = (IAudioSessionManager2)o;
                if (mgr.GetSessionEnumerator(out list) != 0) return;
                int n; list.GetCount(out n);
                for (int i = 0; i < n; i++)
                {
                    IAudioSessionControl2 s;
                    if (list.GetSession(i, out s) != 0 || s == null) continue;
                    bool keep = false;
                    try
                    {
                        int state; uint pid;
                        if (s.GetState(out state) < 0 || state != 1 || s.GetProcessId(out pid) < 0 || pid == 0) continue;
                        string procName = PidProcName((int)pid);
                        if (procName.Length == 0 || Array.IndexOf(procs, procName) < 0) continue;
                        if ((s as IAudioMeterInformation) == null) continue;
                        sessions.Add(s);   // keep this RCW for GetPeakValue; released in ReleaseMeterSessions
                        keep = true;
                    }
                    catch (Exception) { }
                    finally { if (!keep) Marshal.ReleaseComObject(s); }
                }
            }
            catch (Exception) { }
            finally
            {
                if (list != null) Marshal.ReleaseComObject(list);
                if (mgr != null) Marshal.ReleaseComObject(mgr);
                if (dev != null) Marshal.ReleaseComObject(dev);
                if (en != null) Marshal.ReleaseComObject(en);
            }
        }

        static void ReleaseMeterSessions(List<object> sessions)
        {
            for (int i = 0; i < sessions.Count; i++)
            {
                try { Marshal.ReleaseComObject(sessions[i]); }
                catch (Exception) { }
            }
            sessions.Clear();
        }

        static string PidProcName(int pid)
        {
            lock (audioStateLock)
            {
                string cached;
                if (pidNameCache.TryGetValue(pid, out cached)) return cached ?? "";
            }
            string name;
            try
            {
                using (var p = Process.GetProcessById(pid)) name = ProcName(p.ProcessName);
            }
            catch (Exception) { return ""; }
            if (name.Length > 0)
            {
                lock (audioStateLock) { pidNameCache[pid] = name; }
            }
            return name;
        }


        static void ResetLyricsForTrack(string trackKey, LyricState state)
        {
            if (lyricTrackKey == trackKey && lyricState == state) return;
            lyricTrackKey = trackKey;
            lyricState = state;
            lyricPlain = "";
            lyricMsg = "";
            lyricLines = new List<LyricLine>();
            activeLyricIdx = -1;
            lyricDirty = true;
        }

        public static void SetLyricLoading(string trackKey)
        {
            UpdateLyricState(trackKey, LyricState.Loading, "", null, "");
        }

        public static void SetLyricEmpty(string trackKey, string message)
        {
            UpdateLyricState(trackKey, LyricState.Empty, "", null, message ?? "");
        }

        public static void SetLyricError(string trackKey, string message)
        {
            UpdateLyricState(trackKey, LyricState.Error, "", null, message ?? "");
        }

        public static void SetPlainLyrics(string trackKey, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) { SetLyricEmpty(trackKey, null); return; }
            UpdateLyricState(trackKey, LyricState.Plain, text.Trim(), null, "");
        }

        public static void SetTimedLyrics(string trackKey, List<LyricLine> lines)
        {
            if (lines == null || lines.Count == 0) { SetLyricEmpty(trackKey, null); return; }
            UpdateLyricState(trackKey, LyricState.Timed, "", lines, "");
        }

        static void UpdateLyricState(string trackKey, LyricState state, string plain, List<LyricLine> lines, string message)
        {
            if (Application.Current == null) return;
            Application.Current.Dispatcher.BeginInvoke(new Action(delegate
            {
                if (trackKey != currentCacheKey) return;   // bỏ qua response trễ của bài cũ
                lyricTrackKey = trackKey;
                lyricState = state;
                lyricPlain = plain ?? "";
                lyricMsg = message ?? "";
                lyricLines = lines ?? new List<LyricLine>();
                activeLyricIdx = -1;
                lyricDirty = true;
                if (viewActive && self != null) self.RenderLyric();
            }));
        }

        public static void SetLyricPosition(double positionMs)
        {
            if (lyricState != LyricState.Timed || lyricLines.Count == 0 || self == null || !viewActive) return;
            int idx = -1;
            for (int i = 0; i < lyricLines.Count; i++)
            {
                var ln = lyricLines[i];
                if (ln.EndMs > ln.StartMs)
                {
                    if (positionMs >= ln.StartMs && positionMs < ln.EndMs)
                    {
                        idx = i;
                        break;
                    }
                }
                if (positionMs >= ln.StartMs) idx = i;
            }
            if (idx == activeLyricIdx) return;
            self.HighlightLyric(idx);
        }

        void UpdateExtLyrics(Source src)
        {
            if (!viewActive || !has || src == null || string.IsNullOrEmpty(currentCacheKey)) return;
            bool isExt = src.IsExt && !string.IsNullOrEmpty(src.ExtTabId);
            if (isExt && CleanTitleText(src.Title) != title) return;
            if (title.Length == 0) return;

            string shownLyricKey = src.Key + "|" + currentCacheKey;
            if (!isExt && src.Smtc != null && app.IndexOf("spotify", StringComparison.OrdinalIgnoreCase) >= 0)
                BrowserBridge.QueueSpotifyColorLyrics(title, artist, Rt.Duration(src.Smtc));
            BridgeLyrics lyr = isExt
                ? BrowserBridge.GetLyrics(src.ExtTabId, src.Title, src.Artist, src.ExtApp)
                : BrowserBridge.GetLyrics("", title, artist, app);
            if (!isExt && (lyr == null || !lyr.HasLyrics || !lyr.Synced || lyr.Lines == null || lyr.Lines.Count == 0))
                BrowserBridge.QueueSmtcLyrics(shownLyricKey, title, artist, app);
            if (lyr == null || !lyr.HasLyrics)
            {
                if (lastLyricKeyShown != shownLyricKey || lastLyricVersionShown >= 0)
                {
                    lastLyricKeyShown = shownLyricKey;
                    lastLyricVersionShown = -1;
                    lastLyricPosSent = -1;
                    SetLyricEmpty(currentCacheKey, null);
                }
                return;
            }

            if (lyr.Version != lastLyricVersionShown || lastLyricKeyShown != shownLyricKey)
            {
                lastLyricKeyShown = shownLyricKey;
                lastLyricVersionShown = lyr.Version;
                lastLyricPosSent = -1;

                if (lyr.Synced && lyr.Lines != null && lyr.Lines.Count > 0)
                {
                    var lines = new List<LyricLine>(lyr.Lines.Count);
                    for (int i = 0; i < lyr.Lines.Count; i++)
                    {
                        BridgeLyricLine bl = lyr.Lines[i];
                        if (bl == null) continue;
                        lines.Add(new LyricLine
                        {
                            StartMs = (int)Math.Max(0, bl.TimeMs),
                            EndMs = 0,
                            Text = bl.Text ?? ""
                        });
                    }
                    for (int i = 0; i + 1 < lines.Count; i++)
                    {
                        if (lines[i + 1].StartMs > lines[i].StartMs)
                            lines[i].EndMs = lines[i + 1].StartMs;
                    }
                    SetTimedLyrics(currentCacheKey, lines);
                    return;
                }
                else if (!string.IsNullOrWhiteSpace(lyr.Plain))
                {
                    SetPlainLyrics(currentCacheKey, lyr.Plain);
                }
                else
                {
                    SetLyricEmpty(currentCacheKey, null);
                }
            }

            if (lyr.Synced)
            {
                if (!isExt)
                {
                    // App desktop (SMTC vd Spotify.exe): lay vi tri phat truc tiep tu timeline cua app
                    if (lyricState != LyricState.Timed || lyricDirty || lyricViews.Count == 0) return;
                    if (!src.Playing) return;
                    double posMs = Rt.Position(src.Smtc);
                    if (posMs < 0) return;
                    int posInt = (int)posMs;
                    if (Math.Abs(posInt - lastLyricPosSent) >= 50)
                    {
                        lastLyricPosSent = posInt;
                        SetLyricPosition(posMs);
                    }
                    return;
                }
                if (lyricState != LyricState.Timed || lyricDirty || lyricViews.Count == 0) return;
                BridgeTab tab = BrowserBridge.GetTab(src.ExtTabId);
                if (tab != null)
                {
                    double posMs = tab.PositionMs;
                    if (tab.Playing)
                    {
                        double dt = (DateTime.UtcNow - tab.UpdatedUtc).TotalMilliseconds;
                        if (dt > 0 && dt < 3000) posMs += dt;
                        // Tinh chỉnh Spotify Web (không bắt color-lyrics): bù nhỏ để đối với latency Bluetooth/timestamp gốc
                        if (src.ExtApp == "Spotify Web") posMs += 0; // thử 150 hoặc 200 nếu vẫn hơi chậm
                    }
                    int posInt = (int)posMs;
                    if (Math.Abs(posInt - lastLyricPosSent) >= 50)
                    {
                        lastLyricPosSent = posInt;
                        SetLyricPosition(posMs);
                    }
                }
            }
            else if (lyr.ActiveIndex >= 0)
            {
                if (lyricState == LyricState.Plain && activeLyricIdx != lyr.ActiveIndex)
                    HighlightLyric(lyr.ActiveIndex);
            }
        }

        void RenderLyric()
        {
            if (lyricStack == null || lyricStateText == null || lyricScroll == null) return;
            if (!lyricDirty) return;
            lyricDirty = false;

            lyricStack.Children.Clear();
            lyricViews.Clear();
            activeLyricIdx = -1;
            lastLyricPosSent = -1;
            lyricScroll.ScrollToTop();

            if (lyricState == LyricState.Timed || lyricState == LyricState.Plain)
            {
                lyricStateText.Visibility = Visibility.Collapsed;
                lyricScroll.Visibility = Visibility.Visible;

                if (lyricState == LyricState.Plain)
                {
                    string[] parts = (lyricPlain ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
                    for (int i = 0; i < parts.Length; i++)
                    {
                        var tb = UI.T(parts[i], 13, UI.Text);
                        tb.TextWrapping = TextWrapping.Wrap;
                        tb.LineHeight = 20;
                        lyricViews.Add(tb);
                        lyricStack.Children.Add(tb);
                    }
                    return;
                }

                for (int i = 0; i < lyricLines.Count; i++)
                {
                    var tb = UI.T(lyricLines[i].Text ?? "", 13, UI.Muted);
                    tb.TextWrapping = TextWrapping.Wrap;
                    tb.Margin = new Thickness(0, 0, 0, 8);
                    lyricViews.Add(tb);
                    lyricStack.Children.Add(tb);
                }
                return;
            }

            lyricScroll.Visibility = Visibility.Collapsed;
            lyricStateText.Visibility = Visibility.Visible;
            if (lyricState == LyricState.Idle)
            {
                lyricStateText.Foreground = UI.Muted;
                lyricStateText.Text = "Chưa có bài đang phát.";
            }
            else if (lyricState == LyricState.Loading)
            {
                lyricStateText.Foreground = UI.Muted;
                lyricStateText.Text = "Đang tìm lời bài hát...";
            }
            else if (lyricState == LyricState.Error)
            {
                lyricStateText.Foreground = UI.Danger;
                lyricStateText.Text = lyricMsg.Length > 0 ? lyricMsg : "Không tải được lời bài hát.";
            }
            else
            {
                lyricStateText.Foreground = UI.Muted;
                lyricStateText.Text = lyricMsg.Length > 0 ? lyricMsg : "Chưa có lời cho bài này.";
            }
        }

        void HighlightLyric(int idx)
        {
            if (activeLyricIdx >= 0 && activeLyricIdx < lyricViews.Count)
            {
                var oldTb = lyricViews[activeLyricIdx];
                oldTb.Foreground = UI.Muted;
                oldTb.FontWeight = FontWeights.Normal;
                oldTb.FontSize = 13;
            }

            activeLyricIdx = idx;
            if (idx < 0 || idx >= lyricViews.Count) return;

            var cur = lyricViews[idx];
            cur.Foreground = UI.Primary;
            cur.FontWeight = FontWeights.SemiBold;
            cur.FontSize = 14;

            if (lyricScroll == null || lyricScroll.ViewportHeight <= 0) return;
            try
            {
                var pt = cur.TranslatePoint(new Point(0, 0), lyricStack);
                double target = pt.Y - (lyricScroll.ViewportHeight - cur.ActualHeight) / 2.0;
                if (target < 0) target = 0;
                lyricScroll.ScrollToVerticalOffset(target);
            }
            catch (Exception) { }
        }

        public override FrameworkElement HomeTile()
        {
            if (!has) return UI.T("Chưa phát gì", 13, UI.Muted);
            return UI.Col(UI.T(title, 14, null, true), UI.T(artist, 12, UI.Muted), UI.T(playing ? "Đang phát" : "Tạm dừng", 12, UI.Primary));
        }

        // All WinRT access lives here so the rest of the class loads on systems without these types.
        static class Rt
        {
            static GlobalSystemMediaTransportControlsSessionManager mgr;
            static bool asking;

            static void Then<T>(IAsyncOperation<T> op, Action<T> ok)
            {
                op.Completed = delegate(IAsyncOperation<T> o, AsyncStatus st)
                {
                    // runs on a thread-pool thread: an escaped exception would kill the process
                    try { if (st == AsyncStatus.Completed) ok(o.GetResults()); } catch (Exception e) { Store.Log(e); }
                };
            }

            static Action onChange;
            static readonly List<object> watched = new List<object>();
            static readonly HashSet<long> watchedPtrs = new HashSet<long>();

            // Subscribes to Windows media events. onChange runs on a WinRT thread whenever something changes.
            public static void Init(Action changed)
            {
                onChange = changed;
                Ask();
            }

            static void Ask()
            {
                if (asking) return;
                asking = true;
                Then(GlobalSystemMediaTransportControlsSessionManager.RequestAsync(), delegate(GlobalSystemMediaTransportControlsSessionManager m)
                {
                    mgr = m;
                    Sub(mgr, "SessionsChanged", new TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, SessionsChangedEventArgs>(delegate { WatchAll(); Changed(); }));
                    Sub(mgr, "CurrentSessionChanged", new TypedEventHandler<GlobalSystemMediaTransportControlsSessionManager, CurrentSessionChangedEventArgs>(delegate { Changed(); }));
                    WatchAll();
                    Changed();
                });
            }

            static void Changed() { if (onChange != null) onChange(); }

            // Subscribe to a WinRT event. csc (C# 5) cannot call add_X directly, so go through reflection.
            static void Sub(object target, string evt, object handler)
            {
                target.GetType().GetMethod("add_" + evt).Invoke(target, new object[] { handler });
            }

            // Per app session: track changes and play/pause changes come as events, no polling needed.
            static void WatchAll()
            {
                var list = mgr.GetSessions();
                for (int i = 0; i < list.Count; i++) WatchOne(list[i]);
            }

            static void WatchOne(GlobalSystemMediaTransportControlsSession s)
            {
                IntPtr unk = Marshal.GetIUnknownForObject(s);
                long ptr = unk.ToInt64();
                Marshal.Release(unk);
                lock (watched)
                {
                    if (!watchedPtrs.Add(ptr)) return;
                    watched.Add(s);
                }
                Sub(s, "MediaPropertiesChanged", new TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs>(delegate { Changed(); }));
                Sub(s, "PlaybackInfoChanged", new TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs>(delegate { Changed(); }));
            }

            // Every open media session (apps; a browser has one for all its tabs).
            public static List<SmtcItem> List()
            {
                var result = new List<SmtcItem>();
                if (mgr == null) { Ask(); return result; }
                var all = mgr.GetSessions();
                for (int i = 0; i < all.Count; i++)
                {
                    try
                    {
                        var s = all[i];
                        var st = s.GetPlaybackInfo().PlaybackStatus;
                        if (st == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed) continue;
                        result.Add(new SmtcItem { Ref = s, Id = s.SourceAppUserModelId, Playing = st == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing });
                    }
                    catch (Exception e) { Store.Log(e); }
                }
                return result;
            }

            public static void Read(object session, Action<string, string, string, bool, object> cb)
            {
                var s = (GlobalSystemMediaTransportControlsSession)session;
                bool play = false;
                try { play = s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; }
                catch (Exception e) { Store.Log(e); }
                string id = s.SourceAppUserModelId;
                Then(s.TryGetMediaPropertiesAsync(), delegate(GlobalSystemMediaTransportControlsSessionMediaProperties p)
                {
                    cb(p.Title ?? "", p.Artist ?? "", id, play, p.Thumbnail);
                });
            }

            // Music metadata and a cover (album art, or a video frame) for a local file.
            public static void FileInfo(string path, Action<string, string, object> cb)
            {
                Then(Windows.Storage.StorageFile.GetFileFromPathAsync(path), delegate(Windows.Storage.StorageFile f)
                {
                    Then(f.Properties.GetMusicPropertiesAsync(), delegate(Windows.Storage.FileProperties.MusicProperties m)
                    {
                        Then(f.GetThumbnailAsync(Windows.Storage.FileProperties.ThumbnailMode.MusicView, 300), delegate(Windows.Storage.FileProperties.StorageItemThumbnail th)
                        {
                            object cover = th != null && th.Type == Windows.Storage.FileProperties.ThumbnailType.Image
                                ? (object)RandomAccessStreamReference.CreateFromStream(th) : null;
                            cb(m.Title ?? "", m.Artist ?? "", cover);
                        });
                    });
                });
            }

            public static void Thumb(object reference, Action<byte[]> cb)
            {
                try
                {
                    var op = ((IRandomAccessStreamReference)reference).OpenReadAsync();
                    op.Completed = delegate(IAsyncOperation<IRandomAccessStreamWithContentType> o, AsyncStatus status)
                    {
                        if (status != AsyncStatus.Completed) { cb(null); return; }
                        IRandomAccessStreamWithContentType st = null;
                        try
                        {
                            st = o.GetResults();
                            if (st == null || st.Size == 0 || st.Size > 4 * 1024 * 1024)
                            {
                                if (st != null) st.Dispose();
                                cb(null);
                                return;
                            }
                            var rd = new DataReader(st);
                            uint size = (uint)st.Size;
                            var lop = rd.LoadAsync(size);
                            lop.Completed = delegate(IAsyncOperation<uint> lo, AsyncStatus lst)
                            {
                                byte[] b = null;
                                try
                                {
                                    if (lst == AsyncStatus.Completed)
                                    {
                                        uint n = lo.GetResults();
                                        b = new byte[n];
                                        rd.ReadBytes(b);
                                    }
                                }
                                catch (Exception e) { Store.Log(e); b = null; }
                                finally
                                {
                                    try { rd.Dispose(); }
                                    finally { st.Dispose(); }
                                }
                                cb(b);
                            };
                        }
                        catch (Exception e)
                        {
                            Store.Log(e);
                            if (st != null) st.Dispose();
                            cb(null);
                        }
                    };
                }
                catch (Exception e) { Store.Log(e); cb(null); }
            }

            // Vi tri phat hien tai (ms) cua mot session SMTC; -1 neu khong doc duoc.
            // Timeline SMTC (vd Spotify desktop) chi cap nhat Position theo tung cuc ~4-5s,
            // LastUpdatedTime la luc mau do duoc -> phai bu thoi gian troi qua tu do.
            public static double Position(object session)
            {
                try
                {
                    var s = session as GlobalSystemMediaTransportControlsSession;
                    if (s == null) return -1;
                    var tl = s.GetTimelineProperties();
                    double pos = tl.Position.TotalMilliseconds;
                    bool playing = false;
                    try
                    {
                        playing = s.GetPlaybackInfo().PlaybackStatus ==
                            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                    }
                    catch (Exception) { }
                    if (playing)
                    {
                        double dt = (DateTimeOffset.UtcNow - tl.LastUpdatedTime).TotalMilliseconds;
                        if (dt > 0)
                        {
                            pos += dt;
                            double end = tl.EndTime.TotalMilliseconds;
                            if (end > 0 && pos > end) pos = end;
                        }
                    }
                    return pos;
                }
                catch { return -1; }
            }

            // Thoi luong bai (ms) cua mot session SMTC; 0 neu khong doc duoc.
            public static double Duration(object session)
            {
                try
                {
                    var s = session as GlobalSystemMediaTransportControlsSession;
                    if (s == null) return 0;
                    var tl = s.GetTimelineProperties();
                    double d = (tl.EndTime - tl.StartTime).TotalMilliseconds;
                    if (d <= 0) d = tl.EndTime.TotalMilliseconds;
                    return d > 0 ? d : 0;
                }
                catch { return 0; }
            }

            public static void Cmd(object session, int c)
            {
                var s = (GlobalSystemMediaTransportControlsSession)session;
                if (s == null) return;
#pragma warning disable 4014   // fire and forget: the next poll shows the result
                if (c < 0) s.TrySkipPreviousAsync(); else if (c > 0) s.TrySkipNextAsync(); else s.TryTogglePlayPauseAsync();
            }
        }
    }
}
