using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace Sill
{
    // Drop: MOCK-UP only. Shows a placeholder QR, the PC address and a PIN. Nothing is really sent or received.
    public class DropTool : Module
    {
        const int N = 21;

        public override string Title { get { return "Drop"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 85; } }

        readonly List<string> files = new List<string>();
        readonly Random rng = new Random();
        TextBlock pinText, sendStatus;
        StackPanel sendList;
        UIElement sendPanel, recvPanel;
        Button tabSend, tabRecv;

        public override FrameworkElement CreateView()
        {
            string ip = LocalIp();

            var qrBox = new Border
            {
                Background = UI.Bg, CornerRadius = new CornerRadius(8), Padding = new Thickness(5),
                HorizontalAlignment = HorizontalAlignment.Center, Child = MakeQr()
            };
            var ipText = UI.T(ip, 12, UI.Text);
            ipText.HorizontalAlignment = HorizontalAlignment.Center;
            ipText.Margin = new Thickness(0, 6, 0, 0);

            pinText = UI.T("", 16, UI.Primary, true);
            NewPin();
            var pinRow = UI.Row(pinText, UI.Pad(UI.Btn("Đổi PIN", NewPin), 10, 0, 0, 0));

            var left = UI.CardBox(UI.Col(qrBox, ipText, UI.Pad(pinRow, 0, 6, 0, 0)), "Kết nối");
            left.Margin = new Thickness(0, 0, 8, 0);

            tabSend = UI.Btn("Gửi sang điện thoại", delegate { ShowTab(true); });
            tabRecv = UI.Btn("Nhận từ điện thoại", delegate { ShowTab(false); });
            var tabs = UI.Pad(UI.Row(tabSend, UI.Pad(tabRecv, 6, 0, 0, 0)), 0, 0, 0, 8);

            sendPanel = BuildSend();
            recvPanel = BuildRecv();
            var panels = new Grid();
            panels.Children.Add(sendPanel);
            panels.Children.Add(recvPanel);

            var body = new DockPanel();
            DockPanel.SetDock(tabs, Dock.Top);
            body.Children.Add(tabs);
            body.Children.Add(panels);
            var right = UI.CardBox(body, "Chuyển file");

            var badge = new Border
            {
                Background = UI.Card2, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 3),
                HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 8),
                Child = UI.T("Bản mô phỏng: chưa gửi file thật", 11, UI.Accent)
            };

            var root = new DockPanel();
            DockPanel.SetDock(badge, Dock.Top);
            root.Children.Add(badge);
            root.Children.Add(UI.Cols("230,*", left, right));

            ShowTab(true);
            return root;
        }

        UIElement BuildSend()
        {
            var zoneText = UI.T("Kéo file từ PC vào đây", 13, UI.Muted);
            zoneText.HorizontalAlignment = HorizontalAlignment.Center;
            var zone = new Border
            {
                AllowDrop = true, Background = UI.Bg, BorderBrush = UI.Line, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Height = 64, Margin = new Thickness(0, 0, 0, 8), Child = zoneText
            };
            zone.DragEnter += OnDragOver;
            zone.DragOver += OnDragOver;
            zone.Drop += OnDrop;

            sendList = new StackPanel();
            sendStatus = UI.T("", 12, UI.Muted);
            sendStatus.Margin = new Thickness(10, 0, 0, 0);
            var sendBar = UI.Pad(UI.Row(UI.Btn("Gửi", SendMock, true), sendStatus), 0, 8, 0, 0);

            var dp = new DockPanel();
            DockPanel.SetDock(zone, Dock.Top);
            DockPanel.SetDock(sendBar, Dock.Bottom);
            dp.Children.Add(zone);
            dp.Children.Add(sendBar);
            dp.Children.Add(UI.Scroll(sendList));
            RebuildList();
            return dp;
        }

        UIElement BuildRecv()
        {
            var g = new Grid();
            var empty = UI.T("Chưa có file nào", 13, UI.Muted);
            empty.HorizontalAlignment = HorizontalAlignment.Center;
            g.Children.Add(empty);
            return g;
        }

        void ShowTab(bool send)
        {
            sendPanel.Visibility = send ? Visibility.Visible : Visibility.Collapsed;
            recvPanel.Visibility = send ? Visibility.Collapsed : Visibility.Visible;
            MarkTab(tabSend, send);
            MarkTab(tabRecv, !send);
        }

        static void MarkTab(Button b, bool on)
        {
            b.Background = on ? UI.Primary : UI.Card2;
            b.Foreground = on ? UI.OnPrimary : UI.Text;
            b.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
        }

        void OnDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
            e.Handled = true;
        }

        void OnDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            string[] paths = (string[])e.Data.GetData(DataFormats.FileDrop);
            foreach (string p in paths)
                if (File.Exists(p) && !files.Contains(p)) files.Add(p);
            RebuildList();
            e.Handled = true;
        }

        void RebuildList()
        {
            sendList.Children.Clear();
            if (files.Count == 0)
            {
                sendList.Children.Add(UI.T("Chưa chọn file nào.", 12, UI.Muted));
                return;
            }
            for (int i = 0; i < files.Count; i++)
            {
                int idx = i;
                string p = files[i];
                var name = UI.T(System.IO.Path.GetFileName(p), 13, UI.Text);
                var size = UI.T(SizeText(p), 11, UI.Muted);
                size.Margin = new Thickness(8, 0, 4, 0);
                var rm = UI.IconBtn("", "Bỏ", delegate { files.RemoveAt(idx); RebuildList(); });
                var row = UI.Cols("*,auto,auto", name, size, rm);
                sendList.Children.Add(new Border
                {
                    Background = UI.Card2, CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(10, 4, 4, 4), Margin = new Thickness(0, 0, 0, 6), Child = row
                });
            }
        }

        void SendMock()
        {
            sendStatus.Text = "Bản mô phỏng: chưa gửi được";
        }

        void NewPin()
        {
            pinText.Text = "PIN: " + rng.Next(1000, 10000).ToString();
        }

        static string SizeText(string p)
        {
            long b = 0;
            try { b = new FileInfo(p).Length; } catch (Exception) { }
            if (b < 1024) return b + " B";
            if (b < 1048576) return (b / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " KB";
            return (b / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        }

        static string LocalIp()
        {
            try
            {
                foreach (System.Net.IPAddress a in System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName()))
                    if (a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && !System.Net.IPAddress.IsLoopback(a))
                        return a.ToString();
            }
            catch (Exception) { }
            return "Không có mạng";
        }

        // Placeholder QR: 21 x 21 modules, finder patterns in three corners, timing row/column,
        // the rest filled from Random(11). Light modules on the dark background.
        static UniformGrid MakeQr()
        {
            var on = new bool[N, N];
            var reserved = new bool[N, N];
            int[,] origins = { { 0, 0 }, { 0, N - 7 }, { N - 7, 0 } };
            for (int k = 0; k < 3; k++)
            {
                int r0 = origins[k, 0], c0 = origins[k, 1];
                for (int r = -1; r <= 7; r++)
                    for (int c = -1; c <= 7; c++)
                    {
                        int rr = r0 + r, cc = c0 + c;
                        if (rr < 0 || cc < 0 || rr >= N || cc >= N) continue;
                        reserved[rr, cc] = true;
                        bool inside = r >= 0 && r <= 6 && c >= 0 && c <= 6;
                        on[rr, cc] = inside && (r == 0 || r == 6 || c == 0 || c == 6 || (r >= 2 && r <= 4 && c >= 2 && c <= 4));
                    }
            }
            for (int i = 8; i < N - 8; i++)
            {
                reserved[6, i] = true; on[6, i] = i % 2 == 0;
                reserved[i, 6] = true; on[i, 6] = i % 2 == 0;
            }

            var rnd = new Random(11);
            var grid = new UniformGrid { Columns = N, Rows = N, Width = 126, Height = 126 };
            for (int r = 0; r < N; r++)
                for (int c = 0; c < N; c++)
                {
                    if (!reserved[r, c]) on[r, c] = rnd.Next(2) == 0;
                    grid.Children.Add(new Rectangle
                    {
                        Fill = on[r, c] ? UI.Text : Brushes.Transparent,
                        Margin = new Thickness(0.5)
                    });
                }
            return grid;
        }
    }
}
