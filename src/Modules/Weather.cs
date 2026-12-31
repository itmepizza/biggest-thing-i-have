using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Sill
{
    // Weather via Open-Meteo (no key). Last response is cached in Store so offline still shows old data.
    public class WeatherTool : Module
    {
        public class Data
        {
            public string City { get; set; }
            public double Lat { get; set; }
            public double Lon { get; set; }
            public bool F { get; set; }
            public string Cache { get; set; }
            public long Stamp { get; set; }
        }

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly FontFamily SymFont = new FontFamily("Segoe UI Symbol, Segoe UI");

        Data cfg = new Data();
        Border body;
        bool loading, offline, searching;
        int searchSeq;
        TextBox searchBox;
        StackPanel results;
        TextBlock searchStatus;

        public override string Title { get { return "Weather"; } }
        public override string Icon { get { return ""; } }
        public override string Subtitle { get { return cfg.City ?? ""; } }
        public override int Order { get { return 50; } }
        public override string Keywords { get { return "thời tiết dự báo nhiệt độ"; } }
        public override bool HomeEmpty { get { return cfg.City == null; } }

        public override void Start() { cfg = Store.Load<Data>("weather"); }

        public override FrameworkElement CreateView()
        {
            body = new Border { Margin = new Thickness(2) };
            return UI.Scroll(body);
        }

        public override void OnShow()
        {
            if (cfg.City == null) { ShowSearch(); return; }
            if (searching) return;
            Render();
            Refresh(false);
        }

        // ---------- helpers ----------
        static object G(Dictionary<string, object> d, string k)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v)) return v;
            return null;
        }
        static Dictionary<string, object> D(object o) { return o as Dictionary<string, object>; }
        static IList L(object o) { return o as IList; }
        static double N(object o)
        {
            if (o == null) return double.NaN;
            try { return Convert.ToDouble(o, Inv); } catch { return double.NaN; }
        }
        static double NI(IList l, int i)
        {
            if (l == null || i < 0 || i >= l.Count) return double.NaN;
            return N(l[i]);
        }
        static string SI(IList l, int i)
        {
            if (l == null || i < 0 || i >= l.Count) return null;
            return l[i] as string;
        }
        static string HM(string iso)
        {
            if (iso == null) return "--:--";
            int p = iso.IndexOf('T');
            return p >= 0 ? iso.Substring(p + 1) : iso;
        }

        string Tmp(double c)
        {
            if (double.IsNaN(c)) return "--°";
            double v = cfg.F ? c * 9.0 / 5.0 + 32.0 : c;
            return Math.Round(v).ToString("0", Inv) + "°";
        }

        static string Cond(int code)
        {
            switch (code)
            {
                case 0: return "Trời quang";
                case 1: return "Ít mây";
                case 2: return "Có mây";
                case 3: return "Nhiều mây";
                case 45: case 48: return "Sương mù";
                case 51: case 53: case 55: return "Mưa phùn";
                case 56: case 57: return "Mưa phùn lạnh";
                case 61: return "Mưa nhẹ";
                case 63: return "Mưa vừa";
                case 65: return "Mưa to";
                case 66: case 67: return "Mưa lạnh";
                case 71: case 73: case 75: return "Tuyết";
                case 77: return "Hạt tuyết";
                case 80: case 81: case 82: return "Mưa rào";
                case 85: case 86: return "Tuyết rào";
                case 95: return "Dông";
                case 96: case 99: return "Dông, mưa đá";
            }
            return "Không rõ";
        }

        static string Sym(int code)
        {
            if (code == 0 || code == 1) return "☀";
            if (code == 2 || code == 3) return "☁";
            if (code == 45 || code == 48) return "≋";
            if (code >= 51 && code <= 67) return "☂";
            if (code >= 71 && code <= 77) return "❄";
            if (code >= 80 && code <= 82) return "☂";
            if (code == 85 || code == 86) return "❄";
            if (code >= 95) return "⛈";
            return "☁";
        }

        static TextBlock SymT(int code, double size)
        {
            var t = UI.T(Sym(code), size, UI.Primary);
            t.FontFamily = SymFont;
            t.HorizontalAlignment = HorizontalAlignment.Center;
            return t;
        }

        static TextBlock Ctr(TextBlock t) { t.HorizontalAlignment = HorizontalAlignment.Center; return t; }

        Dictionary<string, object> ParseCache()
        {
            if (string.IsNullOrEmpty(cfg.Cache)) return null;
            try
            {
                var d = Store.Parse<Dictionary<string, object>>(cfg.Cache);
                if (D(G(d, "current")) == null) return null;
                return d;
            }
            catch (Exception e) { Store.Log(e); return null; }
        }

        // ---------- refresh ----------
        async void Refresh(bool force)
        {
            if (cfg.City == null || loading) return;
            bool fresh = cfg.Cache != null && cfg.Stamp > 0 &&
                (DateTime.Now - new DateTime(cfg.Stamp)).TotalMinutes < 20;
            if (fresh && !force) return;
            loading = true;
            string city = cfg.City;
            Render();
            try
            {
                string url = "https://api.open-meteo.com/v1/forecast?latitude=" + cfg.Lat.ToString("0.####", Inv) +
                    "&longitude=" + cfg.Lon.ToString("0.####", Inv) +
                    "&current=temperature_2m,apparent_temperature,relative_humidity_2m,wind_speed_10m,weather_code" +
                    "&hourly=temperature_2m,weather_code" +
                    "&daily=weather_code,temperature_2m_max,temperature_2m_min,uv_index_max,sunrise,sunset" +
                    "&forecast_days=5&timezone=auto";
                string s = await Net.Get(url);
                var d = Store.Parse<Dictionary<string, object>>(s);
                if (D(G(d, "current")) == null) throw new Exception("bad response");
                if (city == cfg.City)
                {
                    cfg.Cache = s;
                    cfg.Stamp = DateTime.Now.Ticks;
                    Store.Save("weather", cfg);
                    offline = false;
                }
            }
            catch (Exception e)
            {
                offline = true;
                Store.Log(e);
            }
            loading = false;
            if (!searching) Render();
        }

        // ---------- main view ----------
        void Render()
        {
            if (body == null || cfg.City == null || searching) return;
            var d = ParseCache();
            UIElement content;
            if (d == null)
            {
                if (loading) content = UI.CardBox(UI.T("Đang tải thời tiết…", 13, UI.Muted));
                else content = UI.CardBox(UI.Col(
                    UI.T(offline ? "Không có mạng và chưa có dữ liệu cũ." : "Chưa có dữ liệu.", 13, UI.Muted),
                    UI.Pad(UI.Btn("Thử lại", () => Refresh(true)), 0, 8)));
            }
            else
            {
                try { content = BuildForecast(d); }
                catch (Exception e)
                {
                    Store.Log(e);
                    content = UI.CardBox(UI.Col(UI.T("Dữ liệu lỗi.", 13, UI.Danger),
                        UI.Pad(UI.Btn("Tải lại", () => Refresh(true)), 0, 8)));
                }
            }
            body.Child = UI.Col(BuildHeader(d != null), content);
        }

        UIElement BuildHeader(bool hasData)
        {
            string st = loading ? "Đang tải…" : (offline && hasData ? "Đang dùng dữ liệu cũ" : "");
            var left = UI.Row(UI.T(cfg.City, 16, UI.Text, true),
                UI.Pad(UI.T(st, 12, offline ? UI.Accent : UI.Muted), 10));
            var c = UI.Btn("°C", () => SetUnit(false));
            var f = UI.Btn("°F", () => SetUnit(true));
            var unit = UI.Segment(c, f); UI.Mark(c, !cfg.F); UI.Mark(f, cfg.F);
            var change = UI.Ghost("Đổi thành phố", ShowSearch);
            change.Margin = new Thickness(8, 0, 0, 0);
            var rf = UI.IconBtn("", "Làm mới", () => Refresh(true));
            rf.Margin = new Thickness(4, 0, 0, 0);
            var right = UI.Row(change, rf, UI.Pad(unit, 8));
            var g = UI.Cols("*,auto", left, right);
            g.Margin = new Thickness(2, 0, 2, 8);
            return g;
        }

        void SetUnit(bool f)
        {
            cfg.F = f;
            Store.Save("weather", cfg);
            Render();
        }

        UIElement BuildForecast(Dictionary<string, object> d)
        {
            var cur = D(G(d, "current"));
            var hourly = D(G(d, "hourly"));
            var daily = D(G(d, "daily"));

            double t = N(G(cur, "temperature_2m"));
            double feels = N(G(cur, "apparent_temperature"));
            double hum = N(G(cur, "relative_humidity_2m"));
            double wind = N(G(cur, "wind_speed_10m"));
            int code = double.IsNaN(N(G(cur, "weather_code"))) ? -1 : (int)N(G(cur, "weather_code"));

            var dCode = L(G(daily, "weather_code"));
            var dMax = L(G(daily, "temperature_2m_max"));
            var dMin = L(G(daily, "temperature_2m_min"));
            var dUv = L(G(daily, "uv_index_max"));
            var dRise = L(G(daily, "sunrise"));
            var dSet = L(G(daily, "sunset"));
            var dTime = L(G(daily, "time"));

            // --- now card ---
            var big = UI.T(Tmp(t), 44, UI.Text, true);
            var nowTop = UI.Row(UI.Pad(SymT(code, 36), 0, 0, 10), big);
            string hl = "Cao " + Tmp(NI(dMax, 0)) + " · Thấp " + Tmp(NI(dMin, 0));
            string upd = cfg.Stamp > 0 ? "Cập nhật " + new DateTime(cfg.Stamp).ToString("HH:mm") : "";
            var nowCol = UI.Col(nowTop,
                UI.T(Cond(code), 15, UI.Primary, true),
                UI.Pad(UI.T(hl, 12), 0, 2),
                UI.T("Cảm giác như " + Tmp(feels), 12, UI.Muted),
                UI.T("Mặt trời mọc " + HM(SI(dRise, 0)) + " · lặn " + HM(SI(dSet, 0)), 12, UI.Muted),
                UI.T(upd, 11, UI.Muted));
            var nowCard = UI.CardBox(nowCol);
            nowCard.Margin = new Thickness(0, 0, 0, 8);

            // --- stats row ---
            string uv = double.IsNaN(NI(dUv, 0)) ? "--" : Math.Round(NI(dUv, 0)).ToString("0", Inv);
            string hs = double.IsNaN(hum) ? "--" : Math.Round(hum).ToString("0", Inv) + "%";
            string ws = double.IsNaN(wind) ? "--" : Math.Round(wind).ToString("0", Inv) + " km/h";
            var stats = UI.CardBox(UI.Cols("*,*,*", Stat("Độ ẩm", hs), Stat("Gió", ws), Stat("UV", uv)));

            var left = UI.Col(nowCard, stats);
            left.Width = 250;

            // --- hourly card ---
            var hCard = UI.CardBox(BuildHourly(hourly, cur), "6 giờ tới");
            hCard.Margin = new Thickness(0, 0, 0, 8);

            // --- daily card ---
            var dCard = UI.CardBox(BuildDaily(dTime, dCode, dMin, dMax), "5 ngày");

            var right = UI.Col(hCard, dCard);
            var g = UI.Cols("auto,*", left, UI.Pad(right, 8));
            return g;
        }

        static UIElement Stat(string label, string value)
        {
            var c = UI.Col(Ctr(UI.T(label, 11, UI.Muted)), Ctr(UI.T(value, 14, UI.Text, true)));
            return c;
        }

        UIElement BuildHourly(Dictionary<string, object> hourly, Dictionary<string, object> cur)
        {
            var times = L(G(hourly, "time"));
            var temps = L(G(hourly, "temperature_2m"));
            var codes = L(G(hourly, "weather_code"));
            string now = G(cur, "time") as string;
            if (times == null || temps == null || now == null) return UI.T("Không có dữ liệu theo giờ.", 12, UI.Muted);

            int start = -1;
            for (int i = 0; i < times.Count; i++)
            {
                string ts = times[i] as string;
                if (ts != null && string.CompareOrdinal(ts, now) >= 0) { start = i; break; }
            }
            if (start < 0) return UI.T("Không có dữ liệu theo giờ.", 12, UI.Muted);

            var vals = new List<double>();
            var idx = new List<int>();
            for (int i = start; i < times.Count && idx.Count < 6; i++)
            {
                vals.Add(NI(temps, i));
                idx.Add(i);
            }
            if (idx.Count == 0) return UI.T("Không có dữ liệu theo giờ.", 12, UI.Muted);

            double mn = double.MaxValue, mx = double.MinValue;
            foreach (var v in vals)
            {
                if (double.IsNaN(v)) continue;
                if (v < mn) mn = v;
                if (v > mx) mx = v;
            }
            double range = mx - mn;
            const double cellW = 60, h = 40;
            var cv = new Canvas { Width = cellW * 6, Height = h, HorizontalAlignment = HorizontalAlignment.Left };
            var pl = new Polyline
            {
                Stroke = UI.Primary, StrokeThickness = 2,
                StrokeLineJoin = PenLineJoin.Round
            };
            var cells = new UIElement[6];
            for (int i = 0; i < idx.Count; i++)
            {
                double v = vals[i];
                double y = (range <= 0 || double.IsNaN(v)) ? h / 2 : 6 + (mx - v) / range * (h - 12);
                pl.Points.Add(new Point((i + 0.5) * cellW, y));
                string ts = SI(times, idx[i]);
                string hh = ts != null && ts.Length >= 13 ? ts.Substring(11, 2) + "h" : "";
                int c = double.IsNaN(NI(codes, idx[i])) ? -1 : (int)NI(codes, idx[i]);
                cells[i] = UI.Col(Ctr(UI.T(hh, 11, UI.Muted)), SymT(c, 16), Ctr(UI.T(Tmp(v), 13)));
            }
            cv.Children.Add(pl);
            var grid = UI.Cols("*,*,*,*,*,*", cells);
            grid.Width = cellW * 6;
            grid.HorizontalAlignment = HorizontalAlignment.Left;
            return UI.Col(cv, grid);
        }

        UIElement BuildDaily(IList dTime, IList dCode, IList dMin, IList dMax)
        {
            if (dMin == null || dMax == null) return UI.T("Không có dữ liệu.", 12, UI.Muted);
            int n = Math.Min(5, Math.Min(dMin.Count, dMax.Count));
            double gmin = double.MaxValue, gmax = double.MinValue;
            for (int i = 0; i < n; i++)
            {
                double a = NI(dMin, i), b = NI(dMax, i);
                if (!double.IsNaN(a) && a < gmin) gmin = a;
                if (!double.IsNaN(b) && b > gmax) gmax = b;
            }
            if (gmin > gmax) return UI.T("Không có dữ liệu.", 12, UI.Muted);
            double span = Math.Max(gmax - gmin, 0.1);
            var col = new StackPanel();
            string[] dn = { "CN", "T2", "T3", "T4", "T5", "T6", "T7" };
            for (int i = 0; i < n; i++)
            {
                string name = i == 0 ? "Hôm nay" : "";
                if (i > 0)
                {
                    DateTime dt;
                    if (DateTime.TryParseExact(SI(dTime, i), "yyyy-MM-dd", Inv, DateTimeStyles.None, out dt))
                        name = dn[(int)dt.DayOfWeek];
                }
                double a = NI(dMin, i), b = NI(dMax, i);
                int c = double.IsNaN(NI(dCode, i)) ? -1 : (int)NI(dCode, i);
                var bar = new Grid { Height = 6, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
                double lo = double.IsNaN(a) ? 0 : a - gmin, w = double.IsNaN(a) || double.IsNaN(b) ? 0 : Math.Max(b - a, 0.1);
                double hi = Math.Max(span - lo - w, 0);
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(lo, 0.0001), GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(w, 0.0001), GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Max(hi, 0.0001), GridUnitType.Star) });
                var track = new Border { Background = UI.Card2, CornerRadius = new CornerRadius(3) };
                Grid.SetColumnSpan(track, 3);
                var fill = new Border { Background = UI.Primary, CornerRadius = new CornerRadius(3) };
                Grid.SetColumn(fill, 1);
                bar.Children.Add(track); bar.Children.Add(fill);
                var row = UI.Cols("60,26,40,*,40", UI.T(name, 12, UI.Muted), SymT(c, 14),
                    UI.T(Tmp(a), 12, UI.Muted), bar, UI.T(Tmp(b), 12));
                row.Margin = new Thickness(0, 2, 0, 2);
                col.Children.Add(row);
            }
            return col;
        }

        // ---------- city search ----------
        void ShowSearch()
        {
            if (body == null) return;
            searching = true;
            searchBox = UI.Input("Nhập thành phố");
            searchBox.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) Search(); };
            searchBox.Loaded += delegate { searchBox.Focus(); };
            searchStatus = UI.T("", 12, UI.Muted);
            searchStatus.Margin = new Thickness(0, 8, 0, 4);
            results = new StackPanel();
            var go = UI.Btn("Tìm", Search, true);
            go.Margin = new Thickness(8, 0, 0, 0);
            var line = UI.Cols("*,auto,auto", searchBox, go);
            if (cfg.City != null)
            {
                var cancel = UI.Btn("Hủy", delegate { searching = false; Render(); Refresh(false); });
                cancel.Margin = new Thickness(8, 0, 0, 0);
                Grid.SetColumn(cancel, 2);
                line.Children.Add(cancel);
            }
            var inner = UI.Col(UI.T("Chọn thành phố", 15, UI.Text, true), UI.Pad(line, 0, 8), searchStatus, results);
            inner.Width = 400;
            inner.Margin = new Thickness(0, 28, 0, 0);
            inner.HorizontalAlignment = HorizontalAlignment.Center;
            body.Child = UI.Scroll(inner);
        }

        async void Search()
        {
            string q = searchBox.Text.Trim();
            if (q.Length == 0) return;
            int seq = ++searchSeq;
            results.Children.Clear();
            searchStatus.Text = "Đang tìm…";
            searchStatus.Foreground = UI.Muted;
            try
            {
                string s = await Net.Get("https://geocoding-api.open-meteo.com/v1/search?name=" +
                    Uri.EscapeDataString(q) + "&count=5&language=vi");
                if (seq != searchSeq) return;
                var d = Store.Parse<Dictionary<string, object>>(s);
                var list = L(G(d, "results"));
                if (list == null || list.Count == 0) { searchStatus.Text = "Không tìm thấy thành phố."; return; }
                searchStatus.Text = "Chọn một kết quả:";
                for (int i = 0; i < list.Count; i++)
                {
                    var r = D(list[i]);
                    if (r == null) continue;
                    string name = G(r, "name") as string ?? "";
                    string admin = G(r, "admin1") as string;
                    string country = G(r, "country") as string;
                    double lat = N(G(r, "latitude")), lon = N(G(r, "longitude"));
                    if (double.IsNaN(lat) || double.IsNaN(lon)) continue;
                    string label = name;
                    if (!string.IsNullOrEmpty(admin) && admin != name) label += ", " + admin;
                    if (!string.IsNullOrEmpty(country)) label += ", " + country;
                    string cityName = name;
                    var b = UI.Btn(label, delegate { Pick(cityName, lat, lon); });
                    b.HorizontalContentAlignment = HorizontalAlignment.Left;
                    b.Margin = new Thickness(0, 2, 0, 2);
                    results.Children.Add(b);
                }
            }
            catch (Exception e)
            {
                if (seq != searchSeq) return;
                Store.Log(e);
                searchStatus.Text = "Không có mạng hoặc tìm kiếm lỗi. Thử lại.";
                searchStatus.Foreground = UI.Danger;
            }
        }

        void Pick(string name, double lat, double lon)
        {
            cfg.City = name; cfg.Lat = lat; cfg.Lon = lon;
            cfg.Cache = null; cfg.Stamp = 0;
            offline = false; searching = false;
            Store.Save("weather", cfg);
            Render();
            Refresh(true);
        }

        // ---------- home tile ----------
        public override FrameworkElement HomeTile()
        {
            if (cfg.City == null) return UI.Col(UI.T("Chưa chọn thành phố", 13, UI.Muted));
            var d = ParseCache();
            if (d == null) return UI.Col(UI.T(cfg.City, 14, UI.Text, true), UI.T("Mở tab để tải", 12, UI.Muted));
            var cur = D(G(d, "current"));
            double t = N(G(cur, "temperature_2m"));
            double cn = N(G(cur, "weather_code"));
            int code = double.IsNaN(cn) ? -1 : (int)cn;
            return UI.Col(
                UI.Row(UI.Pad(SymT(code, 24), 0, 0, 8), UI.T(Tmp(t), 30, UI.Text, true)),
                UI.T(Cond(code), 13, UI.Primary),
                UI.T(cfg.City, 12, UI.Muted));
        }
    }
}
