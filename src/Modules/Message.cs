using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Sill
{
    // Show a short custom message on the idle notch pill.
    public class MessageTool : Module
    {
        public class Cfg
        {
            public string Text { get; set; }
            public int Color { get; set; }
            public int Dur { get; set; }
            public List<string> Recent { get; set; }
            public Cfg() { Text = ""; Dur = 1; Recent = new List<string>(); }
        }

        static readonly int[] Secs = { 3, 5, 10, 0 };
        static readonly string[] DurNames = { "3 giây", "5 giây", "10 giây", "Giữ đến khi tắt" };
        static readonly string[] ColNames = { "Xanh ngọc", "Cam", "Đỏ", "Xanh lá", "Trắng", "Xanh dương", "Tím" };
        readonly Brush[] cols = { UI.Primary, UI.Accent, UI.Danger, UI.Ok, UI.Text, UI.B("#60A5FA"), UI.B("#C084FC") };

        Cfg cfg = new Cfg();
        bool keepOn;
        TextBox input;
        TextBlock counter, status, previewTx;
        readonly Border[] swatches = new Border[7];
        readonly Button[] durBtns = new Button[4];
        WrapPanel chips;

        public override string Title { get { return "Message"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 120; } }

        public override void Start()
        {
            cfg = Store.Load<Cfg>("message");
            if (cfg.Recent == null) cfg.Recent = new List<string>();
            if (cfg.Text == null) cfg.Text = "";
            if (cfg.Color < 0 || cfg.Color >= cols.Length) cfg.Color = 0;
            if (cfg.Dur < 0 || cfg.Dur >= Secs.Length) cfg.Dur = 1;
        }

        public override FrameworkElement CreateView()
        {
            input = UI.Input("Nhập tin nhắn ngắn...");
            input.MaxLength = 60; input.Text = cfg.Text;
            input.TextChanged += delegate { UpdatePreview(); };
            input.KeyDown += delegate(object o, KeyEventArgs e) { if (e.Key == Key.Enter) Show(); };
            counter = UI.T("", 11, UI.Muted); counter.HorizontalAlignment = HorizontalAlignment.Right;

            var swRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 10) };
            for (int i = 0; i < cols.Length; i++)
            {
                int k = i;
                var sw = new Border
                {
                    Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = cols[i], Cursor = Cursors.Hand,
                    Margin = new Thickness(0, 0, 8, 0), ToolTip = ColNames[i]
                };
                System.Windows.Automation.AutomationProperties.SetName(sw, ColNames[i]);
                sw.MouseLeftButtonUp += delegate { cfg.Color = k; Paint(); Save(); };
                swatches[i] = sw; swRow.Children.Add(sw);
            }

            var durRow = new WrapPanel { Margin = new Thickness(0, 4, 0, 10) };
            for (int i = 0; i < Secs.Length; i++)
            {
                int k = i;
                var b = UI.Btn(DurNames[i], delegate { cfg.Dur = k; Paint(); Save(); });
                b.Margin = new Thickness(0, 0, 6, 4); b.Padding = new Thickness(10, 5, 10, 5);
                durBtns[i] = b; durRow.Children.Add(b);
            }

            status = UI.T("", 12, UI.Muted); status.Margin = new Thickness(10, 0, 0, 0);
            var actions = UI.Row(UI.Btn("Hiện", Show, true), UI.Pad(UI.Btn("Tắt", Clear), 8), status);

            var left = UI.Col(input, counter, UI.T("Màu", 11, UI.Muted), swRow, UI.T("Thời gian hiện", 11, UI.Muted), durRow, actions);
            left.Margin = new Thickness(4, 4, 12, 4);

            previewTx = UI.T("", 13, cols[0]);
            previewTx.HorizontalAlignment = HorizontalAlignment.Center;
            var pill = new Border
            {
                Background = Brushes.Black, CornerRadius = new CornerRadius(15), Height = 30, Padding = new Thickness(14, 0, 14, 0),
                HorizontalAlignment = HorizontalAlignment.Center, MinWidth = 120, MaxWidth = 280, Child = previewTx
            };
            var previewCard = UI.CardBox(pill, "Xem trước");

            chips = new WrapPanel();
            var recentCard = UI.CardBox(UI.Scroll(chips), "Gần đây");
            recentCard.Margin = new Thickness(0, 8, 0, 0);
            recentCard.Height = 130;
            var right = UI.Col(previewCard, recentCard);
            right.Margin = new Thickness(0, 4, 4, 4);

            var root = UI.Cols("*,300", left, right);
            Paint(); UpdatePreview(); BuildChips();
            return root;
        }

        void Save() { cfg.Text = input != null ? input.Text : cfg.Text; Store.Save("message", cfg); }

        void Paint()
        {
            for (int i = 0; i < swatches.Length; i++)
                swatches[i].Child = i == cfg.Color ? UI.Icon("", 13, UI.Bg) : null;
            for (int i = 0; i < durBtns.Length; i++)
            {
                bool on = i == cfg.Dur;
                durBtns[i].Background = on ? UI.Primary : UI.Card2;
                durBtns[i].Foreground = on ? UI.OnPrimary : UI.Text;
            }
            previewTx.Foreground = cols[cfg.Color];
        }

        void UpdatePreview()
        {
            int n = input.Text.Length;
            counter.Text = n + "/60";
            counter.Foreground = n >= 55 ? UI.Accent : UI.Muted;
            previewTx.Text = input.Text.Trim().Length == 0 ? "Sill" : input.Text.Trim();
        }

        void BuildChips()
        {
            chips.Children.Clear();
            if (cfg.Recent.Count == 0) { chips.Children.Add(UI.T("Chưa có tin nhắn gần đây", 12, UI.Muted)); return; }
            foreach (var r in cfg.Recent)
            {
                string full = r;
                string label = full.Length > 20 ? full.Substring(0, 19) + "…" : full;
                var b = UI.Btn(label, delegate { input.Text = full; input.Focus(); input.CaretIndex = input.Text.Length; });
                b.ToolTip = full; b.FontSize = 12; b.Padding = new Thickness(10, 4, 10, 4); b.Margin = new Thickness(0, 0, 6, 6);
                chips.Children.Add(b);
            }
        }

        void SetStatus(string t, Brush b) { status.Text = t; status.Foreground = b; }

        void Show()
        {
            string text = input.Text.Trim();
            if (text.Length == 0) { SetStatus("Nhập nội dung trước", UI.Danger); return; }
            cfg.Recent.Remove(text);
            cfg.Recent.Insert(0, text);
            while (cfg.Recent.Count > 5) cfg.Recent.RemoveAt(cfg.Recent.Count - 1);
            Save(); BuildChips();
            try
            {
                int secs = Secs[cfg.Dur];
                App.Notch.SetLive("message", null);
                if (secs > 0) { keepOn = false; App.Notch.Flash(text, secs, cols[cfg.Color]); SetStatus("Đang hiện " + secs + " giây", UI.Ok); }
                else { keepOn = true; App.Notch.SetLive("message", text); SetStatus("Đang hiện, bấm Tắt để ẩn", UI.Ok); }
            }
            catch (Exception e) { Store.Log(e); SetStatus("Không hiện được", UI.Danger); }
        }

        void Clear()
        {
            keepOn = false;
            try { App.Notch.SetLive("message", null); } catch (Exception e) { Store.Log(e); }
            SetStatus("Đã tắt", UI.Muted);
        }

        public override FrameworkElement HomeTile()
        {
            string t = cfg.Recent.Count > 0 ? cfg.Recent[0] : "";
            if (t.Length == 0) return UI.T("Chưa có tin nhắn", 13, UI.Muted);
            return UI.Col(UI.T(t, 15, cols[cfg.Color], true), UI.Pad(UI.T(keepOn ? "Đang hiện" : "Tin gần nhất", 12, UI.Muted), 0, 6));
        }
    }
}
