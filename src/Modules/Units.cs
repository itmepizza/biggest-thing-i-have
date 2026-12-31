using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Sill
{
    // Units: converter for 8 categories. Currency rates come from open.er-api.com and are cached for 12 hours.
    public class UnitsTool : Module
    {
        class Cat
        {
            public string Name;
            public string[] Units;
            public bool Currency;
            public Func<string, double, double> ToBase;    // value in unit -> base unit
            public Func<string, double, double> FromBase;  // base unit -> value in unit
        }

        // Persisted as Store "rates".
        public class RatesCache
        {
            public long Ticks { get; set; }
            public Dictionary<string, double> Rates { get; set; }
        }

        // Persisted as Store "units".
        public class UnitsData
        {
            public List<string> History { get; set; }
            public UnitsData() { History = new List<string>(); }
        }

        const string RatesUrl = "https://open.er-api.com/v6/latest/USD";

        static readonly string[] LenU = { "m", "km", "cm", "mm", "in", "ft", "mi" };
        static readonly double[] LenF = { 1, 1000, 0.01, 0.001, 0.0254, 0.3048, 1609.344 };
        static readonly string[] MassU = { "mg", "g", "kg", "t", "lb", "oz" };
        static readonly double[] MassF = { 0.000001, 0.001, 1, 1000, 0.45359237, 0.028349523125 };
        static readonly string[] TempU = { "C", "F", "K" };
        static readonly string[] DataU = { "B", "KB", "MB", "GB", "TB" };
        static readonly double[] DataF = { 1.0, 1024.0, 1024.0 * 1024, 1024.0 * 1024 * 1024, 1024.0 * 1024 * 1024 * 1024 };
        static readonly string[] VolU = { "ml", "L", "m3", "gal" };
        static readonly double[] VolF = { 0.001, 1, 1000, 3.785411784 };
        static readonly string[] SpeedU = { "m/s", "km/h", "mph", "kn" };
        static readonly double[] SpeedF = { 1, 1000.0 / 3600, 0.44704, 0.514444 };
        static readonly string[] TimeU = { "ms", "giây", "phút", "giờ", "ngày", "tuần" };
        static readonly double[] TimeF = { 0.001, 1, 60, 3600, 86400, 604800 };
        static readonly string[] CurU = { "USD", "VND", "EUR", "GBP", "JPY", "INR", "CNY", "KRW", "THB", "SGD", "AUD" };

        readonly Cat[] cats;
        Cat cat;
        Dictionary<string, double> rates;
        bool loadingRates;
        string staleNote;
        bool busy;
        UnitsData data;

        ListBox catList;
        TextBox input;
        ComboBox fromBox, toBox;
        TextBlock result, status, history;
        StackPanel others;

        public override string Title { get { return "Units"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 100; } }

        public UnitsTool()
        {
            cats = new Cat[]
            {
                Linear("Độ dài", LenU, LenF),
                Linear("Khối lượng", MassU, MassF),
                new Cat { Name = "Nhiệt độ", Units = TempU, ToBase = TempToBase, FromBase = TempFromBase },
                Linear("Dữ liệu", DataU, DataF),
                Linear("Thể tích", VolU, VolF),
                Linear("Tốc độ", SpeedU, SpeedF),
                Linear("Thời gian", TimeU, TimeF),
                new Cat
                {
                    Name = "Tiền tệ", Units = CurU, Currency = true,
                    ToBase = (u, v) => v / Rate(u),
                    FromBase = (u, b) => b * Rate(u)
                }
            };
        }

        #if DEBUG
        static UnitsTool() { SelfCheck(); }
        #endif

        public override FrameworkElement CreateView()
        {
            data = Store.Load<UnitsData>("units");
            if (data.History == null) data.History = new List<string>();

            var names = new string[cats.Length];
            for (int i = 0; i < cats.Length; i++) names[i] = cats[i].Name;
            catList = new ListBox { ItemsSource = names, SelectedIndex = 0 };
            catList.SelectionChanged += delegate { if (catList.SelectedIndex >= 0) SelectCat(catList.SelectedIndex); };

            input = UI.Input("Nhập số");
            input.FontSize = 16;
            input.TextChanged += delegate { Refresh(); };
            input.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) Commit(); };
            input.LostKeyboardFocus += delegate { Commit(); };

            fromBox = Combo();
            toBox = Combo();
            fromBox.SelectionChanged += delegate { if (!busy) { Refresh(); Commit(); } };
            toBox.SelectionChanged += delegate { if (!busy) { Refresh(); Commit(); } };

            result = UI.T("", 24, UI.Primary, true);
            status = UI.T("", 12, UI.Muted);
            history = UI.T("", 11, UI.Muted);
            others = UI.Row();

            var swap = UI.IconBtn("", "Đổi chiều", Swap);
            swap.HorizontalAlignment = HorizontalAlignment.Left;
            var copy = UI.Btn("Chép", CopyResult);
            copy.MinWidth = 70;

            var rowFrom = UI.Cols("44,*,150,76", UI.T("Từ", 13, UI.Muted), input, fromBox, null);
            var rowSwap = UI.Cols("44,*,150,76", null, swap, null, null);
            var rowTo = UI.Cols("44,*,150,76", UI.T("Sang", 13, UI.Muted), result, toBox, copy);

            var right = UI.CardBox(UI.Scroll(UI.Col(
                rowFrom,
                rowSwap,
                rowTo,
                UI.Pad(others, 0, 8, 0, 0),
                UI.Pad(status, 0, 4, 0, 0),
                UI.Pad(history, 0, 10, 0, 0))), "Đổi đơn vị");

            var left = UI.CardBox(catList, "Loại");
            left.Margin = new Thickness(0, 0, 8, 0);

            DrawHistory();
            SelectCat(0);
            return UI.Cols("170,*", left, right);
        }

        static ComboBox Combo()
        {
            return new ComboBox
            {
                Background = UI.Card2, Foreground = UI.Text, BorderBrush = UI.Line,
                Padding = new Thickness(6, 4, 6, 4), VerticalContentAlignment = VerticalAlignment.Center
            };
        }

        static Cat Linear(string name, string[] units, double[] f)
        {
            return new Cat
            {
                Name = name, Units = units,
                ToBase = (u, v) => v * f[Array.IndexOf(units, u)],
                FromBase = (u, b) => b / f[Array.IndexOf(units, u)]
            };
        }

        static double TempToBase(string u, double v)
        {
            if (u == "F") return (v - 32) * 5 / 9 + 273.15;
            if (u == "K") return v;
            return v + 273.15;
        }

        static double TempFromBase(string u, double k)
        {
            if (u == "F") return (k - 273.15) * 9 / 5 + 32;
            if (u == "K") return k;
            return k - 273.15;
        }

        // Currency rates are quoted per 1 USD, so USD is the base.
        double Rate(string code)
        {
            if (code == "USD") return 1;
            return rates[code];
        }

        void SelectCat(int i)
        {
            cat = cats[i];
            busy = true;
            fromBox.ItemsSource = cat.Units;
            toBox.ItemsSource = cat.Units;
            fromBox.SelectedIndex = 0;
            toBox.SelectedIndex = cat.Units.Length > 1 ? 1 : 0;
            busy = false;
            if (cat.Currency) LoadRates();
            Refresh();
        }

        void Refresh()
        {
            if (cat == null || fromBox == null) return;
            string from = fromBox.SelectedItem as string;
            string to = toBox.SelectedItem as string;
            if (from == null || to == null) return;

            if (cat.Currency && rates == null)
            {
                result.Text = "";
                others.Children.Clear();
                ShowStatus(loadingRates ? "Đang lấy tỷ giá..." : "Cần mạng để lấy tỷ giá", false);
                return;
            }

            string raw = input.Text.Trim();
            if (raw.Length == 0)
            {
                result.Text = "";
                others.Children.Clear();
                ShowStatus(CurrentNote(), false);
                return;
            }

            double v;
            if (!TryNum(raw, out v))
            {
                result.Text = "";
                others.Children.Clear();
                ShowStatus("Số không hợp lệ", true);
                return;
            }

            try
            {
                double o = cat.FromBase(to, cat.ToBase(from, v));
                result.Text = Fmt(o);
                others.Children.Clear();
                int n = 0;
                foreach (string u in cat.Units)
                {
                    if (u == from || u == to) continue;
                    if (n >= 3) break;
                    n++;
                    double val = cat.FromBase(u, cat.ToBase(from, v));
                    others.Children.Add(UI.Pad(UI.T(u + ":  " + Fmt(val), 13, UI.Text), 0, 0, 16, 0));
                }
                ShowStatus(CurrentNote(), false);
            }
            catch (Exception e)
            {
                Store.Log(e);
                result.Text = "";
                others.Children.Clear();
                ShowStatus("Không đổi được", true);
            }
        }

        string CurrentNote()
        {
            return cat != null && cat.Currency && staleNote != null ? staleNote : "";
        }

        void ShowStatus(string text, bool bad)
        {
            status.Text = text;
            status.Foreground = bad ? UI.Danger : UI.Muted;
        }

        // Loads rates once per session: from the 12 h cache, else from the network, else from an old cache.
        async void LoadRates()
        {
            if (loadingRates || rates != null) return;
            loadingRates = true;
            Refresh();

            staleNote = null;
            RatesCache cache = Store.Load<RatesCache>("rates");
            bool hasCache = cache.Rates != null && cache.Rates.Count > 0;
            DateTime fetched = hasCache ? new DateTime(cache.Ticks, DateTimeKind.Utc) : DateTime.MinValue;

            if (hasCache && DateTime.UtcNow - fetched < TimeSpan.FromHours(12))
            {
                rates = cache.Rates;
            }
            else
            {
                try
                {
                    string json = await Net.Get(RatesUrl);
                    var root = Store.Parse<Dictionary<string, object>>(json);
                    var raw = root["rates"] as IDictionary<string, object>;
                    var fresh = new Dictionary<string, double>();
                    foreach (var kv in raw) fresh[kv.Key] = Convert.ToDouble(kv.Value, CultureInfo.InvariantCulture);
                    if (fresh.Count == 0) throw new InvalidOperationException("empty rates");
                    rates = fresh;
                    Store.Save("rates", new RatesCache { Ticks = DateTime.UtcNow.Ticks, Rates = fresh });
                }
                catch (Exception e)
                {
                    if (hasCache)
                    {
                        rates = cache.Rates;
                        staleNote = "Tỷ giá cũ: " + fetched.ToLocalTime().ToString("dd/MM/yyyy");
                    }
                    else Store.Log(e);
                }
            }

            loadingRates = false;
            Refresh();
        }

        void Commit()
        {
            if (busy || cat == null || result == null) return;
            string raw = input.Text.Trim();
            double tmp;
            if (raw.Length == 0 || result.Text.Length == 0 || !TryNum(raw, out tmp)) return;
            string from = fromBox.SelectedItem as string;
            string to = toBox.SelectedItem as string;
            string entry = raw + " " + from + " = " + result.Text + " " + to;
            data.History.Remove(entry);
            data.History.Insert(0, entry);
            while (data.History.Count > 5) data.History.RemoveAt(data.History.Count - 1);
            Store.Save("units", data);
            DrawHistory();
        }

        void DrawHistory()
        {
            history.Text = data.History.Count == 0 ? "" : "Gần đây:  " + string.Join("   ·   ", data.History.ToArray());
        }

        void Swap()
        {
            string r = result.Text;
            busy = true;
            int a = fromBox.SelectedIndex;
            fromBox.SelectedIndex = toBox.SelectedIndex;
            toBox.SelectedIndex = a;
            if (r.Length > 0) input.Text = r;
            busy = false;
            Refresh();
            Commit();
        }

        void CopyResult()
        {
            if (result.Text.Length == 0) return;
            try
            {
                Clipboard.SetText(result.Text);
                Commit();
                App.Notch.Flash("Đã chép", 2);
            }
            catch (Exception e) { Store.Log(e); }
        }

        // Accepts both 1.234.567,89 and 1,234,567.89. Returns null when the separators make no sense.
        // A single separator is always the decimal point: Swap() feeds results such as "0.125" back into the input.
        static string NormalizeNum(string s)
        {
            int dot = s.LastIndexOf('.'), comma = s.LastIndexOf(',');
            char group;
            if (dot >= 0 && comma >= 0) group = dot > comma ? ',' : '.';   // the last one is the decimal point
            else if (dot != s.IndexOf('.')) group = '.';
            else if (comma != s.IndexOf(',')) group = ',';
            else return s.Replace(',', '.');

            char dec = group == '.' ? ',' : '.';
            int cut = s.IndexOf(dec);
            string whole = cut < 0 ? s : s.Substring(0, cut);
            string frac = cut < 0 ? "" : s.Substring(cut + 1);
            if (frac.IndexOf(group) >= 0 || frac.IndexOf(dec) >= 0) return null;

            string[] parts = whole.Split(group);
            int lead = parts[0].TrimStart('-', '+').Length;
            if (lead < 1 || lead > 3) return null;
            for (int i = 1; i < parts.Length; i++) if (parts[i].Length != 3) return null;
            return string.Concat(parts) + (cut < 0 ? "" : "." + frac);
        }

        static bool TryNum(string text, out double v)
        {
            v = 0;
            string s = NormalizeNum((text ?? "").Trim().Replace(" ", ""));
            if (s == null || !double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return false;
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        // Up to 6 significant digits, no grouping, no trailing zeros.
        static string Fmt(double v)
        {
            double a = Math.Abs(v);
            if (a == 0) return "0";
            if (a >= 1e-6 && a < 1e15)
            {
                int e = (int)Math.Floor(Math.Log10(a));
                int dec = Math.Min(15, Math.Max(0, 5 - e));
                string pattern = dec == 0 ? "0" : "0." + new string('#', dec);
                return Math.Round(v, dec).ToString(pattern, CultureInfo.InvariantCulture);
            }
            return v.ToString("G6", CultureInfo.InvariantCulture);
        }

        static double Conv(Cat c, string from, string to, double v)
        {
            return c.FromBase(to, c.ToBase(from, v));
        }

        static bool Near(double a, double b)
        {
            return Math.Abs(a - b) < 1e-6 * Math.Max(1, Math.Abs(b));
        }

        // Debug-only sanity checks for the conversion formulas.
        static void SelfCheck()
        {
            Cat len = Linear("", LenU, LenF);
            System.Diagnostics.Debug.Assert(Near(Conv(len, "km", "m", 1), 1000), "1 km = 1000 m");

            Cat temp = new Cat { Units = TempU, ToBase = TempToBase, FromBase = TempFromBase };
            System.Diagnostics.Debug.Assert(Near(Conv(temp, "C", "F", 100), 212), "100 C = 212 F");
            System.Diagnostics.Debug.Assert(Near(Conv(temp, "C", "K", 0), 273.15), "0 C = 273.15 K");

            Cat data = Linear("", DataU, DataF);
            System.Diagnostics.Debug.Assert(Near(Conv(data, "GB", "MB", 1), 1024), "1 GB = 1024 MB");
        }
    }
}
