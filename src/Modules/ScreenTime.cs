using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Sill
{
    // Screen time: samples the foreground app every 5 s (the only timer that runs while hidden).
    public class ScreenTimeTool : Module
    {
        public class Data
        {
            public Dictionary<string, Dictionary<string, int>> Days { get; set; }   // "yyyy-MM-dd" -> app -> seconds
            public int LimitMin { get; set; }                                       // 0 = no limit
            public string Warned { get; set; }                                      // day the limit flash was shown
            public Data() { Days = new Dictionary<string, Dictionary<string, int>>(); Warned = ""; }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct LASTINPUTINFO { public uint cbSize; public uint dwTime; }
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        const int Step = 5;
        Data data;
        DispatcherTimer timer;
        bool locked, dirty, shown;
        DateTime lastSave = DateTime.Now;
        uint cachePid; string cacheName;

        // view parts
        TextBlock tTotal, tApps, tLimit, tAvg;
        TextBox limitBox;
        Canvas chart;
        StackPanel list;

        public override string Title { get { return "Screen Time"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 130; } }
        public override string Keywords { get { return "thời gian dùng máy màn hình"; } }

        static string Key(DateTime d) { return d.ToString("yyyy-MM-dd"); }

        public override void Start()
        {
            data = Store.Load<Data>("screentime");
            if (data.Days == null) data.Days = new Dictionary<string, Dictionary<string, int>>();
            Prune();
            try
            {
                Microsoft.Win32.SystemEvents.SessionSwitch += delegate(object s, Microsoft.Win32.SessionSwitchEventArgs e)
                {
                    if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionLock || e.Reason == Microsoft.Win32.SessionSwitchReason.ConsoleDisconnect
                        || e.Reason == Microsoft.Win32.SessionSwitchReason.RemoteDisconnect) locked = true;
                    else if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock || e.Reason == Microsoft.Win32.SessionSwitchReason.ConsoleConnect
                        || e.Reason == Microsoft.Win32.SessionSwitchReason.RemoteConnect) locked = false;
                };
            }
            catch (Exception e) { Store.Log(e); }
            if (Application.Current != null) Application.Current.Exit += delegate { if (dirty) Save(); };
            timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(Step) };
            timer.Tick += delegate { Tick(); };
            timer.Start();
        }

        void Prune()
        {
            var cutoff = Key(DateTime.Today.AddDays(-29));
            var old = data.Days.Keys.Where(k => string.CompareOrdinal(k, cutoff) < 0).ToList();
            foreach (var k in old) data.Days.Remove(k);
            if (old.Count > 0) dirty = true;
        }

        void Save() { Store.Save("screentime", data); dirty = false; lastSave = DateTime.Now; }

        static uint IdleSeconds()
        {
            var li = new LASTINPUTINFO(); li.cbSize = (uint)Marshal.SizeOf(typeof(LASTINPUTINFO));
            if (!GetLastInputInfo(ref li)) return 0;
            return ((uint)Environment.TickCount - li.dwTime) / 1000;
        }

        string ForegroundApp()
        {
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero) return null;
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid == 0) return null;
            if (pid == cachePid && cacheName != null) return cacheName;
            string name = null;
            try { using (var p = Process.GetProcessById((int)pid)) name = p.ProcessName; }
            catch { return null; }
            if (string.IsNullOrEmpty(name) || name == "Idle" || name == "LockApp") return null;
            cachePid = pid; cacheName = name;
            return name;
        }

        Dictionary<string, int> Today(bool create)
        {
            Dictionary<string, int> d;
            var k = Key(DateTime.Today);
            if (!data.Days.TryGetValue(k, out d) && create) { d = new Dictionary<string, int>(); data.Days[k] = d; Prune(); }
            return d;
        }

        int Total(Dictionary<string, int> d) { return d == null ? 0 : d.Values.Sum(); }

        void Tick()
        {
            try
            {
                if (!locked && IdleSeconds() < 120)
                {
                    var app = ForegroundApp();
                    if (app != null)
                    {
                        var d = Today(true); int s;
                        d.TryGetValue(app, out s); d[app] = s + Step; dirty = true;
                    }
                }
                CheckLimit();
                if (dirty && (DateTime.Now - lastSave).TotalSeconds >= 60) Save();
                if (shown && App.Notch.IsOpen) Render();
            }
            catch (Exception e) { Store.Log(e); }
        }

        void CheckLimit()
        {
            if (data.LimitMin <= 0) return;
            var today = Key(DateTime.Today);
            if (data.Warned == today) return;
            if (Total(Today(false)) < data.LimitMin * 60) return;
            data.Warned = today; dirty = true;
            App.Notch.Flash("Đã quá giới hạn " + Fmt(data.LimitMin * 60) + " hôm nay, nghỉ chút nhé", 5, UI.Accent);
        }

        static string Fmt(int sec)
        {
            if (sec < 60) return sec <= 0 ? "0p" : "<1p";
            int h = sec / 3600, m = (sec % 3600) / 60;
            return h > 0 ? (h + "g " + m + "p") : (m + "p");
        }

        static string Pretty(string n)
        {
            return string.IsNullOrEmpty(n) ? n : char.ToUpperInvariant(n[0]) + n.Substring(1);
        }

        static string Dow(DateTime d)
        {
            return d.DayOfWeek == DayOfWeek.Sunday ? "CN" : "T" + ((int)d.DayOfWeek + 1);
        }

        public override FrameworkElement CreateView()
        {
            tTotal = UI.T("0p", 28, UI.Text, true);
            tApps = UI.T("", 12, UI.Muted);
            tLimit = UI.T("", 12, UI.Muted); tLimit.TextWrapping = TextWrapping.Wrap;
            limitBox = UI.Input("Phút/ngày"); limitBox.Width = 84;
            limitBox.Text = data.LimitMin > 0 ? data.LimitMin.ToString() : "";
            limitBox.KeyDown += delegate(object s, System.Windows.Input.KeyEventArgs e) { if (e.Key == System.Windows.Input.Key.Enter) SetLimit(); };
            var setBtn = UI.Btn("Đặt", SetLimit); setBtn.Margin = new Thickness(6, 0, 0, 0);
            var todayCard = UI.CardBox(UI.Col(
                tTotal, UI.Pad(tApps, 0, 2), UI.Pad(tLimit, 0, 8, 0, 8),
                UI.T("Giới hạn mỗi ngày", 11, UI.Muted),
                UI.Pad(UI.Row(limitBox, setBtn), 0, 4)), "Hôm nay");

            chart = new Canvas { Width = 218, Height = 170, ClipToBounds = true };
            tAvg = UI.T("", 11, UI.Muted);
            var chartCard = UI.CardBox(UI.Col(tAvg, chart), "7 ngày");

            list = new StackPanel();
            var listCard = UI.CardBox(UI.Scroll(list), "Theo ứng dụng");

            var g = UI.Cols("210,262,*", todayCard, chartCard, listCard);
            chartCard.Margin = new Thickness(8, 0, 8, 0);
            Render();
            return g;
        }

        void SetLimit()
        {
            int m; var s = (limitBox.Text ?? "").Trim();
            if (s == "" || s == "0") { data.LimitMin = 0; dirty = true; App.Notch.Flash("Đã tắt giới hạn", 2); Render(); return; }
            if (!int.TryParse(s, out m) || m < 1 || m > 1440) { App.Notch.Flash("Nhập số phút 1-1440", 2, UI.Danger); return; }
            data.LimitMin = m; data.Warned = ""; dirty = true;
            App.Notch.Flash("Giới hạn " + Fmt(m * 60) + "/ngày", 2, UI.Ok);
            CheckLimit(); Render();
        }

        public override void OnShow() { shown = true; Render(); }
        public override void OnHide() { shown = false; }

        void Render()
        {
            if (tTotal == null) return;
            var d = Today(false);
            int total = Total(d);
            tTotal.Text = Fmt(total);
            int n = d == null ? 0 : d.Count;
            tApps.Text = n == 0 ? "Chưa có ứng dụng nào" : n + " ứng dụng";
            if (data.LimitMin <= 0) { tLimit.Text = "Chưa đặt giới hạn"; tLimit.Foreground = UI.Muted; }
            else
            {
                int left = data.LimitMin * 60 - total;
                tLimit.Text = left > 0 ? "Còn " + Fmt(left) + " / " + Fmt(data.LimitMin * 60) : "Vượt " + Fmt(-left) + " so với " + Fmt(data.LimitMin * 60);
                tLimit.Foreground = left > 0 ? UI.Ok : UI.Danger;
            }
            DrawChart();
            DrawList(d, total);
        }

        void DrawChart()
        {
            chart.Children.Clear();
            double W = chart.Width, H = chart.Height, top = 6, bottom = 18, plotH = H - top - bottom;
            var vals = new int[7]; var days = new DateTime[7];
            for (int i = 0; i < 7; i++)
            {
                days[i] = DateTime.Today.AddDays(i - 6);
                Dictionary<string, int> dd; data.Days.TryGetValue(Key(days[i]), out dd);
                vals[i] = Total(dd);
            }
            var used = vals.Where(v => v > 0).ToList();
            double avg = used.Count > 0 ? used.Average() : 0;
            tAvg.Text = used.Count > 0 ? "Trung bình " + Fmt((int)avg) + "/ngày" : "Chưa có dữ liệu";
            double max = Math.Max(1, Math.Max(vals.Max(), avg));
            double slot = W / 7, bw = slot * 0.56;
            for (int i = 0; i < 7; i++)
            {
                double h = vals[i] <= 0 ? 2 : Math.Max(2, plotH * vals[i] / max);
                var r = new Rectangle { Width = bw, Height = h, RadiusX = 3, RadiusY = 3, Fill = i == 6 ? UI.Primary : UI.Card2 };
                r.ToolTip = days[i].ToString("dd/MM") + ": " + Fmt(vals[i]);
                Canvas.SetLeft(r, i * slot + (slot - bw) / 2); Canvas.SetTop(r, top + plotH - h);
                chart.Children.Add(r);
                var lb = UI.T(Dow(days[i]), 10, i == 6 ? UI.Text : UI.Muted);
                lb.Width = slot; lb.TextAlignment = TextAlignment.Center;
                Canvas.SetLeft(lb, i * slot); Canvas.SetTop(lb, H - bottom + 2);
                chart.Children.Add(lb);
            }
            if (avg > 0)
            {
                double y = top + plotH - plotH * avg / max;
                var ln = new Line { X1 = 0, X2 = W, Y1 = y, Y2 = y, Stroke = UI.Accent, StrokeThickness = 1, StrokeDashArray = new DoubleCollection { 4, 3 } };
                chart.Children.Add(ln);
            }
        }

        void DrawList(Dictionary<string, int> d, int total)
        {
            list.Children.Clear();
            if (d == null || d.Count == 0 || total <= 0)
            {
                var e = UI.T("Chưa có dữ liệu hôm nay. Dùng máy một lúc rồi quay lại.", 12, UI.Muted);
                e.TextWrapping = TextWrapping.Wrap; list.Children.Add(e); return;
            }
            foreach (var kv in d.OrderByDescending(x => x.Value).Take(40))
            {
                double pct = 100.0 * kv.Value / total;
                var row = UI.Cols("*,auto,44", UI.T(Pretty(kv.Key), 12), UI.Pad(UI.T(Fmt(kv.Value), 12, UI.Text, true), 8),
                    UI.T(pct.ToString("0") + "%", 11, UI.Muted));
                ((TextBlock)row.Children[2]).TextAlignment = TextAlignment.Right;
                var bar = new Grid { Height = 3, Margin = new Thickness(0, 3, 0, 0) };
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(pct, 0.5), GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(100 - pct, 0), GridUnitType.Star) });
                var fill = new Rectangle { Fill = UI.Primary, RadiusX = 1.5, RadiusY = 1.5 };
                bar.Children.Add(fill);
                var item = UI.Col(row, bar); item.Margin = new Thickness(0, 0, 4, 8);
                list.Children.Add(item);
            }
        }

        public override FrameworkElement HomeTile()
        {
            if (data == null) return null;
            var d = Today(false);
            int total = Total(d);
            string top = d == null || d.Count == 0 ? "Chưa có dữ liệu" : Pretty(d.OrderByDescending(x => x.Value).First().Key);
            return UI.Col(UI.T(Fmt(total), 22, UI.Text, true), UI.T(top, 12, UI.Muted));
        }
    }
}
