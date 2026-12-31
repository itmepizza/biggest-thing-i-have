using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Sill
{
    public class SettingsTool : Module
    {
        public class Data
        {
            public List<string> Off = new List<string>();
            public List<string> Pinned = DefaultPinned();   // tools on the top bar; Home is always there
            public string Accent = "teal";
            public string Motion = "balanced";
            public string Hotkey = Sill.Hotkey.Default;
            public int ClipMaxItems = 200;
            public int ClipMaxDays = 14;
            public bool ClipPaused = false;
            public List<string> ClipExclude = DefaultExcludes();
        }

        const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        static readonly string Exe = Assembly.GetExecutingAssembly().Location;
        static Data current;

        static readonly string[] CatKeys = { "general", "notch", "appearance", "clipboard", "modules", "about" };
        static readonly string[] CatLabels = { "Chung", "Notch", "Giao diện", "Clipboard", "Module", "Giới thiệu" };

        public static event Action Changed;

        public static Data Current
        {
            get
            {
                if (current == null) Load();
                return current;
            }
        }

        public const int MaxPinned = 5;

        static List<string> DefaultPinned() { return new List<string> { "Music", "Timers", "Clipboard", "Notes" }; }

        public static bool IsPinned(string title) { return Current.Pinned.Contains(title); }

        // false = the bar is full
        public static bool TogglePinned(string title)
        {
            if (!Current.Pinned.Remove(title))
            {
                if (Current.Pinned.Count >= MaxPinned) return false;
                Current.Pinned.Add(title);
            }
            Save();
            return true;
        }

        static List<string> DefaultExcludes()
        {
            return new List<string> { "password", "passwd", "mật khẩu" };
        }

        // null/empty on a new Data is distinguishable from a deliberately cleared list saved as [].
        static List<string> CleanKeywords(List<string> input)
        {
            var result = new List<string>();
            if (input == null) return DefaultExcludes();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in input)
            {
                if (raw == null) continue;
                var k = raw.Trim();
                if (k.Length == 0 || !seen.Add(k)) continue;
                result.Add(k);
            }
            return result;
        }

        public static Data Load()
        {
            var d = Store.Load<Data>("settings");
            if (d.Off == null) d.Off = new List<string>();
            d.Off = CleanTitles(d.Off);
            d.Pinned = d.Pinned == null ? DefaultPinned() : CleanTitles(d.Pinned).Take(MaxPinned).ToList();
            d.Accent = UI.NormalizeAccent(d.Accent);
            d.Motion = UI.NormalizeMotion(d.Motion);
            string canon;
            if (!Hotkey.TryNormalize(d.Hotkey, out canon)) canon = Hotkey.Default;
            d.Hotkey = canon;
            if (d.ClipMaxItems <= 0) d.ClipMaxItems = 200;
            if (d.ClipMaxItems < 10) d.ClipMaxItems = 10;
            if (d.ClipMaxItems > 2000) d.ClipMaxItems = 2000;
            if (d.ClipMaxDays <= 0) d.ClipMaxDays = 14;
            if (d.ClipMaxDays < 1) d.ClipMaxDays = 1;
            if (d.ClipMaxDays > 365) d.ClipMaxDays = 365;
            d.ClipExclude = CleanKeywords(d.ClipExclude);
            current = d;
            return d;
        }

        static List<string> CleanTitles(List<string> input)
        {
            var result = new List<string>();
            if (input == null) return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in input)
            {
                if (raw == null) continue;
                var t = raw.Trim();
                if (t.Length == 0 || !seen.Add(t)) continue;
                result.Add(t);
            }
            return result;
        }

        public static void Save()
        {
            var d = Current;
            d.Off = CleanTitles(d.Off);
            d.ClipExclude = CleanKeywords(d.ClipExclude);
            Store.Save("settings", d);
            RaiseChanged();
        }

        static void RaiseChanged()
        {
            var h = Changed;
            if (h == null) return;
            foreach (Action a in h.GetInvocationList())
            {
                try { a(); } catch (Exception e) { Store.Log(e); }
            }
        }

        public static void ResetAll()
        {
            var d = new Data();
            string prevHotkey = Current.Hotkey;
            current = d;
            UI.SetAccent(d.Accent);
            UI.SetMotion(d.Motion);
            if (App.Notch != null && !App.Notch.SetHotkey(d.Hotkey)) d.Hotkey = prevHotkey;
            Store.Save("settings", d);
            RaiseChanged();
        }

        public static bool NeedsRestart
        {
            get
            {
                if (App.Modules == null || App.AllTitles == null) return false;
                var off = Current.Off ?? new List<string>();
                foreach (var t in App.AllTitles)
                {
                    if (t == "Home" || t == "Settings") continue;
                    bool running = false;
                    foreach (var m in App.Modules) if (m.Title == t) { running = true; break; }
                    bool enabled = !off.Contains(t);
                    if (enabled != running) return true;
                }
                return false;
            }
        }

        public override string Title { get { return "Settings"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 999; } }
        public override string Keywords { get { return "cài đặt tùy chỉnh màu phím tắt"; } }

        // ---------- view state ----------

        class Entry
        {
            public string Category, Label, Desc, Keywords;
            public bool Whole;                      // control already contains its label (module checkbox)
            public Func<FrameworkElement> Build;
        }

        string category = "general";
        List<Entry> entries = new List<Entry>();
        StackPanel nav;
        readonly List<Button> navBtns = new List<Button>();
        TextBox search;
        ContentControl pageHost;
        Button restartBtn;
        Action cancelCapture;

        public override FrameworkElement CreateView()
        {
            BuildEntries();

            nav = new StackPanel();
            for (int i = 0; i < CatKeys.Length; i++)
            {
                var key = CatKeys[i];
                var b = UI.Btn(CatLabels[i], null);
                b.Margin = new Thickness(0, 0, 0, 2);
                b.HorizontalContentAlignment = HorizontalAlignment.Left;
                b.Tag = key;
                b.Click += delegate
                {
                    category = key;
                    if (search != null && search.Text.Length > 0) search.Text = "";
                    else RenderCurrent();
                    UpdateNav();
                };
                navBtns.Add(b);
                nav.Children.Add(b);
            }

            restartBtn = UI.Btn("Mở lại app", delegate { Restart(); }, true);
            restartBtn.Margin = new Thickness(0, 8, 0, 0);
            restartBtn.Padding = new Thickness(6, 5, 6, 5);
            restartBtn.FontSize = 11;
            restartBtn.HorizontalAlignment = HorizontalAlignment.Stretch;
            restartBtn.ToolTip = "Cần mở lại để tắt/bật module";
            nav.Children.Add(restartBtn);

            var navWrap = new Border { Child = nav, Margin = new Thickness(0, 0, 10, 0) };

            search = UI.Input("Tìm cài đặt...");
            search.Margin = new Thickness(0, 0, 0, 8);
            System.Windows.Automation.AutomationProperties.SetName(search, "Tìm cài đặt");
            search.TextChanged += delegate { RenderCurrent(); UpdateNav(); };

            pageHost = new ContentControl();
            var right = UI.Rows("auto,*", search, pageHost);
            var root = UI.Cols("146,*", navWrap, right);
            RenderCurrent();
            UpdateNav();
            return root;
        }

        public override void OnShow()
        {
            UpdateRestart();
        }

        public override void OnHide()
        {
            if (cancelCapture != null)
            {
                var c = cancelCapture;
                cancelCapture = null;
                try { c(); } catch (Exception e) { Store.Log(e); }
            }
            if (App.Notch != null) App.Notch.SuppressEscape = false;
        }

        void Restart()
        {
            Process.Start(Exe);
            Application.Current.Shutdown();
        }

        void UpdateRestart()
        {
            if (restartBtn != null) restartBtn.Visibility = NeedsRestart ? Visibility.Visible : Visibility.Collapsed;
        }

        void UpdateNav()
        {
            if (search == null) return;
            bool searching = search.Text.Trim().Length > 0;
            for (int i = 0; i < navBtns.Count; i++)
            {
                bool on = !searching && (string)navBtns[i].Tag == category;
                navBtns[i].Background = on ? UI.Card2 : Brushes.Transparent;
                navBtns[i].Foreground = on ? UI.Text : UI.Muted;
            }
            UpdateRestart();
        }

        // ---------- entries ----------

        void BuildEntries()
        {
            entries = new List<Entry>();
            Add("general", "Khởi động cùng Windows", "Mở Sill khi đăng nhập Windows.", "startup autostart khoi dong windows", BuildStartup);
            Add("general", "Thư mục dữ liệu", "Mọi dữ liệu nằm trên máy này, không đồng bộ đám mây.", "data folder thu muc du lieu", delegate
            {
                return UI.Btn("Mở thư mục", delegate { try { Process.Start(Store.Dir); } catch (Exception e) { Store.Log(e); } });
            });

            Add("notch", "Phím tắt mở nhanh", "Bấm để ghi tổ hợp phím mới. Cần ít nhất một phím Ctrl / Alt / Shift / Win.", "hotkey shortcut phim tat mo nhanh", BuildHotkey);
            Add("notch", "Thao tác nhanh", "Esc hoặc rời chuột để đóng. Rê thanh trên cùng để mở pill.", "esc dong bang mo bang mep tren close", null);

            Add("appearance", "Màu nhấn", "Đổi màu nút và điểm nhấn ngay lập tức.", "accent color mau nhan giao dien theme", BuildAccent);
            Add("appearance", "Tốc độ chuyển động", "Tốc độ bung, thu pill và mở bảng.", "motion animation chuyen dong toc do", BuildMotion);

            Add("clipboard", "Tạm dừng ghi clipboard", "Không lưu clip mới; lịch sử cũ vẫn xem và chép được.", "clipboard pause tam dung ghi privacy", BuildClipPaused);
            Add("clipboard", "Số mục tối đa", "Mục chưa ghim được giữ tối đa (10–2000).", "clipboard max items so muc toi da retention", BuildClipItems);
            Add("clipboard", "Số ngày lưu", "Tự xóa clip chưa ghim sau số ngày này (1–365).", "clipboard days ngay retention", BuildClipDays);
            Add("clipboard", "Từ khóa loại trừ", "Mỗi dòng một từ khóa; clip mới chứa từ khóa sẽ bị bỏ qua (không phân biệt hoa thường).", "clipboard exclude keywords tu khoa loai tru privacy password", BuildClipExclude);
            Add("clipboard", "Xóa mục chưa ghim", "Giữ lại các mục đã ghim. Bấm hai lần để xác nhận.", "clipboard clear xoa muc chua ghim", BuildClipClear);

            if (App.AllTitles != null)
            {
                foreach (var t in App.AllTitles)
                {
                    if (t == "Home" || t == Title) continue;
                    var title = t;
                    entries.Add(new Entry
                    {
                        Category = "modules", Label = title, Desc = "", Whole = true,
                        Keywords = "module cong cu " + title,
                        Build = delegate { return BuildModuleCheck(title); }
                    });
                }
            }

            Add("about", "Khôi phục mặc định", "Đặt lại giao diện, phím tắt, clipboard và bật lại mọi module. Không xóa lịch sử clipboard.", "reset default khoi phuc mac dinh", BuildReset);
            Add("about", "Về Sill", "Notch gọn cho Windows. Không tài khoản, không đám mây.", "about version phien ban sill", BuildAbout);
        }

        FrameworkElement BuildAbout()
        {
            var logo = UI.Logo(34);
            logo.Margin = new Thickness(6, 0, 2, 0);
            return logo;
        }

        void Add(string cat, string label, string desc, string keywords, Func<FrameworkElement> build)
        {
            entries.Add(new Entry { Category = cat, Label = label, Desc = desc, Keywords = keywords, Build = build });
        }

        static string CatName(string key)
        {
            for (int i = 0; i < CatKeys.Length; i++) if (CatKeys[i] == key) return CatLabels[i];
            return key;
        }

        static string CatHint(string key)
        {
            switch (key)
            {
                case "general": return "Khởi động và dữ liệu cục bộ.";
                case "notch": return "Phím tắt và cách mở bảng.";
                case "appearance": return "Màu nhấn và chuyển động.";
                case "clipboard": return "Quyền riêng tư và thời hạn lưu.";
                case "modules": return "Bật/tắt công cụ. Cần mở lại sau khi đổi.";
                case "about": return "Thông tin và đặt lại.";
                default: return "";
            }
        }

        // ---------- entry controls ----------

        FrameworkElement BuildStartup()
        {
            var auto = UI.Switch();
            System.Windows.Automation.AutomationProperties.SetName(auto, "Khởi động cùng Windows");
            using (var k = Registry.CurrentUser.OpenSubKey(RunKey)) auto.IsChecked = k != null && k.GetValue("Sill") != null;
            bool reverting = false;
            RoutedEventHandler sync = delegate
            {
                if (reverting) return;
                try
                {
                    using (var k = Registry.CurrentUser.CreateSubKey(RunKey))
                    {
                        if (auto.IsChecked == true) k.SetValue("Sill", "\"" + Exe + "\"");
                        else k.DeleteValue("Sill", false);
                    }
                }
                catch (Exception e)
                {
                    Store.Log(e);
                    reverting = true;
                    auto.IsChecked = !auto.IsChecked;
                    reverting = false;
                }
            };
            auto.Checked += sync;
            auto.Unchecked += sync;
            return auto;
        }

        FrameworkElement BuildHotkey()
        {
            var btn = UI.Btn(Hotkey.Pretty(Current.Hotkey), null);
            btn.MinWidth = 176;
            btn.ToolTip = "Bấm rồi nhấn tổ hợp phím mới";
            bool capturing = false;

            Action end = delegate
            {
                capturing = false;
                btn.Content = Hotkey.Pretty(Current.Hotkey);
                if (App.Notch != null) App.Notch.SuppressEscape = false;
                if (cancelCapture != null) cancelCapture = null;
            };
            cancelCapture = end;

            btn.Click += delegate
            {
                capturing = true;
                btn.Content = "Nhấn tổ hợp phím...";
                if (App.Notch != null) App.Notch.SuppressEscape = true;
                btn.Focus();
            };
            btn.LostKeyboardFocus += delegate { if (capturing) end(); };
            btn.PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (!capturing) return;
                e.Handled = true;
                Key k = e.Key == Key.System ? e.SystemKey : e.Key;
                if (k == Key.Escape) { end(); return; }
                if (IsModifierKey(k)) return;

                ModifierKeys mk = Keyboard.Modifiers;
                if (mk == ModifierKeys.None)
                {
                    btn.Content = "Cần thêm Ctrl / Alt / Shift / Win";
                    return;
                }

                uint mods = 0;
                if ((mk & ModifierKeys.Control) != 0) mods |= 0x2;
                if ((mk & ModifierKeys.Alt) != 0) mods |= 0x1;
                if ((mk & ModifierKeys.Shift) != 0) mods |= 0x4;
                if ((mk & ModifierKeys.Windows) != 0) mods |= 0x8;
                int vk = KeyInterop.VirtualKeyFromKey(k);
                if (vk <= 0) { btn.Content = "Phím này không hỗ trợ"; return; }

                string spec = Hotkey.Format(mods, (uint)vk);
                string canon;
                if (!Hotkey.TryNormalize(spec, out canon))
                {
                    btn.Content = "Phím này không hỗ trợ";
                    return;
                }
                if (App.Notch == null || App.Notch.SetHotkey(canon))
                {
                    Current.Hotkey = canon;
                    Save();
                    end();
                }
                else btn.Content = "Không đăng ký được, thử phím khác";
            };
            return btn;
        }

        static bool IsModifierKey(Key k)
        {
            return k == Key.LeftCtrl || k == Key.RightCtrl || k == Key.LeftAlt || k == Key.RightAlt ||
                   k == Key.LeftShift || k == Key.RightShift || k == Key.LWin || k == Key.RWin;
        }

        FrameworkElement BuildAccent()
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            foreach (var p in UI.Accents)
            {
                var preset = p;
                bool on = preset.Key == UI.AccentKey;
                var bg = new SolidColorBrush(preset.Primary); bg.Freeze();
                var b = new Button
                {
                    Width = 30, Height = 30, Padding = new Thickness(0), Margin = new Thickness(4, 0, 0, 0),
                    Background = bg, ToolTip = preset.Name, Tag = preset.Key
                };
                System.Windows.Automation.AutomationProperties.SetName(b, "Màu " + preset.Name);
                if (on)
                {
                    var fg = new SolidColorBrush(preset.OnPrimary); fg.Freeze();
                    b.Content = UI.Icon("\uE73E", 12, fg);
                }
                b.Click += delegate
                {
                    UI.SetAccent(preset.Key);
                    Current.Accent = UI.AccentKey;
                    Save();
                    RenderCurrent();
                };
                row.Children.Add(b);
            }
            string name = "";
            foreach (var p in UI.Accents) if (p.Key == UI.AccentKey) name = p.Name;
            var label = UI.T(name, 11, UI.Muted);
            label.HorizontalAlignment = HorizontalAlignment.Right;
            label.Margin = new Thickness(0, 0, 0, 3);
            var col = new StackPanel();
            col.Children.Add(label);
            col.Children.Add(row);
            return col;
        }

        FrameworkElement BuildMotion()
        {
            var cb = new ComboBox { Width = 136 };
            cb.Items.Add("Nhanh");
            cb.Items.Add("Cân bằng");
            cb.Items.Add("Dịu");
            cb.SelectedIndex = Current.Motion == "snappy" ? 0 : (Current.Motion == "gentle" ? 2 : 1);
            cb.ToolTip = "Tốc độ chuyển động của notch";
            System.Windows.Automation.AutomationProperties.SetName(cb, "Tốc độ chuyển động");
            cb.SelectionChanged += delegate
            {
                string key = cb.SelectedIndex == 0 ? "snappy" : (cb.SelectedIndex == 2 ? "gentle" : "balanced");
                UI.SetMotion(key);
                Current.Motion = UI.MotionKey;
                Save();
            };
            return cb;
        }

        FrameworkElement BuildClipPaused()
        {
            var c = UI.Switch(); c.IsChecked = Current.ClipPaused;
            System.Windows.Automation.AutomationProperties.SetName(c, "Tạm dừng ghi clipboard");
            RoutedEventHandler sync = delegate
            {
                Current.ClipPaused = c.IsChecked == true;
                Save();
            };
            c.Checked += sync;
            c.Unchecked += sync;
            return c;
        }

        FrameworkElement BuildClipItems()
        {
            var box = new TextBox { Width = 64, Text = Current.ClipMaxItems.ToString() };
            System.Windows.Automation.AutomationProperties.SetName(box, "Số mục tối đa");
            Action commit = delegate
            {
                int v;
                if (!int.TryParse(box.Text.Trim(), out v)) v = Current.ClipMaxItems;
                if (v < 10) v = 10;
                if (v > 2000) v = 2000;
                box.Text = v.ToString();
                if (v != Current.ClipMaxItems)
                {
                    Current.ClipMaxItems = v;
                    Save();
                }
            };
            box.LostFocus += delegate { commit(); };
            box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { commit(); Keyboard.ClearFocus(); e.Handled = true; }
            };
            return box;
        }

        FrameworkElement BuildClipDays()
        {
            var box = new TextBox { Width = 64, Text = Current.ClipMaxDays.ToString() };
            System.Windows.Automation.AutomationProperties.SetName(box, "Số ngày lưu");
            Action commit = delegate
            {
                int v;
                if (!int.TryParse(box.Text.Trim(), out v)) v = Current.ClipMaxDays;
                if (v < 1) v = 1;
                if (v > 365) v = 365;
                box.Text = v.ToString();
                if (v != Current.ClipMaxDays)
                {
                    Current.ClipMaxDays = v;
                    Save();
                }
            };
            box.LostFocus += delegate { commit(); };
            box.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter) { commit(); Keyboard.ClearFocus(); e.Handled = true; }
            };
            return box;
        }

        FrameworkElement BuildClipExclude()
        {
            var box = UI.Input("password, mật khẩu...", true);
            box.Width = 224;
            box.Height = 58;
            box.FontSize = 12;
            box.Text = string.Join("\n", Current.ClipExclude.ToArray());
            System.Windows.Automation.AutomationProperties.SetName(box, "Từ khóa loại trừ");
            box.TextChanged += delegate
            {
                Current.ClipExclude = ParseKeywords(box.Text);
                Save();
            };
            return box;
        }

        static List<string> ParseKeywords(string s)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(s)) return list;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in s.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var k = raw.Trim();
                if (k.Length == 0 || !seen.Add(k)) continue;
                list.Add(k);
            }
            return list;
        }

        FrameworkElement BuildClipClear()
        {
            var btn = UI.Btn("Xóa mục chưa ghim", null);
            btn.Foreground = UI.Danger;
            System.Windows.Automation.AutomationProperties.SetName(btn, "Xóa mục chưa ghim");
            var status = UI.T("", 11, UI.Muted);
            status.Margin = new Thickness(8, 0, 0, 0);
            DateTime firstClick = DateTime.MinValue;
            btn.Click += delegate
            {
                if ((DateTime.UtcNow - firstClick).TotalSeconds > 3)
                {
                    firstClick = DateTime.UtcNow;
                    btn.Content = "Bấm lần nữa";
                    status.Text = "";
                    return;
                }
                firstClick = DateTime.MinValue;
                btn.Content = "Xóa mục chưa ghim";
                ClipboardTool clip = null;
                if (App.Modules != null)
                    foreach (var m in App.Modules) { clip = m as ClipboardTool; if (clip != null) break; }
                if (clip == null) { status.Text = "Clipboard đang tắt"; return; }
                int n = clip.ClearUnpinned();
                status.Text = n > 0 ? "Đã xóa " + n + " mục" : "Không có mục nào";
            };
            return UI.Row(btn, status);
        }

        FrameworkElement BuildModuleCheck(string title)
        {
            var c = UI.Switch();
            c.Content = title; c.Width = 186; c.Margin = new Thickness(0, 0, 28, 12);
            c.IsChecked = !Current.Off.Contains(title);
            RoutedEventHandler sync = delegate
            {
                Current.Off.Remove(title);
                if (c.IsChecked != true) Current.Off.Add(title);
                Save();
                UpdateRestart();
            };
            c.Checked += sync;
            c.Unchecked += sync;
            return c;
        }

        FrameworkElement BuildReset()
        {
            var btn = UI.Btn("Khôi phục mặc định", null);
            btn.Foreground = UI.Danger;
            System.Windows.Automation.AutomationProperties.SetName(btn, "Khôi phục mặc định");
            var status = UI.T("", 11, UI.Muted);
            status.Margin = new Thickness(8, 0, 0, 0);
            DateTime firstClick = DateTime.MinValue;
            btn.Click += delegate
            {
                if ((DateTime.UtcNow - firstClick).TotalSeconds > 3)
                {
                    firstClick = DateTime.UtcNow;
                    btn.Content = "Bấm lần nữa để đặt lại";
                    status.Text = "";
                    return;
                }
                firstClick = DateTime.MinValue;
                Application.Current.Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate
                {
                    ResetAll();
                    RenderCurrent();
                    UpdateNav();
                }));
            };
            return UI.Row(btn, status);
        }

        // ---------- rendering ----------

        void RenderCurrent()
        {
            if (pageHost == null) return;
            string q = search == null ? "" : search.Text.Trim();
            if (q.Length > 0) RenderSearch(q);
            else RenderCategory();
            UpdateRestart();
        }

        void RenderCategory()
        {
            var list = new List<Entry>();
            foreach (var e in entries) if (e.Category == category) list.Add(e);

            var body = new StackPanel();
            var head = UI.T(CatName(category), 16, null, true);
            body.Children.Add(head);
            var hint = UI.T(CatHint(category), 11, UI.Muted);
            hint.Margin = new Thickness(0, 1, 0, 8);
            body.Children.Add(hint);

            if (category == "modules")
            {
                var wrap = new WrapPanel();
                foreach (var e in list) wrap.Children.Add(e.Build());
                body.Children.Add(wrap);
            }
            else
            {
                var col = new StackPanel();
                bool first = true;
                foreach (var e in list)
                {
                    if (!first)
                    {
                        var sep = new Border { Height = 1, Background = UI.Line, Margin = new Thickness(0, 8, 0, 8) };
                        col.Children.Add(sep);
                    }
                    first = false;
                    col.Children.Add(BuildRow(e, false));
                }
                body.Children.Add(UI.CardBox(col));
            }
            pageHost.Content = UI.Scroll(body);
        }

        void RenderSearch(string q)
        {
            var matches = new List<Entry>();
            foreach (var e in entries)
            {
                string hay = e.Label + " " + e.Desc + " " + e.Keywords + " " + CatName(e.Category);
                if (hay.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0) matches.Add(e);
            }

            var body = new StackPanel();
            var head = UI.T("Kết quả cho “" + q + "”", 14, null, true);
            head.Margin = new Thickness(0, 0, 0, 8);
            body.Children.Add(head);

            if (matches.Count == 0)
            {
                var empty = UI.CardBox(UI.Col(
                    UI.T("Không tìm thấy cài đặt nào.", 13),
                    UI.Pad(UI.T("Thử từ khóa khác, ví dụ: màu, phím tắt, clipboard, module.", 11, UI.Muted), 0, 4)));
                body.Children.Add(empty);
            }
            else
            {
                var col = new StackPanel();
                bool first = true;
                foreach (var e in matches)
                {
                    if (!first)
                    {
                        var sep = new Border { Height = 1, Background = UI.Line, Margin = new Thickness(0, 6, 0, 8) };
                        col.Children.Add(sep);
                    }
                    first = false;
                    var stack = new StackPanel();
                    var cat = UI.T(CatName(e.Category), 11, UI.Muted);
                    cat.Margin = new Thickness(0, 0, 0, 2);
                    stack.Children.Add(cat);
                    stack.Children.Add(BuildRow(e, true));
                    col.Children.Add(stack);
                }
                body.Children.Add(UI.CardBox(col));
            }
            pageHost.Content = UI.Scroll(body);
        }

        FrameworkElement BuildRow(Entry e, bool compact)
        {
            FrameworkElement ctrl = e.Build == null ? null : e.Build();
            if (ctrl != null) System.Windows.Automation.AutomationProperties.SetName(ctrl, e.Label);
            if (e.Whole) return ctrl;

            var text = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
            text.Children.Add(UI.T(e.Label, 13, UI.Text, true));
            if (!compact && !string.IsNullOrEmpty(e.Desc))
            {
                var d = UI.T(e.Desc, 11, UI.Muted);
                d.TextWrapping = TextWrapping.Wrap;
                d.Margin = new Thickness(0, 2, 0, 0);
                text.Children.Add(d);
            }
            if (ctrl != null) ctrl.VerticalAlignment = VerticalAlignment.Center;
            return UI.Cols("*,auto", text, ctrl);
        }
    }
}
