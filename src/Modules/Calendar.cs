using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Sill
{
    // Lịch: week strip, agenda, events and reminders. Dates are stored as ISO strings.
    public class CalendarTool : Module
    {
        public class Ev { public string Id = ""; public string Title = ""; public string Date = ""; public string Time = ""; public bool Fired; }
        public class Rem
        {
            public string Id = ""; public string Title = ""; public bool Done;
            public string Due = "";        // "yyyy-MM-dd HH:mm" or ""
            public bool Weekly; public string FiredFor = "";
        }
        public class Data { public List<Ev> Events = new List<Ev>(); public List<Rem> Reminders = new List<Rem>(); }

        const string DF = "yyyy-MM-dd", DTF = "yyyy-MM-dd HH:mm";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly string[] DayNames = { "CN", "T2", "T3", "T4", "T5", "T6", "T7" };
        static readonly string[] DateFormats = { "yyyy-MM-dd", "d/M/yyyy", "d/M" };

        Data data; DateTime sel = DateTime.Today, weekStart = Monday(DateTime.Today), lastShown = DateTime.MinValue;
        bool visible;
        DispatcherTimer timer;
        TextBlock nextText, weekLabel, evErr, remErr;
        UniformGrid strip = new UniformGrid { Columns = 7 };
        StackPanel agenda = new StackPanel(), remList = new StackPanel();
        Border evForm;
        TextBox evTitle, evDate, evTime, remTitle, remTime;
        CheckBox remWeekly;

        public override string Title { get { return "Calendar"; } }
        public override string Icon { get { return ""; } }
        public override string Subtitle { get { return "Lịch & nhắc việc"; } }
        public override int Order { get { return 40; } }
        public override string Keywords { get { return "lịch sự kiện nhắc việc"; } }
        public override bool HomeEmpty { get { Ensure(); string cd; return NextEvent(DateTime.Now, out cd) == null; } }

        // ---- helpers ----
        static DateTime Monday(DateTime d) { return d.Date.AddDays(-(((int)d.DayOfWeek + 6) % 7)); }

        static bool ParseDate(string s, out DateTime d)
        {
            return DateTime.TryParseExact((s ?? "").Trim(), DateFormats, Inv, DateTimeStyles.None, out d);
        }
        static bool ParseTime(string s, out TimeSpan t)
        {
            DateTime d;
            bool ok = DateTime.TryParseExact((s ?? "").Trim(), new[] { "H:mm", "HH:mm", "%H" }, Inv, DateTimeStyles.None, out d);
            t = ok ? d.TimeOfDay : TimeSpan.Zero; return ok;
        }
        static bool EvStart(Ev e, out DateTime dt)
        {
            return DateTime.TryParseExact(e.Date + " " + e.Time, DTF, Inv, DateTimeStyles.None, out dt);
        }
        static bool RemDue(Rem r, out DateTime dt)
        {
            return DateTime.TryParseExact(r.Due ?? "", DTF, Inv, DateTimeStyles.None, out dt);
        }
        static bool EvDay(Ev e, out DateTime d)
        {
            return DateTime.TryParseExact(e.Date ?? "", DF, Inv, DateTimeStyles.None, out d);
        }

        void Ensure()
        {
            if (data != null) return;
            data = Store.Load<Data>("calendar");
            if (data.Events == null) data.Events = new List<Ev>();
            if (data.Reminders == null) data.Reminders = new List<Rem>();
        }

        static string Countdown(TimeSpan ts)
        {
            int m = (int)ts.TotalMinutes;
            if (m < 1) return "sắp tới";
            int days = m / 1440, h = (m % 1440) / 60, min = m % 60;
            if (days > 0) return "trong " + days + " ngày" + (h > 0 ? " " + h + " giờ" : "");
            if (h > 0) return "trong " + h + " giờ" + (min > 0 ? " " + min + " phút" : "");
            return "trong " + min + " phút";
        }

        // Next upcoming event (timed, or all-day today/later). cd = human countdown.
        Ev NextEvent(DateTime now, out string cd)
        {
            Ev best = null; DateTime bestAt = DateTime.MaxValue; cd = "";
            foreach (var e in data.Events)
            {
                DateTime d, at;
                if (!EvDay(e, out d)) continue;
                bool timed = EvStart(e, out at);
                if (!timed)
                {
                    if (d < now.Date) continue;
                    at = d == now.Date ? now : d;
                }
                else if (at < now) continue;
                if (at < bestAt)
                {
                    bestAt = at; best = e;
                    if (!timed) cd = d == now.Date ? "hôm nay" : "ngày " + d.ToString("dd/MM/yyyy", Inv);
                    else cd = Countdown(at - now);
                }
            }
            return best;
        }

        // ---- lifecycle ----
        public override void Start()
        {
            Ensure();
            // one-time auto import: if %LOCALAPPDATA%\Sill\import.ics exists, load it and delete the file
            var pending = System.IO.Path.Combine(Store.Dir, "import.ics");
            if (System.IO.File.Exists(pending))
                System.Threading.Tasks.Task.Run(delegate
                {
                    try
                    {
                        var items = IcsReader.Read(pending);
                        OnUi(delegate { MergeIcs(items); System.IO.File.Delete(pending); googleStatus = googleStatus ?? new TextBlock(); });
                    }
                    catch (Exception e) { Store.Log(e); }
                });
            timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
            timer.Tick += delegate { Tick(); };
            timer.Start();
            Tick();
        }

        // ---- Google Calendar (read-only). Google events live in data.Events with Id "g:<googleId>". ----
        DateTime lastSync = DateTime.MinValue;
        Button googleBtn, signOutBtn;
        TextBlock googleStatus;

        static void OnUi(System.Action a) { System.Windows.Application.Current.Dispatcher.BeginInvoke(a); }

        void RefreshGoogleBtn()
        {
            googleBtn.Content = GoogleAuth.SignedIn ? "Đồng bộ Google" : "Kết nối Google";
            signOutBtn.Visibility = GoogleAuth.SignedIn ? Visibility.Visible : Visibility.Collapsed;
        }

        void OnGoogle()
        {
            if (!GoogleAuth.Configured) { googleStatus.Text = "Bản này chưa có Google Client ID."; return; }
            if (GoogleAuth.SignedIn) { SyncGoogle(); return; }
            googleStatus.Text = "Đang mở trình duyệt...";
            System.Threading.Tasks.Task.Run(delegate
            {
                try { GoogleAuth.SignIn(); OnUi(delegate { RefreshGoogleBtn(); SyncGoogle(); }); }
                catch (Exception e) { Store.Log(e); OnUi(delegate { googleStatus.Text = e.Message; }); }
            });
        }

        void SyncGoogle()
        {
            if (!GoogleAuth.SignedIn) return;
            lastSync = DateTime.Now; googleStatus.Text = "Đang đồng bộ...";
            System.Threading.Tasks.Task.Run(delegate
            {
                try
                {
                    var items = GoogleAuth.UpcomingAsync().GetAwaiter().GetResult();
                    OnUi(delegate { Merge(items); googleStatus.Text = "Đồng bộ lúc " + DateTime.Now.ToString("HH:mm", Inv); });
                }
                catch (Exception e) { Store.Log(e); OnUi(delegate { googleStatus.Text = e.Message; }); }
            });
        }

        // Default calendar shipped with the build (import.ics, read once at first start; see Start()).
        void MergeIcs(List<Tuple<string, string, DateTime, bool>> items)
        {
            Ensure();
            data.Events.RemoveAll(e => e.Id != null && e.Id.StartsWith("ics:"));
            foreach (var it in items)
                data.Events.Add(new Ev
                {
                    Id = "ics:" + it.Item1, Title = it.Item2, Date = it.Item3.ToString(DF, Inv),
                    Time = it.Item4 ? "" : it.Item3.ToString("HH:mm", Inv), Fired = true
                });
            Store.Save("calendar", data);
            if (agenda != null && agenda.Parent != null) BuildAll();
        }

        void Merge(List<Tuple<string, string, DateTime, bool>> items)
        {
            Ensure();
            data.Events.RemoveAll(e => e.Id != null && e.Id.StartsWith("g:"));
            foreach (var it in items)
                data.Events.Add(new Ev
                {
                    Id = "g:" + it.Item1, Title = it.Item2, Date = it.Item3.ToString(DF, Inv),
                    Time = it.Item4 ? "" : it.Item3.ToString("HH:mm", Inv), Fired = true   // old ones do not flash on sync
                });
            Store.Save("calendar", data);
            if (agenda != null && agenda.Parent != null) BuildAll();
        }

        void Tick()
        {
            try
            {
                if (GoogleAuth.SignedIn && DateTime.Now - lastSync > TimeSpan.FromMinutes(30)) SyncGoogle();
                var now = DateTime.Now; bool changed = false;
                foreach (var e in data.Events)
                {
                    DateTime at;
                    if (e.Fired || !EvStart(e, out at) || at > now) continue;
                    e.Fired = true; changed = true;
                    if (now - at < TimeSpan.FromHours(1)) App.Notch.Flash(e.Title, 8, UI.Accent);
                }
                foreach (var r in data.Reminders)
                {
                    DateTime at;
                    if (r.Done || string.IsNullOrEmpty(r.Due) || r.FiredFor == r.Due || !RemDue(r, out at) || at > now) continue;
                    r.FiredFor = r.Due; changed = true;
                    if (now - at < TimeSpan.FromHours(1)) App.Notch.Flash(r.Title, 8, UI.Accent);
                }
                if (changed) Store.Save("calendar", data);
                if (visible && agenda != null) { BuildHeader(); BuildReminders(); }
            }
            catch (Exception ex) { Store.Log(ex); }
        }

        public override void OnShow()
        {
            Ensure(); visible = true;
            if (lastShown != DateTime.Today) { sel = DateTime.Today; weekStart = Monday(sel); lastShown = DateTime.Today; }
            if (agenda != null && agenda.Parent != null) BuildAll();
        }
        public override void OnHide() { visible = false; }

        public override FrameworkElement HomeTile()
        {
            Ensure();
            string cd;
            var e = NextEvent(DateTime.Now, out cd);
            if (e == null) return UI.T("Không có sự kiện", 13, UI.Muted);
            return UI.Col(UI.T(e.Title, 14, null, true), UI.T(cd, 12, UI.Muted));
        }

        // ---- view ----
        public override FrameworkElement CreateView()
        {
            Ensure();
            nextText = UI.T("", 13, UI.Accent, true);
            weekLabel = UI.T("", 13, UI.Text);
            googleBtn = UI.Ghost("", OnGoogle);
            signOutBtn = UI.Ghost("Ngắt", delegate { GoogleAuth.SignOut(); data.Events.RemoveAll(e => e.Id != null && e.Id.StartsWith("g:")); Store.Save("calendar", data); RefreshGoogleBtn(); googleStatus.Text = "Đã ngắt Google."; BuildAll(); });
            googleStatus = UI.T("", 11, UI.Muted); googleStatus.Margin = new Thickness(8, 0, 0, 0);
            RefreshGoogleBtn();
            weekLabel.Margin = new Thickness(6, 0, 6, 0);
            var g = UI.Row(googleStatus, UI.Pad(googleBtn, 6), signOutBtn);
            var nav = UI.Cols("auto,auto,auto,auto,*",
                UI.IconBtn("\uE76B", "Tuần trước", delegate { Shift(-7); }), weekLabel,
                UI.IconBtn("\uE76C", "Tuần sau", delegate { Shift(7); }),
                UI.Ghost("Hôm nay", delegate { sel = DateTime.Today; weekStart = Monday(sel); SyncDate(); BuildAll(); }), g);
            g.HorizontalAlignment = HorizontalAlignment.Right;

            var left = UI.Rows("auto,auto,auto,*", UI.Pad(nextText, 0, 0, 0, 4), nav, UI.Pad(strip, 0, 6, 0, 6), UI.Scroll(agenda));
            var right = UI.Pad(UI.Scroll(BuildSide()), 14, 0, 0, 0);
            var root = UI.Cols("*,270", left, right);
            BuildAll();
            return root;
        }

        FrameworkElement BuildSide()
        {
            var addEv = UI.Btn("+ Sự kiện", delegate { evForm.Visibility = evForm.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible; evErr.Text = ""; });
            addEv.HorizontalAlignment = HorizontalAlignment.Left;
            evTitle = UI.Input("Tên sự kiện"); evDate = UI.Input("dd/MM/yyyy"); evTime = UI.Input("Giờ HH:mm");
            evErr = UI.T("", 12, UI.Danger);
            var ok = UI.Btn("Thêm", AddEvent, true);
            evTitle.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { AddEvent(); e.Handled = true; } };
            evTime.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { AddEvent(); e.Handled = true; } };
            var dt = UI.Cols("*,*", evDate, UI.Pad(evTime, 6));
            evForm = new Border
            {
                Margin = new Thickness(0, 6, 0, 0), Visibility = Visibility.Collapsed,
                Child = UI.Col(evTitle, UI.Pad(dt, 0, 6, 0, 6), UI.Row(ok), evErr)
            };

            remTitle = UI.Input("Nhắc việc mới"); remTime = UI.Input("Giờ (tuỳ chọn)");
            remWeekly = new CheckBox { Content = "Lặp hàng tuần", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), ToolTip = "Lặp lại mỗi tuần" };
            remErr = UI.T("", 12, UI.Danger);
            var add = UI.Btn("+", AddReminder, true);
            add.ToolTip = "Thêm nhắc việc"; System.Windows.Automation.AutomationProperties.SetName(add, "Thêm nhắc việc");
            remTitle.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { AddReminder(); e.Handled = true; } };
            var remRow2 = UI.Row(UI.Pad(remTime, 0), remWeekly);
            remTime.Width = 118;
            var remHead = UI.Cols("*,auto", remTitle, UI.Pad(add, 6));

            var h = UI.T("Nhắc việc", 14, UI.Text, true); h.Margin = new Thickness(0, 14, 0, 6);
            return UI.Col(addEv, evForm, h, remHead, UI.Pad(remRow2, 0, 6, 0, 4), remErr, remList);
        }

        void Shift(int days)
        {
            weekStart = weekStart.AddDays(days); sel = sel.AddDays(days);
            SyncDate(); BuildAll();
        }
        void SyncDate() { if (evDate != null) evDate.Text = sel.ToString("dd/MM/yyyy", Inv); }

        void BuildAll() { SyncDate(); BuildHeader(); BuildStrip(); BuildAgenda(); BuildReminders(); }

        void BuildHeader()
        {
            string cd;
            var e = NextEvent(DateTime.Now, out cd);
            nextText.Text = e == null ? "Tiếp theo: không có sự kiện" : "Tiếp theo: " + e.Title + " (" + cd + ")";
        }

        bool HasEvents(DateTime d)
        {
            string k = d.ToString(DF, Inv);
            return data.Events.Any(e => e.Date == k);
        }

        void BuildStrip()
        {
            var weekEnd = weekStart.AddDays(6);   // a week across New Year shows both years
            weekLabel.Text = weekStart.ToString(weekStart.Year == weekEnd.Year ? "dd/MM" : "dd/MM/yyyy", Inv) + " - " + weekEnd.ToString("dd/MM/yyyy", Inv);
            strip.Children.Clear();
            for (int i = 0; i < 7; i++)
            {
                var d = weekStart.AddDays(i);
                var day = d;
                bool isSel = d == sel.Date, today = d == DateTime.Today;
                var name = UI.T(DayNames[(int)d.DayOfWeek], 11, UI.Muted); name.HorizontalAlignment = HorizontalAlignment.Center;
                var num = UI.T(d.Day.ToString(), 15, today ? UI.Primary : UI.Text, true); num.HorizontalAlignment = HorizontalAlignment.Center;
                var dot = new Border
                {
                    Width = 5, Height = 5, CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 2, 0, 0),
                    Background = HasEvents(d) ? UI.Accent : Brushes.Transparent
                };
                var cell = new Border
                {
                    Margin = new Thickness(2, 0, 2, 0), Padding = new Thickness(0, 4, 0, 4), CornerRadius = new CornerRadius(8),
                    Background = isSel ? UI.Card2 : UI.Card, Cursor = Cursors.Hand, BorderThickness = new Thickness(1),
                    BorderBrush = today ? UI.Primary : Brushes.Transparent, Child = UI.Col(name, num, dot)
                };
                cell.MouseLeftButtonUp += delegate { sel = day; SyncDate(); BuildStrip(); BuildAgenda(); };
                strip.Children.Add(cell);
            }
        }

        static string DayLabel(DateTime d)
        {
            int diff = (int)(d.Date - DateTime.Today).TotalDays;
            string s = DayNames[(int)d.DayOfWeek] + " " + d.ToString("dd/MM/yyyy", Inv);
            if (diff == 0) return "Hôm nay, " + s;
            if (diff == 1) return "Ngày mai, " + s;
            return s;
        }

        void BuildAgenda()
        {
            agenda.Children.Clear();
            bool any = false;
            for (int i = 0; i < 7; i++)
            {
                var d = sel.Date.AddDays(i);
                string k = d.ToString(DF, Inv);
                var evs = data.Events.Where(e => e.Date == k).OrderBy(e => e.Time ?? "").ToList();
                if (evs.Count == 0 && i > 0) continue;
                var h = UI.T(DayLabel(d), 12, i == 0 ? UI.Primary : UI.Muted, true);
                h.Margin = new Thickness(2, i == 0 ? 0 : 8, 0, 3);
                agenda.Children.Add(h);
                if (evs.Count == 0) { agenda.Children.Add(UI.Pad(UI.T("Không có sự kiện", 12, UI.Muted), 2)); continue; }
                any = true;
                foreach (var ev in evs)
                {
                    var e2 = ev;
                    var time = UI.T(string.IsNullOrEmpty(e2.Time) ? "Cả ngày" : e2.Time, 12, UI.Accent);
                    var del = UI.IconBtn("", "Xóa sự kiện", delegate
                    {
                        data.Events.Remove(e2); Store.Save("calendar", data); BuildHeader(); BuildStrip(); BuildAgenda();
                    });
                    del.Padding = new Thickness(4); del.MinHeight = 26; del.MinWidth = 26;
                    var row = UI.Cols("56,*,auto", time, UI.T(e2.Title, 13), del);
                    row.Margin = new Thickness(2, 1, 6, 1); row.Background = Brushes.Transparent;
                    UI.RevealOnHover(row, del);
                    agenda.Children.Add(row);
                }
            }
            if (!any && data.Events.Count == 0)
            {
                var t = UI.T("Chưa có sự kiện nào. Thêm ở cột bên phải.", 12, UI.Muted);
                t.Margin = new Thickness(2, 8, 0, 0); agenda.Children.Add(t);
            }
        }

        void AddEvent()
        {
            var title = evTitle.Text.Trim();
            DateTime d; TimeSpan t = TimeSpan.Zero;
            if (title.Length == 0) { evErr.Text = "Nhập tên sự kiện."; return; }
            if (!ParseDate(evDate.Text, out d)) { evErr.Text = "Ngày không hợp lệ (dd/MM/yyyy)."; return; }
            bool hasTime = evTime.Text.Trim().Length > 0;
            if (hasTime && !ParseTime(evTime.Text, out t)) { evErr.Text = "Giờ không hợp lệ (HH:mm)."; return; }
            var ev = new Ev { Id = Guid.NewGuid().ToString("N"), Title = title, Date = d.ToString(DF, Inv), Time = hasTime ? new DateTime(1, 1, 1).Add(t).ToString("HH:mm", Inv) : "" };
            DateTime at;
            if (hasTime && EvStart(ev, out at) && at <= DateTime.Now) ev.Fired = true;   // already past: never ring
            data.Events.Add(ev);
            Store.Save("calendar", data);
            evTitle.Text = ""; evTime.Text = ""; evErr.Text = "";
            sel = d.Date; weekStart = Monday(sel);
            BuildAll();
        }

        // ---- reminders ----
        void BuildReminders()
        {
            remList.Children.Clear();
            if (data.Reminders.Count == 0)
            {
                remList.Children.Add(UI.T("Chưa có nhắc việc.", 12, UI.Muted)); return;
            }
            var now = DateTime.Now;
            foreach (var rem in data.Reminders.OrderBy(r => r.Done).ThenBy(r => string.IsNullOrEmpty(r.Due) ? "9" : r.Due).ToList())
            {
                var r = rem;
                var title = UI.T(r.Title, 13, r.Done ? UI.Muted : UI.Text);
                if (r.Done) title.TextDecorations = TextDecorations.Strikethrough;
                title.TextWrapping = TextWrapping.Wrap; title.TextTrimming = TextTrimming.None;
                var content = UI.Col(title);
                DateTime due;
                if (!string.IsNullOrEmpty(r.Due) && RemDue(r, out due))
                {
                    var sub = UI.T(due.ToString("dd/MM/yyyy HH:mm", Inv) + (r.Weekly ? " · hàng tuần" : ""), 11,
                        (!r.Done && due < now) ? UI.Danger : UI.Muted);
                    content.Children.Add(sub);
                }
                var cb = new CheckBox { IsChecked = r.Done, Content = content, Margin = new Thickness(0, 3, 0, 3), ToolTip = "Đánh dấu xong" };
                cb.Click += delegate { ToggleReminder(r, cb.IsChecked == true); };
                var del = UI.IconBtn("", "Xóa nhắc việc", delegate
                {
                    data.Reminders.Remove(r); Store.Save("calendar", data); BuildReminders();
                });
                del.Padding = new Thickness(4); del.MinHeight = 26; del.MinWidth = 26;
                var line = UI.Cols("*,auto", cb, del);
                line.Background = Brushes.Transparent;
                UI.RevealOnHover(line, del);
                remList.Children.Add(line);
            }
        }

        void ToggleReminder(Rem r, bool done)
        {
            DateTime due;
            if (done && r.Weekly && RemDue(r, out due))
            {
                do { due = due.AddDays(7); } while (due <= DateTime.Now);
                r.Due = due.ToString(DTF, Inv); r.Done = false;
            }
            else r.Done = done;
            Store.Save("calendar", data);
            BuildReminders();
        }

        void AddReminder()
        {
            var title = remTitle.Text.Trim();
            if (title.Length == 0) { remErr.Text = "Nhập nội dung nhắc."; return; }
            string due = "";
            if (remTime.Text.Trim().Length > 0)
            {
                TimeSpan t;
                if (!ParseTime(remTime.Text, out t)) { remErr.Text = "Giờ không hợp lệ (HH:mm)."; return; }
                var at = DateTime.Today.Add(t);
                if (at <= DateTime.Now) at = at.AddDays(1);
                due = at.ToString(DTF, Inv);
            }
            else if (remWeekly.IsChecked == true) { remErr.Text = "Lặp hàng tuần cần có giờ."; return; }
            data.Reminders.Add(new Rem { Id = Guid.NewGuid().ToString("N"), Title = title, Due = due, Weekly = remWeekly.IsChecked == true });
            Store.Save("calendar", data);
            remTitle.Text = ""; remTime.Text = ""; remErr.Text = ""; remWeekly.IsChecked = false;
            BuildReminders();
        }
    }
}
