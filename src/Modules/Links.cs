using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Sill
{
    // Tìm nhanh + link, ứng dụng và thư mục đã lưu.
    // Trust boundary: links only http/https; apps/folders only absolute, existing filesystem paths.
    public class LinksTool : Module
    {
        public class Link
        {
            public string Title = "";
            public string Url = "";
            public string Kind = "";   // "" / "link" (old entries), "app", "folder"
            public string Path = "";   // app/folder only
        }
        public class Data { public List<Link> Items = new List<Link>(); }

        const string KindLink = "link", KindApp = "app", KindFolder = "folder";
        const string AppGlyph = "\uE71D", FolderGlyph = "\uE8B7", RemoveGlyph = "\uE711";

        static readonly string[] EngNames = { "Google", "YouTube", "GitHub", "Stack Overflow" };
        static readonly string[] EngUrls =
        {
            "https://www.google.com/search?q=", "https://www.youtube.com/results?search_query=",
            "https://github.com/search?q=", "https://stackoverflow.com/search?q="
        };

        Data data; int engine;
        TextBox box, titleBox, urlBox;
        Button[] chips = new Button[4];
        Button clipBtn;
        Border form;
        TextBlock formErr;
        WrapPanel cards = new WrapPanel();
        string clipUrl;

        public override string Title { get { return "Links"; } }
        public override string Icon { get { return "\uE71B"; } }
        public override string Subtitle { get { return "Tìm nhanh, link, ứng dụng & thư mục"; } }
        public override int Order { get { return 110; } }

        void Ensure()
        {
            if (data != null) return;
            data = Store.Load<Data>("links");
            if (data.Items == null) data.Items = new List<Link>();
        }

        static void Flash(string text, int seconds = 2, Brush color = null)
        {
            if (App.Notch != null) App.Notch.Flash(text, seconds, color);
        }

        // Trust boundary: only absolute http/https URIs pass.
        static bool TryHttp(string s, out Uri u)
        {
            u = null;
            if (string.IsNullOrWhiteSpace(s)) return false;
            Uri t;
            if (Uri.TryCreate(s.Trim(), UriKind.Absolute, out t) && (t.Scheme == Uri.UriSchemeHttp || t.Scheme == Uri.UriSchemeHttps)
                && !string.IsNullOrEmpty(t.Host)) { u = t; return true; }
            return false;
        }

        // "github.com/x" without scheme counts as a URL; free text with spaces does not.
        static bool TryLoose(string s, out Uri u)
        {
            if (TryHttp(s, out u)) return true;
            s = (s ?? "").Trim();
            if (s.Length > 0 && s.IndexOf(' ') < 0 && s.IndexOf('.') > 0 && s.IndexOf("://") < 0)
            {
                Uri t;
                if (TryHttp("https://" + s, out t) && t.Host.IndexOf('.') > 0) { u = t; return true; }
            }
            u = null; return false;
        }

        // Saved item kind: old entries with no Kind are links; unknown kinds are ignored.
        static string KindOf(Link l)
        {
            string k = l == null ? "" : (l.Kind ?? "").Trim().ToLowerInvariant();
            if (k.Length == 0 || k == KindLink) return KindLink;
            if (k == KindApp || k == KindFolder) return k;
            return "";
        }

        static string NormalizePath(string p)
        {
            p = (p ?? "").Trim();
            if (p.Length == 0) return "";
            try { if (Path.IsPathRooted(p)) p = Path.GetFullPath(p); }
            catch { }
            while (p.Length > 3 && (p[p.Length - 1] == '\\' || p[p.Length - 1] == '/')) p = p.Substring(0, p.Length - 1);
            return p;
        }

        static bool IsRootedPath(string p)
        {
            if (string.IsNullOrWhiteSpace(p)) return false;
            try { return Path.IsPathRooted(p); } catch { return false; }
        }

        // Trust boundary for launcher entries: only absolute, existing filesystem paths pass.
        static bool TargetExists(string kind, string path)
        {
            if (!IsRootedPath(path)) return false;
            if (kind == KindApp) return File.Exists(path);
            if (kind == KindFolder) return Directory.Exists(path);
            return false;
        }

        static string DefaultTitle(string kind, string path)
        {
            string name = "";
            try { name = Path.GetFileName(path); } catch { }
            if (kind == KindApp && !string.IsNullOrEmpty(name))
            {
                try
                {
                    var stem = Path.GetFileNameWithoutExtension(name);
                    if (!string.IsNullOrEmpty(stem)) name = stem;
                }
                catch { }
            }
            if (string.IsNullOrEmpty(name)) name = path ?? "";
            return name;
        }

        static string FriendlyPath(string p)
        {
            if (string.IsNullOrEmpty(p)) return "";
            try
            {
                var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home) && p.StartsWith(home, StringComparison.OrdinalIgnoreCase))
                {
                    if (p.Length == home.Length) return "~";
                    if (p[home.Length] == '\\' || p[home.Length] == '/') return "~" + p.Substring(home.Length);
                }
            }
            catch { }
            return p;
        }

        static string PathSubtitle(string kind, string path)
        {
            if (kind == KindFolder) return FriendlyPath(path);
            string dir = "";
            try { dir = Path.GetDirectoryName(path); } catch { }
            if (string.IsNullOrEmpty(dir)) dir = path;
            return FriendlyPath(dir);
        }

        void Open(Uri u)
        {
            try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); }
            catch (Exception e) { Store.Log(e); Flash("Không mở được link", 2, UI.Danger); }
        }

        void Go()
        {
            var text = box.Text.Trim();
            if (text.Length == 0) return;
            Uri u;
            if (TryLoose(text, out u)) { Open(u); return; }
            // text with an explicit non-http scheme (file:, javascript:...) is searched, never opened
            Uri s;
            if (TryHttp(EngUrls[engine] + Uri.EscapeDataString(text), out s)) Open(s);
        }

        public override FrameworkElement CreateView()
        {
            Ensure();
            box = UI.Input("Tìm hoặc dán link rồi Enter...");
            box.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { Go(); e.Handled = true; } };

            var chipRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0) };
            for (int i = 0; i < chips.Length; i++)
            {
                int k = i;
                chips[i] = UI.Btn(EngNames[i], delegate { engine = k; StyleChips(); box.Focus(); });
                chips[i].Margin = new Thickness(0, 0, 4, 0); chips[i].Padding = new Thickness(10, 5, 10, 5);
                chipRow.Children.Add(chips[i]);
            }
            StyleChips();
            var top = UI.Cols("*,auto", box, chipRow);

            var addBtn = UI.Btn("+ Thêm link", delegate { ToggleForm(true); });
            var appBtn = UI.Btn("+ Ứng dụng", PickApp);
            var folderBtn = UI.Btn("+ Thư mục", PickFolder);
            addBtn.Padding = appBtn.Padding = folderBtn.Padding = new Thickness(10, 5, 10, 5);
            addBtn.ToolTip = "Lưu link web (chỉ http/https)";
            appBtn.ToolTip = "Thêm ứng dụng hoặc lối tắt";
            folderBtn.ToolTip = "Thêm thư mục";
            clipBtn = UI.Btn("Lưu link vừa chép", SaveClip, true);
            clipBtn.Margin = new Thickness(6, 0, 0, 0); clipBtn.Visibility = Visibility.Collapsed;
            var bar = UI.Row(UI.T("ĐÃ LƯU", 11, UI.Muted), UI.Pad(addBtn, 12),
                UI.Pad(appBtn, 6), UI.Pad(folderBtn, 6), clipBtn);

            titleBox = UI.Input("Tên (tuỳ chọn)"); urlBox = UI.Input("https://...");
            formErr = UI.T("", 12, UI.Danger);
            var save = UI.Btn("Lưu", AddFromForm, true);
            var cancel = UI.Btn("Hủy", delegate { ToggleForm(false); });
            urlBox.KeyDown += delegate(object s, KeyEventArgs e) { if (e.Key == Key.Enter) { AddFromForm(); e.Handled = true; } };
            var formRow = UI.Cols("160,*,auto,auto", titleBox, UI.Pad(urlBox, 6), UI.Pad(save, 6), UI.Pad(cancel, 6));
            form = new Border
            {
                Child = UI.Col(formRow, formErr), Visibility = Visibility.Collapsed,
                Margin = new Thickness(0, 6, 0, 0)
            };

            Rebuild();
            var head = UI.Col(top, UI.Pad(bar, 0, 12, 0, 0), form);
            var all = UI.Rows("auto,*", head, UI.Pad(UI.Scroll(cards), 0, 8, 0, 0));
            return all;
        }

        public override void OnShow()
        {
            Ensure();
            clipUrl = null;
            try
            {
                if (Clipboard.ContainsText())
                {
                    Uri u;
                    var t = Clipboard.GetText();
                    if (t != null && t.Length < 2048 && TryHttp(t, out u) && !HasLink(u))
                        clipUrl = u.AbsoluteUri;
                }
            }
            catch (Exception) { }
            if (clipBtn != null) clipBtn.Visibility = clipUrl == null ? Visibility.Collapsed : Visibility.Visible;
            if (cards != null) Rebuild();
            if (box != null) box.Focus();
        }

        void StyleChips()
        {
            for (int i = 0; i < chips.Length; i++)
            {
                bool on = i == engine;
                chips[i].Background = on ? UI.Primary : UI.Card2;
                chips[i].Foreground = on ? UI.OnPrimary : UI.Text;
            }
        }

        void ToggleForm(bool show)
        {
            formErr.Text = "";
            form.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (show) { titleBox.Text = ""; urlBox.Text = ""; titleBox.Focus(); }
        }

        void AddFromForm()
        {
            Uri u;
            if (!TryLoose(urlBox.Text, out u))
            {
                formErr.Text = "Link không hợp lệ (chỉ http/https).";
                Flash("Link không hợp lệ (chỉ http/https)", 2, UI.Danger);
                return;
            }
            if (!AddLink(titleBox.Text, u))
            {
                formErr.Text = "Link này đã có trong danh sách.";
                return;
            }
            ToggleForm(false);
        }

        void SaveClip()
        {
            Uri u;
            if (clipUrl == null || !TryHttp(clipUrl, out u)) return;
            bool added = AddLink("", u);
            clipUrl = null; clipBtn.Visibility = Visibility.Collapsed;
            if (added) Flash("Đã lưu link", 2, UI.Primary);
        }

        bool HasLink(Uri u)
        {
            foreach (var l in data.Items)
            {
                Uri existing;
                if (KindOf(l) == KindLink && TryHttp(l.Url, out existing)
                    && string.Equals(existing.AbsoluteUri, u.AbsoluteUri, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        bool HasPath(string kind, string path)
        {
            foreach (var l in data.Items)
            {
                if (KindOf(l) != kind) continue;
                if (string.Equals(NormalizePath(l.Path), path, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        bool AddLink(string title, Uri u)
        {
            if (HasLink(u))
            {
                Flash("Link này đã có trong danh sách", 2, UI.Accent);
                return false;
            }
            title = (title ?? "").Trim();
            if (title.Length == 0) title = u.Host.StartsWith("www.") ? u.Host.Substring(4) : u.Host;
            data.Items.Add(new Link { Title = title, Url = u.AbsoluteUri, Kind = KindLink, Path = "" });
            Store.Save("links", data);
            Rebuild();
            return true;
        }

        bool AddPath(string kind, string path)
        {
            path = NormalizePath(path);
            if (!TargetExists(kind, path))
            {
                Flash(kind == KindFolder ? "Thư mục không hợp lệ hoặc không tồn tại" : "Ứng dụng không hợp lệ hoặc không tồn tại", 2, UI.Danger);
                return false;
            }
            if (HasPath(kind, path))
            {
                Flash(kind == KindFolder ? "Thư mục này đã có trong danh sách" : "Ứng dụng này đã có trong danh sách", 2, UI.Accent);
                return false;
            }
            data.Items.Add(new Link { Title = DefaultTitle(kind, path), Url = "", Kind = kind, Path = path });
            Store.Save("links", data);
            Rebuild();
            Flash(kind == KindFolder ? "Đã thêm thư mục" : "Đã thêm ứng dụng", 1);
            return true;
        }

        void Activate(Link item)
        {
            string kind = KindOf(item);
            if (kind == KindLink)
            {
                Uri u;
                if (!TryHttp(item.Url, out u)) { Flash("Link không hợp lệ", 2, UI.Danger); return; }
                Open(u);
                return;
            }
            if (kind == KindApp || kind == KindFolder)
            {
                string path = NormalizePath(item.Path);
                if (!TargetExists(kind, path))
                {
                    Flash(kind == KindFolder ? "Thư mục không còn tồn tại" : "Ứng dụng không còn tồn tại", 2, UI.Danger);
                    Rebuild();
                    return;
                }
                try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
                catch (Exception e)
                {
                    Store.Log(e);
                    Flash(kind == KindFolder ? "Không mở được thư mục" : "Không mở được ứng dụng", 2, UI.Danger);
                }
                return;
            }
            Flash("Mục không hợp lệ", 2, UI.Danger);
        }

        // Modal pickers stay on UI thread and keep the notch from auto-closing while open.
        void PickApp()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Chọn ứng dụng",
                Filter = "Ứng dụng (*.exe;*.lnk;*.bat;*.cmd;*.url;*.appref-ms)|*.exe;*.lnk;*.bat;*.cmd;*.url;*.appref-ms|Tất cả tệp (*.*)|*.*",
                Multiselect = false
            };
            App.Notch.HoldOpen = true;
            try
            {
                var owner = Window.GetWindow(cards);
                bool? ok = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
                if (ok == true) AddPath(KindApp, dlg.FileName);
            }
            catch (Exception e) { Store.Log(e); Flash("Không mở được hộp chọn ứng dụng", 2, UI.Danger); }
            finally { App.Notch.HoldOpen = false; }
        }

        void PickFolder()
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "Chọn thư mục";
                App.Notch.HoldOpen = true;
                try
                {
                    IntPtr h = IntPtr.Zero;
                    var owner = Window.GetWindow(cards);
                    if (owner != null) h = new System.Windows.Interop.WindowInteropHelper(owner).Handle;
                    var res = h != IntPtr.Zero ? dlg.ShowDialog(new Win32Owner(h)) : dlg.ShowDialog();
                    if (res == System.Windows.Forms.DialogResult.OK) AddPath(KindFolder, dlg.SelectedPath);
                }
                catch (Exception e) { Store.Log(e); Flash("Không mở được hộp chọn thư mục", 2, UI.Danger); }
                finally { App.Notch.HoldOpen = false; }
            }
        }

        // IWin32Window wrapper so the WinForms folder dialog is owned by the WPF notch window.
        sealed class Win32Owner : System.Windows.Forms.IWin32Window
        {
            readonly IntPtr h;
            public Win32Owner(IntPtr h) { this.h = h; }
            public IntPtr Handle { get { return h; } }
        }

        void Rebuild()
        {
            cards.Children.Clear();
            if (data.Items.Count == 0)
            {
                var empty = UI.T("Chưa lưu gì. Bấm \"+ Thêm link\", \"+ Ứng dụng\" hoặc \"+ Thư mục\", hoặc chép một link rồi mở lại tab.", 12, UI.Muted);
                empty.TextWrapping = TextWrapping.Wrap;
                cards.Children.Add(empty);
                return;
            }
            foreach (var l in data.Items.ToList())
            {
                var item = l;
                string kind = KindOf(item);
                if (kind == KindLink)
                {
                    Uri u;
                    if (!TryHttp(item.Url, out u)) continue;   // ignore tampered entries
                    string host = u.Host.StartsWith("www.") ? u.Host.Substring(4) : u.Host;
                    string name = string.IsNullOrWhiteSpace(item.Title) ? host : item.Title;
                    var letter = UI.T(name.Substring(0, 1).ToUpperInvariant(), 14, UI.OnPrimary, true);
                    letter.HorizontalAlignment = HorizontalAlignment.Center;
                    var avatar = new Border
                    {
                        Width = 32, Height = 32, CornerRadius = new CornerRadius(16), Background = UI.Primary,
                        Child = letter
                    };
                    AddCard(item, avatar, name, host, UI.Muted, u.AbsoluteUri, "Xóa link");
                }
                else if (kind == KindApp || kind == KindFolder)
                {
                    string path = NormalizePath(item.Path);
                    if (!IsRootedPath(path)) continue;   // ignore tampered entries with non-absolute paths
                    bool exists = TargetExists(kind, path);
                    string name = string.IsNullOrWhiteSpace(item.Title) ? DefaultTitle(kind, path) : item.Title;
                    Border avatar;
                    if (kind == KindApp)
                        avatar = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Background = UI.Accent, Child = UI.Icon(AppGlyph, 16, UI.OnPrimary) };
                    else
                        avatar = new Border { Width = 32, Height = 32, CornerRadius = new CornerRadius(8), Background = UI.Card2, Child = UI.Icon(FolderGlyph, 17, UI.Accent) };
                    string sub = exists ? PathSubtitle(kind, path) : "Không còn tồn tại";
                    string tip = exists ? path : path + "\n(không còn tồn tại)";
                    if (!exists) avatar.Opacity = 0.5;
                    AddCard(item, avatar, name, sub, exists ? UI.Muted : UI.Danger, tip,
                        kind == KindFolder ? "Xóa thư mục" : "Xóa ứng dụng");
                }
                // unknown kinds are ignored
            }
        }

        void AddCard(Link item, FrameworkElement avatar, string name, string sub, Brush subBrush, string tip, string removeTip)
        {
            var texts = UI.Col(UI.T(name, 13, null, true), UI.T(sub, 11, subBrush));
            texts.Margin = new Thickness(8, 0, 0, 0);
            var click = new Border
            {
                Background = Brushes.Transparent, Cursor = Cursors.Hand, Focusable = true,
                BorderBrush = Brushes.Transparent, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
                Child = UI.Cols("auto,*", avatar, texts), ToolTip = tip
            };
            System.Windows.Automation.AutomationProperties.SetName(click, name + " - " + sub);
            click.MouseLeftButtonUp += delegate { click.Focus(); Activate(item); };
            click.KeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Enter || e.Key == Key.Space) { Activate(item); e.Handled = true; }
            };
            click.GotKeyboardFocus += delegate { click.BorderBrush = UI.Primary; };
            click.LostKeyboardFocus += delegate { click.BorderBrush = Brushes.Transparent; };
            var rm = UI.IconBtn(RemoveGlyph, removeTip, delegate
            {
                data.Items.Remove(item); Store.Save("links", data); Rebuild();
                if (clipUrl != null) OnShow();
            });
            System.Windows.Automation.AutomationProperties.SetName(rm, removeTip);
            var card = new Border
            {
                Width = 184, Background = UI.Card, CornerRadius = new CornerRadius(10), Padding = new Thickness(8, 6, 2, 6),
                Margin = new Thickness(0, 0, 8, 8), Child = UI.Cols("*,auto", click, rm)
            };
            cards.Children.Add(card);
        }
    }
}
