using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Sill
{
    // Clipboard history. Event driven (AddClipboardFormatListener), no polling.
    // Text is encrypted at rest with DPAPI (CurrentUser) through crypt32 P/Invoke, images are PNG files in Store.Dir\clips.
    public class ClipboardTool : Module
    {
        public class Clip
        {
            public string Id;
            public string Kind;     // "text" | "image"
            public string Data;     // text: "dp:" + base64 DPAPI blob (or "pt:" + plain if DPAPI failed); image: PNG file name
            public bool Pinned;
            public bool Link;
            public long Time;       // UTC ticks
            public int W, H;
            public long Size;       // chars for text, bytes for PNG
            public string Hash;     // PNG hash for image dedupe
            [ScriptIgnore] public string Plain;
            [ScriptIgnore] public BitmapSource Thumb;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct Blob { public int Len; public IntPtr Data; }

        [DllImport("user32.dll", SetLastError = true)] static extern bool AddClipboardFormatListener(IntPtr hwnd);
        [DllImport("user32.dll", SetLastError = true)] static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptProtectData(ref Blob dataIn, string desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);
        [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CryptUnprotectData(ref Blob dataIn, IntPtr desc, IntPtr entropy, IntPtr reserved, IntPtr prompt, int flags, ref Blob dataOut);
        [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr h);

        const int WM_CLIPBOARDUPDATE = 0x031D;
        const int MaxText = 1 << 20, MaxPng = 5 << 20;
        static readonly string ClipDir = Path.Combine(Store.Dir, "clips");

        static int MaxItems
        {
            get
            {
                var s = SettingsTool.Current;
                int n = s == null ? 200 : s.ClipMaxItems;
                return n < 1 ? 1 : n;
            }
        }

        static int MaxDays
        {
            get
            {
                var s = SettingsTool.Current;
                int n = s == null ? 14 : s.ClipMaxDays;
                return n < 1 ? 1 : n;
            }
        }

        static bool Paused()
        {
            var s = SettingsTool.Current;
            return s != null && s.ClipPaused;
        }

        static bool IsExcluded(string text)
        {
            if (string.IsNullOrEmpty(text)) return false;
            var s = SettingsTool.Current;
            if (s == null || s.ClipExclude == null) return false;
            foreach (var k in s.ClipExclude)
            {
                if (string.IsNullOrEmpty(k)) continue;
                if (text.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0) return true;
            }
            return false;
        }

        List<Clip> items = new List<Clip>();
        HwndSource src;
        DateTime ignoreUntil = DateTime.MinValue, lastClearClick = DateTime.MinValue;
        DispatcherTimer saveTimer;
        bool pending, shown;
        string filter = "all";

        ListBox list; TextBox search; Border preview; Clip selected; TextBlock pausedNote;
        readonly List<Button> chips = new List<Button>();
        Point dragStart; Clip dragClip;

        public override string Title { get { return "Clipboard"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 60; } }
        public override string Subtitle { get { return items.Count == 0 ? "" : items.Count + " mục"; } }

        // ---------- lifetime ----------

        public override void Start()
        {
            var startUtc = DateTime.UtcNow;
            items = Store.Load<List<Clip>>("clipboard");
            items.RemoveAll(delegate (Clip c)
            {
                if (c == null || c.Data == null) return true;
                if (c.Kind == "image") return !File.Exists(Path.Combine(ClipDir, c.Data));
                return c.Kind != "text";
            });
            PruneExpired(startUtc);

            // delete orphan PNGs left by a crash (only files older than this launch)
            var keep = new HashSet<string>(items.Where(c => c.Kind == "image").Select(c => c.Data), StringComparer.OrdinalIgnoreCase);
            Task.Run(delegate
            {
                try
                {
                    if (!Directory.Exists(ClipDir)) return;
                    foreach (var f in Directory.GetFiles(ClipDir, "*.png"))
                        if (!keep.Contains(Path.GetFileName(f)) && File.GetLastWriteTimeUtc(f) < startUtc) File.Delete(f);
                }
                catch (Exception e) { Store.Log(e); }
            });

            PrewarmHomeClips();

            saveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            saveTimer.Tick += delegate { saveTimer.Stop(); Save(); };

            try { SettingsTool.Changed += ApplySettings; }
            catch (Exception e) { Store.Log(e); }

            try
            {
                var p = new HwndSourceParameters("SillClipboard") { ParentWindow = new IntPtr(-3), Width = 0, Height = 0, WindowStyle = 0 };
                src = new HwndSource(p);
                src.AddHook(Hook);
                if (!AddClipboardFormatListener(src.Handle)) Store.Log(new Exception("AddClipboardFormatListener failed " + Marshal.GetLastWin32Error()));
            }
            catch (Exception e) { Store.Log(e); }

            if (Application.Current != null)
                Application.Current.Exit += delegate
                {
                    if (saveTimer.IsEnabled) { saveTimer.Stop(); Save(); }
                    try { if (src != null) RemoveClipboardFormatListener(src.Handle); } catch { }
                };
        }

        void PrewarmHomeClips()
        {
            var jobs = items
                .Where(c => c.Kind == "text" && c.Plain == null && c.Data != null)
                .OrderByDescending(c => c.Time)
                .Take(2)
                .Select(c => new KeyValuePair<Clip, string>(c, c.Data))
                .ToList();
            if (jobs.Count == 0) return;

            Task.Run(delegate
            {
                try
                {
                    var results = new List<KeyValuePair<Clip, string>>();
                    foreach (var job in jobs)
                    {
                        string raw = job.Value;
                        string plain;
                        if (raw.StartsWith("dp:"))
                        {
                            byte[] b = null;
                            try { b = Dpapi(Convert.FromBase64String(raw.Substring(3)), false); } catch { }
                            plain = b != null ? Encoding.UTF8.GetString(b) : "";
                        }
                        else plain = raw.StartsWith("pt:") ? raw.Substring(3) : raw;
                        results.Add(new KeyValuePair<Clip, string>(job.Key, plain));
                    }

                    if (Application.Current != null)
                    {
                        Application.Current.Dispatcher.BeginInvoke(
                            DispatcherPriority.Background,
                            new Action(delegate
                            {
                                foreach (var r in results)
                                    if (r.Key.Plain == null) r.Key.Plain = r.Value;
                            }));
                    }
                }
                catch (Exception e) { Store.Log(e); }
            });
        }

        public override void OnShow() { shown = true; if (PruneExpired(DateTime.UtcNow)) Changed(); else if (list != null) Refresh(); }
        public override void OnHide() { shown = false; }

        IntPtr Hook(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
        {
            if (msg == WM_CLIPBOARDUPDATE && DateTime.UtcNow >= ignoreUntil && !pending && !Paused())
            {
                pending = true;
                // let the owner finish writing all formats first
                Dispatcher.CurrentDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(delegate { Capture(0); }));
            }
            return IntPtr.Zero;
        }

        // ---------- capture ----------

        void Capture(int attempt)
        {
            pending = false;
            if (Paused()) return;
            try
            {
                var d = System.Windows.Clipboard.GetDataObject();
                if (d == null) return;
                if (d.GetDataPresent("ExcludeClipboardContentFromMonitorProcessing") || d.GetDataPresent("Clipboard Viewer Ignore")) return;
                if (d.GetDataPresent("CanIncludeInClipboardHistory"))
                {
                    var s = d.GetData("CanIncludeInClipboardHistory") as Stream;
                    if (s != null)
                    {
                        var b = new byte[4];
                        if (s.Read(b, 0, 4) == 4 && BitConverter.ToInt32(b, 0) == 0) return;
                    }
                }
                if (d.GetDataPresent(DataFormats.UnicodeText))
                {
                    AddText(d.GetData(DataFormats.UnicodeText) as string);
                    return;
                }
                if (d.GetDataPresent("PNG"))
                {
                    var s = d.GetData("PNG") as Stream;
                    if (s != null && s.Length > 0 && s.Length <= MaxPng)
                    {
                        var ms = new MemoryStream(); s.CopyTo(ms);
                        AddPng(ms.ToArray());
                        return;
                    }
                }
                if (System.Windows.Clipboard.ContainsImage())
                {
                    var img = System.Windows.Clipboard.GetImage();
                    if (img != null) AddBitmap(img);
                }
            }
            catch (COMException)
            {
                // clipboard busy: one short retry, then give up (no polling)
                if (attempt < 2)
                {
                    var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                    t.Tick += delegate { t.Stop(); Capture(attempt + 1); };
                    t.Start();
                }
            }
            catch (Exception e) { Store.Log(e); }
        }

        void AddText(string t)
        {
            if (string.IsNullOrWhiteSpace(t)) return;
            if (Encoding.UTF8.GetByteCount(t) > MaxText) return;
            if (IsExcluded(t)) return;
            var dup = items.FirstOrDefault(c => c.Kind == "text" && PlainOf(c) == t);
            if (dup != null) { dup.Time = DateTime.UtcNow.Ticks; Changed(); return; }
            var trimmed = t.Trim();
            items.Insert(0, new Clip
            {
                Id = Guid.NewGuid().ToString("N"), Kind = "text", Plain = t, Data = Protect(t), Time = DateTime.UtcNow.Ticks,
                Size = t.Length,
                Link = trimmed.IndexOfAny(new[] { ' ', '\n', '\r', '\t' }) < 0 &&
                       (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            });
            TrimToCap();
            Changed();
        }

        void AddBitmap(BitmapSource img)
        {
            if ((long)img.PixelWidth * img.PixelHeight > 40000000L) return;
            // CF_DIB alpha is often garbage: flatten to Bgr32
            BitmapSource bmp = new FormatConvertedBitmap(img, PixelFormats.Bgr32, null, 0);
            bmp.Freeze();
            Func<byte[]> enc = delegate
            {
                var e = new PngBitmapEncoder(); e.Frames.Add(BitmapFrame.Create(bmp));
                using (var ms = new MemoryStream()) { e.Save(ms); return ms.ToArray(); }
            };
            Task.Run(enc).ContinueWith(delegate (Task<byte[]> t)
            {
                if (t.IsFaulted) { Store.Log(t.Exception); return; }
                AddPng(t.Result, bmp.PixelWidth, bmp.PixelHeight);
            }, TaskScheduler.FromCurrentSynchronizationContext());
        }

        void AddPng(byte[] png, int w = 0, int h = 0)
        {
            if (png == null || png.Length == 0 || png.Length > MaxPng) return;
            string hash;
            using (var md5 = MD5.Create()) hash = Convert.ToBase64String(md5.ComputeHash(png));
            var dup = items.FirstOrDefault(c => c.Kind == "image" && c.Hash == hash);
            if (dup != null) { dup.Time = DateTime.UtcNow.Ticks; Changed(); return; }
            if (w == 0)
            {
                try
                {
                    var dec = BitmapDecoder.Create(new MemoryStream(png), BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
                    w = dec.Frames[0].PixelWidth; h = dec.Frames[0].PixelHeight;
                }
                catch { return; } // not a valid PNG
            }
            var id = Guid.NewGuid().ToString("N");
            try { Directory.CreateDirectory(ClipDir); File.WriteAllBytes(Path.Combine(ClipDir, id + ".png"), png); }
            catch (Exception e) { Store.Log(e); return; }
            items.Insert(0, new Clip { Id = id, Kind = "image", Data = id + ".png", Hash = hash, W = w, H = h, Size = png.Length, Time = DateTime.UtcNow.Ticks });
            TrimToCap();
            Changed();
        }

        bool PruneExpired(DateTime nowUtc)
        {
            long cutoff = (nowUtc - TimeSpan.FromDays(MaxDays)).Ticks;
            var expired = items.Where(c => !c.Pinned && c.Time > 0 && c.Time < cutoff).ToList();
            if (expired.Count == 0) return false;
            foreach (var c in expired) Remove(c);
            return true;
        }

        int PruneOverCap()
        {
            var unpinned = items.Where(c => !c.Pinned).OrderByDescending(c => c.Time).ToList();
            int cap = MaxItems, removed = 0;
            for (int i = cap; i < unpinned.Count; i++) { Remove(unpinned[i]); removed++; }
            return removed;
        }

        void TrimToCap()
        {
            PruneExpired(DateTime.UtcNow);
            PruneOverCap();
        }

        public void ApplySettings()
        {
            bool removed = PruneExpired(DateTime.UtcNow);
            if (PruneOverCap() > 0) removed = true;
            UpdatePausedNote();
            if (removed) { Changed(); return; }
            if (list != null && shown) Refresh();
        }

        public int ClearUnpinned()
        {
            var doomed = items.Where(c => !c.Pinned).ToList();
            if (doomed.Count == 0) return 0;
            foreach (var c in doomed) Remove(c);
            Changed();
            return doomed.Count;
        }

        void Remove(Clip c)
        {
            items.Remove(c);
            if (c.Kind == "image") try { File.Delete(Path.Combine(ClipDir, c.Data)); } catch (Exception e) { Store.Log(e); }
            if (selected == c) selected = null;
        }

        void Changed()
        {
            if (saveTimer != null) { saveTimer.Stop(); saveTimer.Start(); }
            else Save();
            if (list != null && shown) Refresh();
        }

        void Save() { Store.Save("clipboard", items); }

        // ---------- DPAPI ----------

        static byte[] Dpapi(byte[] input, bool protect)
        {
            var h = GCHandle.Alloc(input, GCHandleType.Pinned);
            try
            {
                var i = new Blob { Len = input.Length, Data = h.AddrOfPinnedObject() };
                var o = new Blob();
                bool ok = protect
                    ? CryptProtectData(ref i, null, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, ref o)
                    : CryptUnprotectData(ref i, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, ref o);
                if (!ok || o.Data == IntPtr.Zero) return null;
                var r = new byte[o.Len];
                Marshal.Copy(o.Data, r, 0, o.Len);
                LocalFree(o.Data);
                return r;
            }
            catch (Exception e) { Store.Log(e); return null; }
            finally { h.Free(); }
        }

        static string Protect(string t)
        {
            var b = Dpapi(Encoding.UTF8.GetBytes(t), true);
            return b != null ? "dp:" + Convert.ToBase64String(b) : "pt:" + t;
        }

        static string PlainOf(Clip c)
        {
            if (c.Plain != null) return c.Plain;
            if (c.Data.StartsWith("dp:"))
            {
                byte[] b = null;
                try { b = Dpapi(Convert.FromBase64String(c.Data.Substring(3)), false); } catch { }
                c.Plain = b != null ? Encoding.UTF8.GetString(b) : "";
            }
            else c.Plain = c.Data.StartsWith("pt:") ? c.Data.Substring(3) : c.Data;
            return c.Plain;
        }

        // ---------- actions ----------

        void Copy(Clip c)
        {
            try
            {
                ignoreUntil = DateTime.UtcNow.AddMilliseconds(700);
                if (c.Kind == "text") System.Windows.Clipboard.SetDataObject(new DataObject(DataFormats.UnicodeText, PlainOf(c)), true);
                else
                {
                    var path = Path.Combine(ClipDir, c.Data);
                    var png = File.ReadAllBytes(path);
                    var bmp = Load(path, 0);
                    var d = new DataObject();
                    if (bmp != null) d.SetImage(bmp);
                    d.SetData("PNG", new MemoryStream(png));
                    System.Windows.Clipboard.SetDataObject(d, true);
                }
                c.Time = DateTime.UtcNow.Ticks;
                Changed();
                App.Notch.Flash("Đã chép", 1);
            }
            catch (Exception e) { Store.Log(e); App.Notch.Flash("Không chép được", 2, UI.Danger); }
        }

        void TogglePin(Clip c) { c.Pinned = !c.Pinned; TrimToCap(); Changed(); }

        void Delete(Clip c) { Remove(c); Changed(); }

        void ClearAll()
        {
            if (!items.Any(c => !c.Pinned)) { App.Notch.Flash("Không có gì để xóa", 1); return; }
            if ((DateTime.UtcNow - lastClearClick).TotalSeconds > 3)
            {
                lastClearClick = DateTime.UtcNow;
                App.Notch.Flash("Bấm lần nữa để xóa hết", 2, UI.Accent);
                return;
            }
            lastClearClick = DateTime.MinValue;
            foreach (var c in items.Where(x => !x.Pinned).ToList()) Remove(c);
            Changed();
            App.Notch.Flash("Đã xóa (giữ mục ghim)", 1);
        }

        void DragOut(Clip c)
        {
            try
            {
                var d = new DataObject();
                if (c.Kind == "text") d.SetData(DataFormats.UnicodeText, PlainOf(c));
                else
                {
                    var path = Path.Combine(ClipDir, c.Data);
                    if (!File.Exists(path)) return;
                    d.SetFileDropList(new StringCollection { path });
                }
                DragDrop.DoDragDrop(list, d, DragDropEffects.Copy);
            }
            catch (Exception e) { Store.Log(e); }
        }

        // ---------- view ----------

        public override FrameworkElement CreateView()
        {
            var chipRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            foreach (var f in new[] { new[] { "all", "Tất cả" }, new[] { "text", "Text" }, new[] { "image", "Ảnh" }, new[] { "link", "Link" } })
            {
                var key = f[0];
                var b = UI.Btn(f[1], delegate { filter = key; Refresh(); });
                b.Padding = new Thickness(10, 3, 10, 3); b.FontSize = 12; b.Margin = new Thickness(0, 0, 4, 0); b.Tag = key;
                chips.Add(b); chipRow.Children.Add(b);
            }
            var clear = UI.IconBtn("", "Xóa hết (giữ mục đã ghim)", ClearAll);
            var top = new DockPanel();
            DockPanel.SetDock(clear, Dock.Right); top.Children.Add(clear); top.Children.Add(chipRow);

            search = UI.Input("Tìm trong clipboard...");
            search.Margin = new Thickness(0, 6, 0, 6);
            search.TextChanged += delegate { Refresh(); };

            pausedNote = UI.T("Đang tạm dừng ghi clipboard. Bật lại trong Cài đặt.", 11, UI.Accent);
            pausedNote.TextWrapping = TextWrapping.Wrap;
            pausedNote.Margin = new Thickness(0, 0, 0, 6);

            list = new ListBox();
            VirtualizingPanel.SetIsVirtualizing(list, true);
            list.SelectionChanged += delegate
            {
                var it = list.SelectedItem as ListBoxItem;
                var c = it == null ? null : it.Tag as Clip;
                if (c != null || list.Items.Count == 0) { selected = c; ShowPreview(); }
            };
            list.PreviewMouseLeftButtonDown += delegate (object s, MouseButtonEventArgs e)
            {
                dragStart = e.GetPosition(null);
                var it = ItemAt(e.OriginalSource as DependencyObject);
                dragClip = it == null ? null : it.Tag as Clip;
                if (dragClip != null && e.ClickCount == 2) { Copy(dragClip); dragClip = null; e.Handled = true; }
            };
            list.PreviewMouseMove += delegate (object s, MouseEventArgs e)
            {
                if (dragClip == null || e.LeftButton != MouseButtonState.Pressed) return;
                var p = e.GetPosition(null);
                if (Math.Abs(p.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                    Math.Abs(p.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
                var c = dragClip; dragClip = null;
                DragOut(c);
            };
            list.PreviewMouseLeftButtonUp += delegate { dragClip = null; };
            list.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (selected == null) return;
                if (e.Key == Key.Enter) { Copy(selected); e.Handled = true; }
                else if (e.Key == Key.Delete) { Delete(selected); e.Handled = true; }
            };

            var left = UI.Rows("auto,auto,auto,*", pausedNote, top, search, list);
            preview = new Border { Margin = new Thickness(12, 0, 0, 0) };
            Refresh();
            return UI.Cols("320,*", left, preview);
        }

        bool Match(Clip c, string q)
        {
            if (filter == "text" && c.Kind != "text") return false;
            if (filter == "image" && c.Kind != "image") return false;
            if (filter == "link" && !c.Link) return false;
            if (q.Length == 0) return true;
            return c.Kind == "text" && PlainOf(c).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        void UpdatePausedNote()
        {
            if (pausedNote != null) pausedNote.Visibility = Paused() ? Visibility.Visible : Visibility.Collapsed;
        }

        void Refresh()
        {
            if (list == null) return;
            UpdatePausedNote();
            foreach (var b in chips)
            {
                bool on = (string)b.Tag == filter;
                b.Background = on ? UI.Primary : UI.Card2;
                b.Foreground = on ? UI.OnPrimary : UI.Text;
            }
            var q = search.Text.Trim();
            var view = items.Where(c => Match(c, q)).OrderByDescending(c => c.Pinned).ThenByDescending(c => c.Time).ToList();
            var keep = selected;
            list.Items.Clear();
            ListBoxItem toSelect = null;
            foreach (var c in view)
            {
                var it = new ListBoxItem { Content = RowFor(c), Tag = c };
                if (c == keep) toSelect = it;
                list.Items.Add(it);
            }
            if (view.Count == 0)
            {
                var msg = items.Count == 0 ? "Chưa có gì. Hãy chép text hoặc ảnh." : "Không có mục nào khớp.";
                list.Items.Add(new ListBoxItem { Content = UI.T(msg, 12, UI.Muted), IsEnabled = false, Focusable = false });
                selected = null;
                ShowPreview();
                return;
            }
            if (toSelect == null) toSelect = (ListBoxItem)list.Items[0];
            list.SelectedItem = toSelect;   // SelectionChanged updates the preview
        }

        FrameworkElement RowFor(Clip c)
        {
            var dp = new DockPanel();
            var time = UI.T(Ago(c.Time), 11, UI.Muted);
            time.Margin = new Thickness(6, 0, 0, 0);
            DockPanel.SetDock(time, Dock.Right); dp.Children.Add(time);
            if (c.Pinned)
            {
                var pin = UI.Icon("", 11, UI.Accent); pin.Margin = new Thickness(6, 0, 0, 0);
                DockPanel.SetDock(pin, Dock.Right); dp.Children.Add(pin);
            }
            FrameworkElement lead;
            if (c.Kind == "image")
            {
                var src = Thumb(c);
                lead = src != null
                    ? (FrameworkElement)new Image { Source = src, Width = 36, Height = 24, Stretch = Stretch.UniformToFill }
                    : UI.Icon("", 14, UI.Muted);
            }
            else lead = UI.Icon(c.Link ? "" : "", 13, c.Link ? UI.Primary : UI.Muted);
            lead.Width = 36; lead.Margin = new Thickness(0, 0, 8, 0);
            DockPanel.SetDock(lead, Dock.Left); dp.Children.Add(lead);
            dp.Children.Add(UI.T(c.Kind == "image" ? "Ảnh " + c.W + "×" + c.H : OneLine(PlainOf(c)), 12));
            return dp;
        }

        void ShowPreview()
        {
            if (preview == null) return;
            var c = selected;
            if (c == null)
            {
                var empty = UI.Col(UI.Icon("", 28, UI.Muted), UI.Pad(UI.T(items.Count == 0 ? "Lịch sử clipboard sẽ hiện ở đây" : "Chọn một mục để xem", 12, UI.Muted), 0, 8));
                empty.HorizontalAlignment = HorizontalAlignment.Center; empty.VerticalAlignment = VerticalAlignment.Center;
                ((TextBlock)empty.Children[1]).HorizontalAlignment = HorizontalAlignment.Center;
                preview.Child = UI.CardBox(empty);
                return;
            }
            FrameworkElement body;
            string meta;
            if (c.Kind == "text")
            {
                var t = PlainOf(c);
                var box = UI.Input(null, true);
                box.IsReadOnly = true; box.FontSize = 12; box.Background = UI.Card;
                box.Text = t.Length > 20000 ? t.Substring(0, 20000) + "\n…" : t;
                body = box;
                meta = (c.Link ? "Link · " : "Text · ") + c.Size.ToString("N0") + " ký tự · " + Ago(c.Time);
            }
            else
            {
                var bmp = Load(Path.Combine(ClipDir, c.Data), Math.Min(c.W, 640));
                body = bmp != null
                    ? (FrameworkElement)new Image { Source = bmp, Stretch = Stretch.Uniform, StretchDirection = StretchDirection.DownOnly }
                    : UI.T("Không mở được ảnh.", 12, UI.Danger);
                meta = "Ảnh " + c.W + "×" + c.H + " · " + (c.Size / 1024.0).ToString("0") + " KB · " + Ago(c.Time);
            }
            var copy = UI.Btn("Copy", delegate { Copy(c); }, true);
            var pin = UI.Btn(c.Pinned ? "Bỏ ghim" : "Ghim", delegate { TogglePin(c); });
            var del = UI.Btn("Xóa", delegate { Delete(c); }); del.Foreground = UI.Danger;
            pin.Margin = new Thickness(6, 0, 6, 0);
            var buttons = UI.Row(copy, pin, del);
            var metaTb = UI.T(meta, 11, UI.Muted);
            var bar = UI.Cols("*,auto", metaTb, buttons);
            bar.Margin = new Thickness(0, 8, 0, 0);
            preview.Child = UI.Rows("*,auto", body, bar);
        }

        // ---------- helpers ----------

        BitmapSource Thumb(Clip c)
        {
            if (c.Thumb == null) c.Thumb = Load(Path.Combine(ClipDir, c.Data), 0, 48);
            return c.Thumb;
        }

        static BitmapSource Load(string path, int decodeW, int decodeH = 0)
        {
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.CreateOptions = BitmapCreateOptions.IgnoreImageCache;
                if (decodeW > 0) bi.DecodePixelWidth = decodeW;
                else if (decodeH > 0) bi.DecodePixelHeight = decodeH;
                bi.UriSource = new Uri(path);
                bi.EndInit();
                bi.Freeze();
                return bi;
            }
            catch (Exception e) { Store.Log(e); return null; }
        }

        static ListBoxItem ItemAt(DependencyObject d)
        {
            while (d != null && !(d is ListBoxItem))
                d = (d is Visual || d is System.Windows.Media.Media3D.Visual3D) ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            return d as ListBoxItem;
        }

        static string OneLine(string s)
        {
            if (s == null) return "";
            if (s.Length > 200) s = s.Substring(0, 200);
            var sb = new StringBuilder(s.Length);
            foreach (var ch in s) sb.Append(ch == '\r' || ch == '\n' || ch == '\t' ? ' ' : ch);
            return sb.ToString().Trim();
        }

        static string Ago(long ticks)
        {
            var t = new DateTime(ticks, DateTimeKind.Utc);
            var s = DateTime.UtcNow - t;
            if (s.TotalMinutes < 1) return "vừa xong";
            if (s.TotalHours < 1) return (int)s.TotalMinutes + " phút trước";
            if (s.TotalDays < 1) return (int)s.TotalHours + " giờ trước";
            if (s.TotalDays < 7) return (int)s.TotalDays + " ngày trước";
            return t.ToLocalTime().ToString("dd/MM/yyyy");
        }

        public override FrameworkElement HomeTile()
        {
            var recent = items.Where(c => c.Kind == "text").OrderByDescending(c => c.Time).Take(2).ToList();
            if (recent.Count == 0) return UI.T("Chưa chép gì.", 13, UI.Muted);
            var col = new StackPanel();
            foreach (var c in recent)
            {
                var t = UI.T(OneLine(PlainOf(c)), 13);
                t.Margin = new Thickness(0, 0, 0, 6);
                col.Children.Add(t);
            }
            return col;
        }
    }
}
