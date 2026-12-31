using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sill
{
    // Local image converter: JPG / PNG / ICO / PDF with WPF imaging, nothing leaves the machine.
    public class ConverterTool : Module
    {
        public class Item
        {
            public string Path;
            public string Name;
            public string Ext;
            public long Size;
            public TextBlock Status;
        }

        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        static readonly string[] Supported = { ".jpg", ".jpeg", ".png", ".bmp", ".gif", ".tif", ".tiff" };
        static readonly string[] FmtNames = { "JPG", "PNG", "ICO", "PDF" };
        static readonly string[] ResNames = { "Gốc", "50%", "25%", "Rộng ≤1920" };

        readonly List<Item> items = new List<Item>();
        StackPanel list;
        TextBlock emptyHint, info, result, qLabel;
        Slider quality;
        Button[] fmtBtns, resBtns;
        Button go;
        ProgressBar prog;
        FrameworkElement view;
        UIElement qRow;
        int fmt, res;
        bool busy;

        public override string Title { get { return "File Converter"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 90; } }

        public override void Start()
        {
#if DEBUG
            try { SelfCheck(); } catch (Exception e) { Store.Log(e); }
#endif
        }

        public override FrameworkElement CreateView()
        {
            list = new StackPanel();
            emptyHint = UI.T("Kéo thả ảnh vào đây hoặc bấm Chọn file", 13, UI.Muted);
            emptyHint.TextWrapping = TextWrapping.Wrap;
            emptyHint.Margin = new Thickness(4, 8, 4, 8);
            info = UI.T("", 12, UI.Accent);
            info.TextWrapping = TextWrapping.Wrap;

            var pick = UI.Btn("Chọn file", PickFiles, true);
            var clear = UI.Btn("Xóa hết", ClearAll);
            clear.Margin = new Thickness(6, 0, 0, 0);
            var leftTop = UI.Row(pick, clear);
            leftTop.Margin = new Thickness(0, 0, 0, 8);
            var leftBody = new DockPanel();
            DockPanel.SetDock(leftTop, Dock.Top);
            DockPanel.SetDock(info, Dock.Bottom);
            leftBody.Children.Add(leftTop);
            leftBody.Children.Add(info);
            leftBody.Children.Add(UI.Scroll(UI.Col(emptyHint, list)));
            var leftCard = UI.CardBox(leftBody, "Danh sách ảnh");
            leftCard.Margin = new Thickness(0, 0, 8, 0);

            // right: options
            fmtBtns = MakeToggles(FmtNames, delegate(int i) { fmt = i; Sync(); });
            resBtns = MakeToggles(ResNames, delegate(int i) { res = i; Sync(); });
            quality = new Slider { Minimum = 50, Maximum = 100, Value = 85, TickFrequency = 5, IsSnapToTickEnabled = true, MinWidth = 120 };
            qLabel = UI.T("Chất lượng 85", 12, UI.Muted);
            quality.ValueChanged += delegate { qLabel.Text = "Chất lượng " + ((int)quality.Value).ToString(Inv); };
            qRow = UI.Cols("100,*", qLabel, quality);
            go = UI.Btn("Chuyển 0 file", StartConvert, true);
            prog = new ProgressBar { Height = 6, Visibility = Visibility.Collapsed, Foreground = UI.Primary, Background = UI.Card2, BorderThickness = new Thickness(0) };
            result = UI.T("", 12, UI.Muted);
            result.TextWrapping = TextWrapping.Wrap;

            var right = UI.Col(
                Label("Định dạng đích"), ToggleRow(fmtBtns),
                Label("Chất lượng"), qRow,
                Label("Kích thước"), ToggleRow(resBtns),
                UI.Pad(go, 0, 10),
                prog, result);
            var rightCard = UI.CardBox(UI.Scroll(right), "Tùy chọn");

            var root = UI.Cols("*,300", leftCard, rightCard);
            root.Background = Brushes.Transparent;
            root.AllowDrop = true;
            root.DragOver += delegate(object s, DragEventArgs e)
            {
                e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
                e.Handled = true;
            };
            root.Drop += delegate(object s, DragEventArgs e)
            {
                var files = e.Data.GetData(DataFormats.FileDrop) as string[];
                if (files != null) AddFiles(files);
            };
            view = root;
            Sync();
            return root;
        }

        static TextBlock Label(string s)
        {
            var t = UI.T(s.ToUpperInvariant(), 11, UI.Muted);
            t.Margin = new Thickness(0, 8, 0, 4);
            return t;
        }

        static Button[] MakeToggles(string[] names, Action<int> pick)
        {
            var bs = new Button[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                int k = i;
                bs[i] = UI.Btn(names[i], delegate { pick(k); });
                bs[i].Padding = new Thickness(8, 5, 8, 5);
                bs[i].Margin = new Thickness(0, 0, 4, 0);
            }
            return bs;
        }

        static UIElement ToggleRow(Button[] bs)
        {
            var w = new WrapPanel();
            foreach (var b in bs) w.Children.Add(b);
            return w;
        }

        static void Mark(Button[] bs, int sel)
        {
            for (int i = 0; i < bs.Length; i++)
            {
                bool on = i == sel;
                bs[i].Background = on ? UI.Primary : UI.Card2;
                bs[i].Foreground = on ? UI.OnPrimary : UI.Text;
            }
        }

        // refresh all dependent UI state
        void Sync()
        {
            Mark(fmtBtns, fmt);
            Mark(resBtns, res);
            qRow.Visibility = (fmt == 0 || fmt == 3) ? Visibility.Visible : Visibility.Collapsed;
            go.Content = "Chuyển " + items.Count.ToString(Inv) + " file";
            go.IsEnabled = !busy && items.Count > 0;
            emptyHint.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ---------- file list ----------
        void PickFiles()
        {
            if (busy) return;
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Multiselect = true,
                Filter = "Ảnh|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.webp|Tất cả|*.*"
            };
            bool ok = false;
            App.Notch.HoldOpen = true;
            try { ok = dlg.ShowDialog() == true; }
            finally { App.Notch.HoldOpen = false; }
            if (ok) AddFiles(dlg.FileNames);
        }

        void AddFiles(string[] files)
        {
            if (busy) return;
            var msgs = new List<string>();
            foreach (var f in files)
            {
                string ext = Path.GetExtension(f).ToLowerInvariant();
                string name = Path.GetFileName(f);
                if (ext == ".webp") { msgs.Add("WebP chưa được hỗ trợ: " + name); continue; }
                if (Array.IndexOf(Supported, ext) < 0) { msgs.Add("Không hỗ trợ: " + name); continue; }
                bool dup = false;
                foreach (var it in items) if (string.Equals(it.Path, f, StringComparison.OrdinalIgnoreCase)) dup = true;
                if (dup) continue;
                long size = 0;
                try { size = new FileInfo(f).Length; } catch { msgs.Add("Không đọc được: " + name); continue; }
                var item = new Item { Path = f, Name = name, Ext = ext.TrimStart('.').ToUpperInvariant(), Size = size };
                items.Add(item);
                list.Children.Add(BuildRow(item));
            }
            info.Text = string.Join("\n", msgs.ToArray());
            result.Text = "";
            Sync();
        }

        UIElement BuildRow(Item it)
        {
            it.Status = UI.T("", 11, UI.Muted);
            var rm = UI.IconBtn("", "Xóa khỏi danh sách", null);
            var line = UI.Cols("*,48,70,auto",
                UI.Col(UI.T(it.Name, 13), it.Status),
                UI.T(it.Ext, 12, UI.Muted), UI.T(FormatSize(it.Size), 12, UI.Muted), rm);
            line.Margin = new Thickness(0, 2, 0, 2);
            rm.Click += delegate
            {
                if (busy) return;
                items.Remove(it);
                list.Children.Remove(line);
                Sync();
            };
            return line;
        }

        void ClearAll()
        {
            if (busy) return;
            items.Clear();
            list.Children.Clear();
            info.Text = ""; result.Text = "";
            Sync();
        }

        static string FormatSize(long b)
        {
            if (b < 1024) return b.ToString(Inv) + " B";
            if (b < 1024 * 1024) return (b / 1024.0).ToString("0.#", Inv) + " KB";
            return (b / 1048576.0).ToString("0.##", Inv) + " MB";
        }

        // ---------- conversion ----------
        void StartConvert()
        {
            if (busy || items.Count == 0) return;
            busy = true;
            var snap = new List<Item>(items);
            int f = fmt, r = res, q = (int)quality.Value;
            foreach (var it in snap) { it.Status.Text = "Đang chờ…"; it.Status.Foreground = UI.Muted; }
            prog.Maximum = snap.Count; prog.Value = 0; prog.Visibility = Visibility.Visible;
            result.Text = "Đang chuyển…"; result.Foreground = UI.Muted;
            Sync();
            var disp = view.Dispatcher;

            var th = new Thread(delegate()
            {
                long before = 0, after = 0; int okCount = 0, done = 0;
                foreach (var it in snap)
                {
                    var item = it;
                    string msg; bool good = false;
                    try
                    {
                        string outPath = ConvertOne(item.Path, f, r, q);
                        long outLen = new FileInfo(outPath).Length;
                        before += item.Size; after += outLen; okCount++; good = true;
                        msg = "Đã lưu: " + Path.GetFileName(outPath);
                    }
                    catch (Exception e)
                    {
                        Store.Log(e);
                        msg = "Lỗi: " + e.Message;
                    }
                    done++;
                    int d = done; bool g = good; string m = msg;
                    disp.BeginInvoke(new Action(delegate
                    {
                        item.Status.Text = m;
                        item.Status.Foreground = g ? UI.Ok : UI.Danger;
                        prog.Value = d;
                    }));
                }
                long b = before, a = after; int oc = okCount, total = snap.Count;
                disp.BeginInvoke(new Action(delegate
                {
                    busy = false;
                    prog.Visibility = Visibility.Collapsed;
                    result.Text = "Xong " + oc.ToString(Inv) + "/" + total.ToString(Inv) + " file"
                        + (oc > 0 ? " · " + FormatSize(b) + " → " + FormatSize(a) : "");
                    result.Foreground = oc == total ? UI.Ok : UI.Accent;
                    Sync();
                    if (oc > 0) App.Notch.Flash("Đã chuyển " + oc.ToString(Inv) + " file", 2, UI.Ok);
                }));
            });
            th.IsBackground = true;
            th.SetApartmentState(ApartmentState.STA);
            th.Start();
        }

        // runs on the worker thread; returns the output path
        static string ConvertOne(string path, int f, int res, int quality)
        {
            BitmapSource src = Load(path);
            src = Resize(src, res);
            string dir = Path.GetDirectoryName(path);
            string baseName = Path.GetFileNameWithoutExtension(path);
            byte[] bytes; string ext;
            if (f == 0) { bytes = EncodeJpeg(Flatten(src), quality); ext = ".jpg"; }
            else if (f == 1) { bytes = EncodePng(src); ext = ".png"; }
            else if (f == 2) { bytes = BuildIco(src); ext = ".ico"; }
            else
            {
                var flat = Flatten(src);
                bytes = BuildPdf(EncodeJpeg(flat, quality), flat.PixelWidth, flat.PixelHeight);
                ext = ".pdf";
            }
            return WriteUnique(dir, baseName, ext, bytes);
        }

        static BitmapSource Load(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var dec = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                BitmapSource fr = dec.Frames[0];
                fr.Freeze();
                return fr;
            }
        }

        static BitmapSource Resize(BitmapSource s, int mode)
        {
            double k = 1;
            if (mode == 1) k = 0.5;
            else if (mode == 2) k = 0.25;
            else if (mode == 3 && s.PixelWidth > 1920) k = 1920.0 / s.PixelWidth;
            if (k >= 1) return s;
            var t = new TransformedBitmap(s, new ScaleTransform(k, k));
            t.Freeze();
            return t;
        }

        // composite over white, 96 dpi, pixel-exact: result is opaque
        static BitmapSource Flatten(BitmapSource src)
        {
            int w = Math.Max(1, src.PixelWidth), h = Math.Max(1, src.PixelHeight);
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
                dc.DrawImage(src, new Rect(0, 0, w, h));
            }
            var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            return rtb;
        }

        static byte[] EncodeJpeg(BitmapSource s, int q)
        {
            var enc = new JpegBitmapEncoder { QualityLevel = Math.Max(1, Math.Min(100, q)) };
            enc.Frames.Add(BitmapFrame.Create(s));
            using (var ms = new MemoryStream()) { enc.Save(ms); return ms.ToArray(); }
        }

        static byte[] EncodePng(BitmapSource s)
        {
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(s));
            using (var ms = new MemoryStream()) { enc.Save(ms); return ms.ToArray(); }
        }

        // ICO with one 256x256 PNG-compressed entry, image scaled to fit, transparent padding
        static byte[] BuildIco(BitmapSource src)
        {
            const int S = 256;
            double k = Math.Min((double)S / src.PixelWidth, (double)S / src.PixelHeight);
            double w = src.PixelWidth * k, h = src.PixelHeight * k;
            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
                dc.DrawImage(src, new Rect((S - w) / 2, (S - h) / 2, w, h));
            var rtb = new RenderTargetBitmap(S, S, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);
            rtb.Freeze();
            byte[] png = EncodePng(rtb);
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write((ushort)0);      // reserved
                bw.Write((ushort)1);      // type: icon
                bw.Write((ushort)1);      // image count
                bw.Write((byte)0);        // width 256
                bw.Write((byte)0);        // height 256
                bw.Write((byte)0);        // palette
                bw.Write((byte)0);        // reserved
                bw.Write((ushort)1);      // planes
                bw.Write((ushort)32);     // bits per pixel
                bw.Write((uint)png.Length);
                bw.Write((uint)22);       // data offset: 6 + 16
                bw.Write(png);
                bw.Flush();
                return ms.ToArray();
            }
        }

        static void Ascii(Stream s, string t)
        {
            var b = Encoding.ASCII.GetBytes(t);
            s.Write(b, 0, b.Length);
        }

        // Minimal single-page PDF: the JPEG is embedded as-is (DCTDecode), page size = pixels as points
        static byte[] BuildPdf(byte[] jpeg, int w, int h)
        {
            string ws = w.ToString(Inv), hs = h.ToString(Inv);
            var offs = new long[6];
            using (var ms = new MemoryStream())
            {
                Ascii(ms, "%PDF-1.4\n");
                ms.Write(new byte[] { 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A }, 0, 6);
                offs[1] = ms.Position;
                Ascii(ms, "1 0 obj\n<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
                offs[2] = ms.Position;
                Ascii(ms, "2 0 obj\n<< /Type /Pages /Kids [3 0 R] /Count 1 >>\nendobj\n");
                offs[3] = ms.Position;
                Ascii(ms, "3 0 obj\n<< /Type /Page /Parent 2 0 R /MediaBox [0 0 " + ws + " " + hs +
                    "] /Resources << /XObject << /Im0 4 0 R >> >> /Contents 5 0 R >>\nendobj\n");
                offs[4] = ms.Position;
                Ascii(ms, "4 0 obj\n<< /Type /XObject /Subtype /Image /Width " + ws + " /Height " + hs +
                    " /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length " +
                    jpeg.Length.ToString(Inv) + " >>\nstream\n");
                ms.Write(jpeg, 0, jpeg.Length);
                Ascii(ms, "\nendstream\nendobj\n");
                string content = "q " + ws + " 0 0 " + hs + " 0 0 cm /Im0 Do Q";
                offs[5] = ms.Position;
                Ascii(ms, "5 0 obj\n<< /Length " + content.Length.ToString(Inv) + " >>\nstream\n" + content +
                    "\nendstream\nendobj\n");
                long xref = ms.Position;
                var sb = new StringBuilder();
                sb.Append("xref\n0 6\n0000000000 65535 f \n");
                for (int i = 1; i <= 5; i++) sb.Append(offs[i].ToString("0000000000", Inv)).Append(" 00000 n \n");
                sb.Append("trailer\n<< /Size 6 /Root 1 0 R >>\nstartxref\n").Append(xref.ToString(Inv)).Append("\n%%EOF\n");
                Ascii(ms, sb.ToString());
                return ms.ToArray();
            }
        }

        // never overwrites: name.ext, name (1).ext, name (2).ext ...
        static string WriteUnique(string dir, string baseName, string ext, byte[] data)
        {
            for (int n = 0; n < 10000; n++)
            {
                string p = Path.Combine(dir, n == 0 ? baseName + ext : baseName + " (" + n.ToString(Inv) + ")" + ext);
                if (File.Exists(p)) continue;
                try
                {
                    using (var fs = new FileStream(p, FileMode.CreateNew, FileAccess.Write))
                        fs.Write(data, 0, data.Length);
                    return p;
                }
                catch (IOException) { if (!File.Exists(p)) throw; }
            }
            throw new IOException("Không tạo được tên file");
        }

#if DEBUG
        // 2x2 bitmap through the ICO and PDF writers, headers asserted
        static void SelfCheck()
        {
            var px = new byte[16];
            for (int i = 0; i < 16; i += 4) { px[i] = 200; px[i + 1] = 100; px[i + 2] = 50; px[i + 3] = 255; }
            BitmapSource bmp = BitmapSource.Create(2, 2, 96, 96, PixelFormats.Bgra32, null, px, 8);
            bmp.Freeze();
            byte[] ico = BuildIco(bmp);
            System.Diagnostics.Debug.Assert(ico.Length > 22 && ico[0] == 0 && ico[1] == 0 && ico[2] == 1 && ico[3] == 0, "ICO magic");
            var flat = Flatten(bmp);
            byte[] pdf = BuildPdf(EncodeJpeg(flat, 90), 2, 2);
            string head = Encoding.ASCII.GetString(pdf, 0, 5);
            System.Diagnostics.Debug.Assert(head == "%PDF-", "PDF header");
        }
#endif
    }
}
