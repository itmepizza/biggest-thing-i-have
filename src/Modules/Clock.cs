using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Sill
{
    // Clock: local time plus world clocks. Ticks once a second, and only while the tab is open.
    public class ClockTool : Module
    {
        public class City
        {
            public string Label { get; set; }
            public string Zone { get; set; }
        }

        // Persisted as Store "clock".
        public class Settings
        {
            public bool H24 { get; set; }
            public bool Seconds { get; set; }
            public List<City> World { get; set; }
            public Settings() { H24 = true; }
        }

        class WorldRow
        {
            public TimeZoneInfo Tz;
            public TextBlock Time;
            public TextBlock Diff;
        }

        static readonly CultureInfo Vi = MakeVi();
        static CultureInfo MakeVi()
        {
            try { return new CultureInfo("vi-VN"); } catch (Exception) { return CultureInfo.InvariantCulture; }
        }

        Settings cfg;
        TextBlock bigTime, dateText, zoneText;
        CheckBox cb24, cbSec;
        StackPanel worldList;
        ComboBox zoneBox;
        TextBox labelBox;
        readonly List<WorldRow> rows = new List<WorldRow>();
        DispatcherTimer timer;

        public override string Title { get { return "Clock"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 20; } }
        public override string Keywords { get { return "đồng hồ giờ thế giới múi giờ"; } }

        public override FrameworkElement CreateView()
        {
            EnsureCfg();

            bigTime = UI.T("--:--", 44, UI.Text, true);
            dateText = UI.T("", 14, UI.Text);
            zoneText = UI.T("", 12, UI.Muted);

            cb24 = new CheckBox { Content = "24 giờ", IsChecked = cfg.H24, Margin = new Thickness(0, 0, 16, 0) };
            cbSec = new CheckBox { Content = "Hiện giây", IsChecked = cfg.Seconds };
            cb24.Click += delegate { cfg.H24 = cb24.IsChecked == true; SaveAndRefresh(); };
            cbSec.Click += delegate { cfg.Seconds = cbSec.IsChecked == true; SaveAndRefresh(); };

            var left = UI.CardBox(UI.Col(
                bigTime, dateText, zoneText,
                UI.Pad(UI.Row(cb24, cbSec), 0, 14, 0, 0)), "Giờ hiện tại");
            left.Margin = new Thickness(0, 0, 8, 0);

            worldList = new StackPanel();
            zoneBox = Combo();
            zoneBox.ItemsSource = TimeZoneInfo.GetSystemTimeZones();
            zoneBox.DisplayMemberPath = "DisplayName";
            labelBox = UI.Input("Tên hiển thị");
            var addBtn = UI.Btn("Thêm", AddCity, true);
            var form = UI.Cols("*,130,auto", zoneBox, UI.Pad(labelBox, 6, 0, 6), addBtn);
            form.Visibility = Visibility.Collapsed;
            Button toggle = null;
            toggle = UI.Ghost("+ Thêm thành phố", delegate
            {
                bool show = form.Visibility != Visibility.Visible;
                form.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                toggle.Content = show ? "Xong" : "+ Thêm thành phố";
            });
            toggle.HorizontalAlignment = HorizontalAlignment.Left; toggle.Margin = new Thickness(-13, 0, 0, 0);   // text lines up with the list
            var addRow = UI.Col(form, toggle);
            UI.Pad(addRow, 0, 6, 0, 0);

            var body = new DockPanel();
            DockPanel.SetDock(addRow, Dock.Bottom);
            body.Children.Add(addRow);
            body.Children.Add(UI.Scroll(worldList));
            var right = UI.CardBox(body, "Giờ thế giới");

            BuildWorld();
            Refresh();
            return UI.Cols("300,*", left, right);
        }

        public override void OnShow()
        {
            if (timer == null)
            {
                timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                timer.Tick += delegate { Refresh(); };
            }
            Refresh();
            timer.Start();
        }

        public override void OnHide()
        {
            if (timer != null) timer.Stop();
        }

        public override FrameworkElement HomeTile()
        {
            EnsureCfg();
            DateTime now = DateTime.Now;
            return UI.Col(
                UI.T(TimeText(now, false), 32, UI.Text, true),
                UI.T(now.ToString("dddd, d MMMM", Vi), 12, UI.Muted));
        }

        void EnsureCfg()
        {
            if (cfg != null) return;
            cfg = Store.Load<Settings>("clock");
            if (cfg.World == null) cfg.World = DefaultCities();
        }

        static List<City> DefaultCities()
        {
            return new List<City>
            {
                new City { Label = "Hà Nội", Zone = "SE Asia Standard Time" },
                new City { Label = "New York", Zone = "Eastern Standard Time" },
                new City { Label = "London", Zone = "GMT Standard Time" },
                new City { Label = "Tokyo", Zone = "Tokyo Standard Time" }
            };
        }

        static ComboBox Combo()
        {
            return new ComboBox
            {
                Background = UI.Card2, Foreground = UI.Text, BorderBrush = UI.Line,
                Padding = new Thickness(6, 4, 6, 4), VerticalContentAlignment = VerticalAlignment.Center
            };
        }

        string TimeText(DateTime t, bool secs)
        {
            string f = cfg.H24 ? "HH:mm" : "h:mm";
            if (secs) f += ":ss";
            if (!cfg.H24) f += " tt";
            return t.ToString(f, CultureInfo.InvariantCulture);
        }

        void Refresh()
        {
            if (bigTime == null || cfg == null) return;
            DateTime utc = DateTime.UtcNow;
            DateTime now = utc.ToLocalTime();
            bigTime.Text = TimeText(now, cfg.Seconds);
            dateText.Text = now.ToString("dddd, d MMMM yyyy", Vi);
            TimeSpan off = TimeZoneInfo.Local.GetUtcOffset(utc);
            zoneText.Text = string.Format("{0} · UTC{1}", TimeZoneInfo.Local.StandardName, OffsetText(off));

            foreach (WorldRow r in rows)
            {
                DateTime t = TimeZoneInfo.ConvertTime(utc, TimeZoneInfo.Utc, r.Tz);
                r.Time.Text = TimeText(t, cfg.Seconds);
                r.Diff.Text = DiffText(r.Tz, utc, t, now);
            }
        }

        static string OffsetText(TimeSpan o)
        {
            TimeSpan a = o.Duration();
            return string.Format("{0}{1:00}:{2:00}", o < TimeSpan.Zero ? "-" : "+", a.Hours, a.Minutes);
        }

        // "+2 giờ", "-9 giờ 30 phút", plus "hôm sau" / "hôm trước" when the date differs from local.
        static string DiffText(TimeZoneInfo tz, DateTime utc, DateTime t, DateTime local)
        {
            int mins = (int)Math.Round((tz.GetUtcOffset(utc) - TimeZoneInfo.Local.GetUtcOffset(utc)).TotalMinutes);
            string s;
            if (mins == 0) s = "Cùng giờ";
            else
            {
                int a = Math.Abs(mins);
                int h = a / 60, m = a % 60;
                string body = (h > 0 ? h + " giờ" : "") + (m > 0 ? (h > 0 ? " " : "") + m + " phút" : "");
                s = (mins > 0 ? "+" : "-") + body;
            }
            int dd = (t.Date - local.Date).Days;
            if (dd > 0) s += " · hôm sau";
            else if (dd < 0) s += " · hôm trước";
            return s;
        }

        void BuildWorld()
        {
            worldList.Children.Clear();
            rows.Clear();
            foreach (City c in cfg.World)
            {
                City item = c;
                TimeZoneInfo tz;
                try { tz = TimeZoneInfo.FindSystemTimeZoneById(item.Zone); }
                catch (Exception) { continue; }

                var name = UI.Col(UI.T(item.Label, 13, UI.Text), UI.T("", 11, UI.Muted));
                var diff = (TextBlock)((StackPanel)name).Children[1];
                var time = UI.T("", 18, UI.Text, true);
                time.Margin = new Thickness(8, 0, 2, 0);
                var rm = UI.IconBtn("", "Xóa", delegate
                {
                    cfg.World.Remove(item);
                    SaveAndBuild();
                });
                var row = UI.Cols("*,auto,auto", name, rm, time);
                UI.RevealOnHover(row, rm);
                row.Background = System.Windows.Media.Brushes.Transparent;   // hover works on the gaps too
                worldList.Children.Add(new Border
                {
                    BorderBrush = UI.Line, BorderThickness = new Thickness(0, worldList.Children.Count == 0 ? 0 : 1, 0, 0),
                    Padding = new Thickness(0, 5, 0, 5), Child = row
                });
                rows.Add(new WorldRow { Tz = tz, Time = time, Diff = diff });
            }
            if (rows.Count == 0) worldList.Children.Add(UI.T("Chưa có thành phố nào.", 13, UI.Muted));
        }

        void AddCity()
        {
            TimeZoneInfo tz = zoneBox.SelectedItem as TimeZoneInfo;
            if (tz == null) { App.Notch.Flash("Chọn múi giờ trước", 2); return; }
            string label = labelBox.Text.Trim();
            if (label.Length == 0) label = tz.Id;
            cfg.World.Add(new City { Label = label, Zone = tz.Id });
            labelBox.Text = "";
            SaveAndBuild();
        }

        void SaveAndRefresh()
        {
            Store.Save("clock", cfg);
            Refresh();
        }

        void SaveAndBuild()
        {
            Store.Save("clock", cfg);
            BuildWorld();
            Refresh();
        }
    }
}
