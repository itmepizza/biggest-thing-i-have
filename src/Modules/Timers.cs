using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Sill
{
    // Pomodoro / countdown / stopwatch / water. Time is always derived from DateTime.UtcNow, never from tick counts.
    public class TimersTool : Module
    {
        public class Cfg
        {
            public int Focus { get; set; }
            public int Short { get; set; }
            public int Long { get; set; }
            public int Cycles { get; set; }
            public bool Auto { get; set; }
            public int CdMin { get; set; }
            public int WaterCount { get; set; }
            public string WaterDay { get; set; }
            public int WaterRemind { get; set; }
            public Cfg() { Focus = 25; Short = 5; Long = 15; Cycles = 4; CdMin = 10; WaterDay = ""; }
        }

        // Running: At = end time (pomo/countdown) or start time (stopwatch). Remain = seconds left / accumulated.
        class Clock { public bool Running; public DateTime At; public double Remain; }

        static readonly string[] Modes = { "Pomodoro", "Đếm ngược", "Bấm giờ", "Uống nước" };

        Cfg s = new Cfg();
        readonly Clock pomo = new Clock(), cd = new Clock(), sw = new Clock();
        int mode, phase, cycle;
        bool shown;
        DateTime nextRemind;
        DispatcherTimer timer;

        readonly Button[] modeBtns = new Button[4];
        bool editing;   // Pomodoro lengths are set once, so their steppers stay hidden until asked for
        Button mainBtn;
        TextBlock timeTx, subTx;
        Path arc, track;
        Border ctlHost;

        public override string Title { get { return "Timers"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 30; } }
        public override string Keywords { get { return "hẹn giờ pomodoro đếm ngược bấm giờ uống nước"; } }
        public override bool HomeEmpty { get { return !pomo.Running && !cd.Running && !sw.Running && s.WaterCount == 0; } }

        public override void Start()
        {
            s = Store.Load<Cfg>("timers");
            if (s.WaterDay == null) s.WaterDay = "";
            EnsureDay();
            pomo.Remain = PhaseSecs();
            cd.Remain = s.CdMin * 60;
            if (s.WaterRemind > 0) nextRemind = DateTime.UtcNow.AddMinutes(s.WaterRemind);
            Retune();
        }

        // ---------- model ----------
        double PhaseSecs() { return (phase == 0 ? s.Focus : phase == 1 ? s.Short : s.Long) * 60.0; }
        string PhaseName() { return phase == 0 ? "Tập trung" : phase == 1 ? "Nghỉ ngắn" : "Nghỉ dài"; }
        Clock Of(int m) { return m == 0 ? pomo : m == 1 ? cd : sw; }

        double Left(Clock c, bool up)
        {
            if (!c.Running) return c.Remain;
            if (up) return c.Remain + (DateTime.UtcNow - c.At).TotalSeconds;
            return Math.Max(0, (c.At - DateTime.UtcNow).TotalSeconds);
        }

        void EnsureDay()
        {
            string today = DateTime.Now.ToString("yyyy-MM-dd");
            if (s.WaterDay != today) { s.WaterDay = today; s.WaterCount = 0; Save(); }
        }

        void Save() { Store.Save("timers", s); }

        // Index of another clock that is running, or -1.
        int Busy(int except)
        {
            for (int i = 0; i < 3; i++) if (i != except && Of(i).Running) return i;
            return -1;
        }

        void Pause(int m)
        {
            var c = Of(m);
            if (!c.Running) return;
            c.Remain = Left(c, m == 2); c.Running = false;
        }

        // Only one clock runs at a time. Starting another asks first, inside the panel:
        // a Windows dialog would take focus and close the notch.
        void AskSwitch(int other, int m)
        {
            var q = UI.T(Modes[other] + " đang chạy (" + LiveText() + "). Tạm dừng " + Modes[other] + " để chạy " + Modes[m] + "?", 13);
            q.TextWrapping = TextWrapping.Wrap; q.TextTrimming = TextTrimming.None;
            var yes = UI.Btn("Tạm dừng và chạy", delegate { Pause(other); BuildControls(); Toggle(m); }, true);
            var no = UI.Btn("Hủy", delegate { BuildControls(); Refresh(); });
            var row = UI.Row(yes, UI.Pad(no, 8));
            row.Margin = new Thickness(0, 12, 0, 0);
            var box = UI.Col(q, row);
            box.VerticalAlignment = VerticalAlignment.Center;
            mainBtn = null;
            ctlHost.Child = box;
        }

        void Toggle(int m)
        {
            var c = Of(m);
            if (!c.Running)
            {
                int other = Busy(m);
                if (other >= 0) { AskSwitch(other, m); return; }
            }
            if (c.Running) { c.Remain = Left(c, m == 2); c.Running = false; }
            else
            {
                if (m < 2)
                {
                    if (c.Remain <= 0) c.Remain = m == 0 ? PhaseSecs() : s.CdMin * 60;
                    c.At = DateTime.UtcNow.AddSeconds(c.Remain);
                }
                else c.At = DateTime.UtcNow;
                c.Running = true;
            }
            Retune(); UpdateLive(); Refresh();
        }

        void Reset(int m)
        {
            var c = Of(m);
            c.Running = false;
            if (m == 0) { phase = 0; cycle = 0; c.Remain = PhaseSecs(); }
            else if (m == 1) c.Remain = s.CdMin * 60;
            else c.Remain = 0;
            Retune(); UpdateLive(); Refresh();
        }

        void AdvancePhase()
        {
            if (phase == 0) { cycle++; if (cycle >= s.Cycles) { phase = 2; cycle = 0; } else phase = 1; }
            else phase = 0;
        }

        void Skip()
        {
            bool was = pomo.Running;
            AdvancePhase();
            pomo.Remain = PhaseSecs();
            if (was) pomo.At = DateTime.UtcNow.AddSeconds(pomo.Remain);
            UpdateLive(); Refresh();
        }

        void Notify(string msg, Brush b)
        {
            try { App.Notch.Flash(msg, 6, b); } catch (Exception e) { Store.Log(e); }
            try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
        }

        // ---------- ticking ----------
        void Tick()
        {
            var now = DateTime.UtcNow;
            if (pomo.Running && Left(pomo, false) <= 0)
            {
                string msg = phase == 0 ? "Hết giờ tập trung" : "Hết giờ nghỉ";
                AdvancePhase();
                pomo.Remain = PhaseSecs();
                if (s.Auto) pomo.At = now.AddSeconds(pomo.Remain); else pomo.Running = false;
                Notify(msg, UI.Accent);
            }
            if (cd.Running && Left(cd, false) <= 0)
            {
                cd.Running = false; cd.Remain = s.CdMin * 60;
                Notify("Hết giờ đếm ngược", UI.Accent);
            }
            if (s.WaterRemind > 0 && now >= nextRemind)
            {
                nextRemind = now.AddMinutes(s.WaterRemind);
                Notify("Uống nước nào", UI.Primary);
            }
            UpdateLive();
            if (shown) Refresh();
            Retune();
        }

        // The timer exists only while something runs (or a water reminder is set).
        void Retune()
        {
            bool any = pomo.Running || cd.Running || sw.Running;
            bool rem = s.WaterRemind > 0;
            if (!any && !rem) { if (timer != null) timer.Stop(); return; }
            double ms;
            if (any) ms = (sw.Running && shown && mode == 2) ? 50 : shown ? 250 : 1000;
            else ms = Math.Min(3600000, Math.Max(1000, (nextRemind - DateTime.UtcNow).TotalMilliseconds));
            if (timer == null) { timer = new DispatcherTimer(); timer.Tick += delegate { Tick(); }; }
            var iv = TimeSpan.FromMilliseconds(ms);
            if (timer.Interval != iv) timer.Interval = iv;
            if (!timer.IsEnabled) timer.Start();
        }

        string LiveText()
        {
            if (pomo.Running) return Fmt(Math.Ceiling(Left(pomo, false)));
            if (cd.Running) return Fmt(Math.Ceiling(Left(cd, false)));
            if (sw.Running) return Fmt(Math.Floor(Left(sw, true)));
            return null;
        }

        void UpdateLive()
        {
            try { App.Notch.SetLive("timer", LiveText()); } catch (Exception e) { Store.Log(e); }
        }

        static string Fmt(double secs)
        {
            int t = (int)Math.Max(0, secs);
            int h = t / 3600, m = (t / 60) % 60, sc = t % 60;
            return h > 0 ? h + ":" + m.ToString("00") + ":" + sc.ToString("00") : m.ToString("00") + ":" + sc.ToString("00");
        }

        static string FmtCs(double secs)
        {
            long cs = (long)(Math.Max(0, secs) * 100);
            return (cs / 6000).ToString("00") + ":" + ((cs / 100) % 60).ToString("00") + "." + (cs % 100).ToString("00");
        }

        // ---------- view ----------
        public override FrameworkElement CreateView()
        {
            for (int i = 0; i < Modes.Length; i++)
            {
                int k = i;
                modeBtns[i] = UI.Btn(Modes[i], delegate { mode = k; editing = false; Retune(); BuildControls(); Refresh(); });
            }

            track = new Path { Stroke = UI.Line, StrokeThickness = 8, Data = new EllipseGeometry(new Point(80, 80), 72, 72) };
            arc = new Path { StrokeThickness = 8, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
            timeTx = UI.T("00:00", 34, UI.Text, true); timeTx.HorizontalAlignment = HorizontalAlignment.Center;
            subTx = UI.T("", 12, UI.Muted); subTx.HorizontalAlignment = HorizontalAlignment.Center;
            var centre = new Grid { Width = 160, Height = 160, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            centre.Children.Add(track); centre.Children.Add(arc);
            var txt = UI.Col(timeTx, subTx);
            txt.VerticalAlignment = VerticalAlignment.Center; txt.HorizontalAlignment = HorizontalAlignment.Center;
            centre.Children.Add(txt);

            ctlHost = new Border { Margin = new Thickness(0, 0, 4, 0) };
            var root = UI.Rows("auto,*", UI.Segment(modeBtns), UI.Cols("*,*", centre, UI.Pad(ctlHost, 0, 0, 60)));
            BuildControls(); Refresh();
            return root;
        }

        public override void OnShow() { shown = true; Refresh(); Retune(); }
        public override void OnHide() { shown = false; Retune(); }

        void SetArc(double f, Brush col)
        {
            arc.Stroke = col;
            if (double.IsNaN(f) || f < 0.002) { arc.Data = Geometry.Empty; return; }
            if (f > 0.9995) f = 0.9995;
            double a = f * 2 * Math.PI;
            var end = new Point(80 + 72 * Math.Sin(a), 80 - 72 * Math.Cos(a));
            var g = new StreamGeometry();
            using (var c = g.Open())
            {
                c.BeginFigure(new Point(80, 8), false, false);
                c.ArcTo(end, new Size(72, 72), 0, f > 0.5, SweepDirection.Clockwise, true, false);
            }
            g.Freeze();
            arc.Data = g;
        }

        void Refresh()
        {
            if (timeTx == null) return;
            EnsureDay();
            string t, sub; double f, l; Brush col = UI.Primary; double size = 34;
            if (mode == 0)
            {
                l = Left(pomo, false); t = Fmt(Math.Ceiling(l)); f = l / PhaseSecs();
                int n = phase == 0 ? cycle + 1 : phase == 1 ? Math.Max(1, cycle) : s.Cycles;
                sub = PhaseName() + " · " + n + "/" + s.Cycles;
                if (phase != 0) col = UI.Ok;
            }
            else if (mode == 1)
            {
                l = Left(cd, false); t = Fmt(Math.Ceiling(l)); f = l / (s.CdMin * 60.0); sub = "Đếm ngược";
            }
            else if (mode == 2)
            {
                l = Left(sw, true); t = FmtCs(l); f = (l % 60) / 60; sub = "Bấm giờ"; size = 26; col = UI.Accent;
            }
            else
            {
                t = s.WaterCount + "/8"; f = s.WaterCount / 8.0; sub = "ly hôm nay";
            }
            timeTx.Text = t; timeTx.FontSize = size; subTx.Text = sub;
            SetArc(Math.Min(1, f), col);
            if (mainBtn != null && mode < 3) mainBtn.Content = Of(mode).Running ? "Tạm dừng" : "Bắt đầu";
        }

        void Changed()
        {
            Save();
            if (!pomo.Running) pomo.Remain = PhaseSecs();
            if (!cd.Running) cd.Remain = s.CdMin * 60;
            if (s.WaterRemind > 0) nextRemind = DateTime.UtcNow.AddMinutes(s.WaterRemind);
            Retune(); BuildControls(); Refresh();
        }

        UIElement Step(string label, Func<int> get, Action<int> set, int min, int max, int step, Func<int, string> fmt)
        {
            Action<int> chg = delegate(int d)
            {
                int v = Math.Min(max, Math.Max(min, get() + d));
                if (v == get()) return;
                set(v); Changed();
            };
            var val = UI.T(fmt(get()), 13, UI.Text, true);
            val.Width = 56; val.TextAlignment = TextAlignment.Center;
            var g = UI.Cols("*,auto,auto,auto", UI.T(label, 12, UI.Muted),
                UI.IconBtn("", "Giảm " + label, delegate { chg(-step); }), val,
                UI.IconBtn("", "Tăng " + label, delegate { chg(step); }));
            g.Margin = new Thickness(0, 0, 0, 3);
            return g;
        }

        static string Min(int v) { return v + " ph"; }

        void BuildControls()
        {
            if (ctlHost == null) return;
            for (int i = 0; i < modeBtns.Length; i++) UI.Mark(modeBtns[i], i == mode);
            var p = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            mainBtn = null;
            int m = mode;
            if (m == 0 && !editing)
            {
                p.Children.Add(UI.T(s.Focus + " phút tập trung", 16, UI.Text, true));
                var plan = UI.T("Nghỉ " + s.Short + " phút, nghỉ dài " + s.Long + " phút sau " + s.Cycles + " phiên", 12, UI.Muted);
                plan.TextWrapping = TextWrapping.Wrap; plan.Margin = new Thickness(0, 3, 0, 16);
                p.Children.Add(plan);
            }
            else if (m == 0)
            {
                p.Children.Add(Step("Tập trung", delegate { return s.Focus; }, delegate(int v) { s.Focus = v; }, 1, 90, 1, Min));
                p.Children.Add(Step("Nghỉ ngắn", delegate { return s.Short; }, delegate(int v) { s.Short = v; }, 1, 30, 1, Min));
                p.Children.Add(Step("Nghỉ dài", delegate { return s.Long; }, delegate(int v) { s.Long = v; }, 1, 60, 1, Min));
                p.Children.Add(Step("Số chu kỳ", delegate { return s.Cycles; }, delegate(int v) { s.Cycles = v; }, 1, 10, 1, delegate(int v) { return v.ToString(); }));
                var cb = new CheckBox { Content = "Tự chạy phiên tiếp", IsChecked = s.Auto, Margin = new Thickness(0, 4, 0, 12) };
                cb.Click += delegate { s.Auto = cb.IsChecked == true; Save(); };
                p.Children.Add(cb);
            }
            else if (m == 1)
            {
                p.Children.Add(Step("Số phút", delegate { return s.CdMin; }, delegate(int v) { s.CdMin = v; }, 1, 600, 1, Min));
                var presets = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 10) };
                foreach (int pm in new int[] { 5, 10, 15, 30, 60 })
                {
                    int q = pm;
                    var b = UI.Ghost(q + "'", delegate { s.CdMin = q; Changed(); });
                    b.Margin = new Thickness(0, 0, 4, 0); b.Padding = new Thickness(8, 4, 8, 4);
                    presets.Children.Add(b);
                }
                p.Children.Add(presets);
            }
            else if (m == 3)
            {
                p.Children.Add(UI.T("Mục tiêu 8 ly mỗi ngày", 12, UI.Muted));
                var add = UI.Btn("+ 1 ly", delegate { EnsureDay(); if (s.WaterCount < 99) s.WaterCount++; Save(); Refresh(); }, true);
                add.MinWidth = 100;
                var sub = UI.IconBtn("", "Bớt 1 ly", delegate { EnsureDay(); if (s.WaterCount > 0) s.WaterCount--; Save(); Refresh(); });
                var row = UI.Row(add, UI.Pad(sub, 6));
                row.Margin = new Thickness(0, 8, 0, 12);
                p.Children.Add(row);
                p.Children.Add(Step("Nhắc mỗi", delegate { return s.WaterRemind; }, delegate(int v) { s.WaterRemind = v; }, 0, 240, 15,
                    delegate(int v) { return v == 0 ? "Tắt" : Min(v); }));
            }
            if (m < 3)
            {
                mainBtn = UI.Btn("Bắt đầu", delegate { Toggle(m); }, true);
                mainBtn.MinWidth = 100;
                var row = UI.Row(mainBtn, UI.Pad(UI.IconBtn("", "Đặt lại", delegate { Reset(m); }), 6));
                if (m == 0) row.Children.Add(UI.IconBtn("", "Bỏ qua phiên", delegate { Skip(); }));
                if (m == 0) row.Children.Add(UI.Ghost(editing ? "Xong" : "Tùy chỉnh", delegate { editing = !editing; BuildControls(); Refresh(); }));
                p.Children.Add(row);
            }
            ctlHost.Child = UI.Scroll(p);
        }

        public override FrameworkElement HomeTile()
        {
            EnsureDay();
            string line = "Chưa chạy"; Brush fg = UI.Muted;
            if (pomo.Running) { line = PhaseName() + " " + Fmt(Math.Ceiling(Left(pomo, false))); fg = UI.Text; }
            else if (cd.Running) { line = "Đếm ngược " + Fmt(Math.Ceiling(Left(cd, false))); fg = UI.Text; }
            else if (sw.Running) { line = "Bấm giờ " + Fmt(Math.Floor(Left(sw, true))); fg = UI.Text; }
            return UI.Col(UI.T(line, 17, fg, true), UI.Pad(UI.T("Nước: " + s.WaterCount + "/8 ly", 12, UI.Muted), 0, 6));
        }
    }
}
