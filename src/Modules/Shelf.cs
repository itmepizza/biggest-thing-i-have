using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sill
{
    // A parking place for files: stores PATHS only, never copies files.
    public class ShelfTool : Module
    {
        const int Max = 30;
        static readonly Dictionary<string, BitmapSource> icons = new Dictionary<string, BitmapSource>(StringComparer.OrdinalIgnoreCase);

        List<string> paths = new List<string>();
        ListBox list; FrameworkElement emptyBox; Border root; Button copyAllBtn, clearBtn; TextBlock hintText;
        Point dragStart; ListBoxItem pressed; bool pressInButton, deferSelect, draggingOut;

        public override string Title { get { return "File Shelf"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 80; } }
        public override string Keywords { get { return "kệ file để tạm"; } }
        public override bool HomeEmpty { get { return paths.Count == 0; } }
        public override string Subtitle { get { return paths.Count == 0 ? "" : paths.Count + "/" + Max + " file"; } }

        public override void Start()
        {
            var loaded = Store.Load<List<string>>("shelf");
            paths = new List<string>();
            foreach (var p in loaded)
                if (!string.IsNullOrEmpty(p) && paths.Count < Max && !paths.Contains(p, StringComparer.OrdinalIgnoreCase)) paths.Add(p);
        }

        public override void OnShow() { if (list != null) Refresh(); }

        public override FrameworkElement CreateView()
        {
            var hint = UI.T("Thả file/thư mục vào đây · kéo ra để dùng · nhấp đúp để mở", 12, UI.Muted);
            var pick = UI.Btn("Chọn file", Pick, true);
            copyAllBtn = UI.Ghost("Chép tất cả", CopyAll);
            clearBtn = UI.Ghost("Xóa hết", ClearAll);
            hintText = hint;
            var bar = UI.Cols("*,auto", hint, UI.Row(copyAllBtn, clearBtn, UI.Pad(pick, 6)));
            bar.Margin = new Thickness(0, 0, 0, 8);

            list = new ListBox { SelectionMode = SelectionMode.Extended };
            list.ItemsPanel = new ItemsPanelTemplate(new FrameworkElementFactory(typeof(WrapPanel)));
            ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
            ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
            list.PreviewMouseLeftButtonDown += OnDown;
            list.PreviewMouseMove += OnMove;
            list.PreviewMouseLeftButtonUp += OnUp;
            list.KeyDown += delegate (object s, KeyEventArgs e)
            {
                if (e.Key == Key.Delete) { foreach (var p in SelectedPaths(false)) paths.Remove(p); Save(); Refresh(); e.Handled = true; }
                else if (e.Key == Key.Enter) { var sp = SelectedPaths(false); if (sp.Count > 0) Open(sp[0]); e.Handled = true; }
            };

            var glyph = UI.Icon("", 30, UI.Muted);
            var t1 = UI.T("Kệ trống", 14, UI.Text, true); t1.HorizontalAlignment = HorizontalAlignment.Center; t1.Margin = new Thickness(0, 8, 0, 2);
            var t2 = UI.T("Thả file hoặc thư mục vào đây để giữ tạm (chỉ lưu đường dẫn)", 12, UI.Muted); t2.HorizontalAlignment = HorizontalAlignment.Center;
            var col = UI.Col(glyph, t1, t2);
            col.HorizontalAlignment = HorizontalAlignment.Center; col.VerticalAlignment = VerticalAlignment.Center;
            col.IsHitTestVisible = false;
            emptyBox = col;

            var body = new Grid();
            body.Children.Add(list); body.Children.Add(emptyBox);

            root = new Border
            {
                Background = Brushes.Transparent, AllowDrop = true, BorderThickness = new Thickness(1),
                BorderBrush = Brushes.Transparent, CornerRadius = new CornerRadius(12), Padding = new Thickness(4),
                Child = UI.Rows("auto,*", bar, body)
            };
            root.DragEnter += OnDragOver;
            root.DragOver += OnDragOver;
            root.DragLeave += delegate { root.BorderBrush = Brushes.Transparent; };
            root.Drop += delegate (object s, DragEventArgs e)
            {
                root.BorderBrush = Brushes.Transparent;
                e.Handled = true;
                if (draggingOut) return;
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null) Add(files);
            };
            Refresh();
            return root;
        }

        void OnDragOver(object s, DragEventArgs e)
        {
            bool ok = !draggingOut && e.Data.GetDataPresent(DataFormats.FileDrop);
            e.Effects = ok ? DragDropEffects.Link : DragDropEffects.None;
            root.BorderBrush = ok ? UI.Primary : Brushes.Transparent;
            e.Handled = true;
        }

        // ---------- data ----------

        void Add(IEnumerable<string> files)
        {
            int added = 0; bool full = false;
            foreach (var f in files)
            {
                if (string.IsNullOrEmpty(f) || paths.Contains(f, StringComparer.OrdinalIgnoreCase)) continue;
                if (paths.Count >= Max) { full = true; break; }
                paths.Add(f); added++;
            }
            if (added > 0) { Save(); Refresh(); }
            if (full) App.Notch.Flash("Kệ đầy (tối đa " + Max + ")", 2, UI.Accent);
            else if (added > 0) App.Notch.Flash("Đã thêm " + added + " file", 1);
        }

        void Save() { Store.Save("shelf", paths); }

        static bool Exists(string p) { return File.Exists(p) || Directory.Exists(p); }

        // ---------- actions ----------

        void Pick()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog { Multiselect = true, Title = "Chọn file để đặt lên kệ" };
            App.Notch.HoldOpen = true;
            try
            {
                var owner = list != null ? Window.GetWindow(list) : null;
                bool? ok = owner != null ? dlg.ShowDialog(owner) : dlg.ShowDialog();
                if (ok == true) Add(dlg.FileNames);
            }
            catch (Exception e) { Store.Log(e); App.Notch.Flash("Không mở được hộp chọn file", 2, UI.Danger); }
            finally { App.Notch.HoldOpen = false; }
        }

        void CopyAll()
        {
            var sc = new StringCollection();
            foreach (var p in paths) if (Exists(p)) sc.Add(p);
            if (sc.Count == 0) { App.Notch.Flash(paths.Count == 0 ? "Kệ trống" : "Các file không còn", 2); return; }
            try { System.Windows.Clipboard.SetFileDropList(sc); App.Notch.Flash("Đã chép " + sc.Count + " file", 1); }
            catch (Exception e) { Store.Log(e); App.Notch.Flash("Không chép được", 2, UI.Danger); }
        }

        void ClearAll()
        {
            if (paths.Count == 0) return;
            paths.Clear(); Save(); Refresh();
            App.Notch.Flash("Đã dọn kệ", 1);
        }

        void Remove(string p) { paths.Remove(p); Save(); Refresh(); }

        void Open(string p)
        {
            if (!Exists(p)) { App.Notch.Flash("File không còn", 2, UI.Danger); return; }
            try { Process.Start(new ProcessStartInfo(p) { UseShellExecute = true }); }
            catch (Exception e) { Store.Log(e); App.Notch.Flash("Không mở được", 2, UI.Danger); }
        }

        // ---------- mouse: drag out, double click, keep multi-selection ----------

        void OnDown(object s, MouseButtonEventArgs e)
        {
            dragStart = e.GetPosition(null);
            var src = e.OriginalSource as DependencyObject;
            pressInButton = Up<Button>(src) != null;
            pressed = pressInButton ? null : Up<ListBoxItem>(src);
            deferSelect = false;
            if (pressed == null) return;
            if (e.ClickCount == 2) { Open((string)pressed.Tag); pressed = null; e.Handled = true; return; }
            if (pressed.IsSelected && list.SelectedItems.Count > 1 && Keyboard.Modifiers == ModifierKeys.None)
            {
                deferSelect = true; e.Handled = true; // keep the group selected so it can be dragged together
            }
        }

        void OnMove(object s, MouseEventArgs e)
        {
            if (pressed == null || e.LeftButton != MouseButtonState.Pressed) return;
            var p = e.GetPosition(null);
            if (Math.Abs(p.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(p.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            var item = pressed; pressed = null; deferSelect = false;
            var files = (item.IsSelected ? SelectedPaths(true) : new List<string> { (string)item.Tag }).Where(Exists).ToArray();
            if (files.Length == 0) { App.Notch.Flash("File không còn", 2, UI.Danger); return; }
            draggingOut = true;
            try { DragDrop.DoDragDrop(list, new DataObject(DataFormats.FileDrop, files), DragDropEffects.Copy | DragDropEffects.Link); }
            catch (Exception ex) { Store.Log(ex); }
            finally { draggingOut = false; }
        }

        void OnUp(object s, MouseButtonEventArgs e)
        {
            if (deferSelect && pressed != null) { list.SelectedItems.Clear(); pressed.IsSelected = true; }
            deferSelect = false; pressed = null;
        }

        List<string> SelectedPaths(bool any)
        {
            var r = new List<string>();
            foreach (var o in list.SelectedItems) { var it = o as ListBoxItem; if (it != null && it.Tag is string) r.Add((string)it.Tag); }
            return r;
        }

        static T Up<T>(DependencyObject d) where T : DependencyObject
        {
            while (d != null && !(d is T))
                d = (d is Visual || d is System.Windows.Media.Media3D.Visual3D) ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            return d as T;
        }

        // ---------- view ----------

        void Refresh()
        {
            if (list == null) return;
            list.Items.Clear();
            for (int i = paths.Count - 1; i >= 0; i--) list.Items.Add(Tile(paths[i]));
            emptyBox.Visibility = paths.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            copyAllBtn.Visibility = clearBtn.Visibility = hintText.Visibility = paths.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        ListBoxItem Tile(string p)
        {
            bool isDir = Directory.Exists(p), exists = isDir || File.Exists(p);
            FrameworkElement icon;
            if (isDir) icon = UI.Icon("", 28, UI.Accent);
            else
            {
                var bs = exists ? IconFor(p) : null;
                icon = bs != null ? (FrameworkElement)new Image { Source = bs, Width = 32, Height = 32 } : UI.Icon("", 26, UI.Muted);
            }
            icon.Height = 34; icon.HorizontalAlignment = HorizontalAlignment.Center;

            var name = Path.GetFileName(p.TrimEnd('\\', '/'));
            if (string.IsNullOrEmpty(name)) name = p;
            var nameTb = UI.T(name, 12);
            nameTb.TextWrapping = TextWrapping.Wrap; nameTb.MaxHeight = 32; nameTb.TextAlignment = TextAlignment.Center;
            nameTb.HorizontalAlignment = HorizontalAlignment.Center; nameTb.Margin = new Thickness(0, 4, 0, 0);

            string size = "Không còn";
            if (isDir) size = "Thư mục";
            else if (exists) { try { size = FormatSize(new FileInfo(p).Length); } catch { size = ""; } }
            var sizeTb = UI.T(size, 11, exists ? UI.Muted : UI.Danger);
            sizeTb.HorizontalAlignment = HorizontalAlignment.Center;

            var stack = UI.Col(icon, nameTb, sizeTb);
            stack.Margin = new Thickness(0, 6, 0, 0);
            if (!exists) stack.Opacity = 0.45;

            var path = p;
            var rm = UI.IconBtn("", "Bỏ khỏi kệ", delegate { Remove(path); });
            rm.MinWidth = 22; rm.MinHeight = 22; rm.Padding = new Thickness(3);
            rm.HorizontalAlignment = HorizontalAlignment.Right; rm.VerticalAlignment = VerticalAlignment.Top;

            var g = new Grid { Width = 104, Height = 96, Background = Brushes.Transparent };
            g.Children.Add(stack); g.Children.Add(rm);
            UI.RevealOnHover(g, rm);
            return new ListBoxItem { Content = g, Tag = p, ToolTip = exists ? p : p + "\n(không còn tồn tại)" };
        }

        static BitmapSource IconFor(string p)
        {
            var ext = Path.GetExtension(p).ToLowerInvariant();
            bool unique = ext == "" || ext == ".exe" || ext == ".lnk" || ext == ".ico" || ext == ".url" || ext == ".msc" || ext == ".appref-ms";
            var key = unique ? p : ext;
            BitmapSource bs;
            if (icons.TryGetValue(key, out bs)) return bs;
            try
            {
                using (var ic = System.Drawing.Icon.ExtractAssociatedIcon(p))
                {
                    if (ic == null) return null;
                    bs = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(ic.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    bs.Freeze();
                }
            }
            catch { bs = null; }
            if (icons.Count > 64) icons.Clear();
            icons[key] = bs;
            return bs;
        }

        static string FormatSize(long b)
        {
            if (b < 1024) return b + " B";
            if (b < 1024 * 1024) return (b / 1024.0).ToString("0") + " KB";
            if (b < 1024L * 1024 * 1024) return (b / 1048576.0).ToString("0.#") + " MB";
            return (b / 1073741824.0).ToString("0.##") + " GB";
        }

        public override FrameworkElement HomeTile()
        {
            if (paths.Count == 0) return UI.T("Kệ trống", 13, UI.Muted);
            return UI.Col(UI.T(paths.Count.ToString(), 28, UI.Text, true), UI.T("file đang để trên kệ", 12, UI.Muted));
        }
    }
}
