using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Sill
{
    // "All tools" page: every tool with its name, filtered as you type. Also the place to choose what sits on the top bar.
    // Keys: arrows move, Enter opens. Search ignores Vietnamese accents, so "lich" finds Calendar.
    public class Launcher
    {
        const int Columns = 6;
        readonly List<Module> mods;
        readonly Action<Module> pick;
        readonly UniformGrid grid = new UniformGrid { Columns = Columns, VerticalAlignment = VerticalAlignment.Top };
        readonly TextBox query = UI.Input("Tìm công cụ...");
        readonly TextBlock note = UI.T("", 12, UI.Muted);
        readonly Button edit;
        readonly List<Module> shown = new List<Module>();
        int sel = -1;
        bool editing;

        public readonly FrameworkElement View;

        public Launcher(List<Module> modules, Action<Module> onPick)
        {
            mods = modules.Where(m => m.Title != "Home").ToList();
            pick = onPick;
            System.Windows.Automation.AutomationProperties.SetName(query, "Tìm công cụ");
            query.TextChanged += delegate { sel = query.Text.Trim().Length > 0 ? 0 : -1; Build(); };
            query.PreviewKeyDown += OnKey;
            edit = UI.Ghost("Sửa thanh trên", delegate { editing = !editing; Build(); });
            note.Margin = new Thickness(12, 0, 0, 0);
            query.Width = 260;
            var top = UI.Cols("auto,*,auto", query, note, edit);
            View = UI.Rows("auto,*", UI.Pad(top, 0, 0, 0, 10), UI.Scroll(grid));
        }

        public void Show()
        {
            editing = false; sel = -1;
            if (query.Text.Length > 0) query.Text = ""; else Build();
            query.Focus();
        }

        void Build()
        {
            string q = Plain(query.Text.Trim());
            shown.Clear();
            shown.AddRange(mods.Where(m => q.Length == 0 || Plain(m.Title + " " + m.Keywords).Contains(q)));
            if (sel >= shown.Count) sel = shown.Count - 1;

            grid.Children.Clear();
            for (int i = 0; i < shown.Count; i++) grid.Children.Add(Item(shown[i], i == sel));
            edit.Content = editing ? "Xong" : "Sửa thanh trên";
            edit.Foreground = editing ? UI.Primary : UI.Muted;
            note.Text = editing ? "Chọn tối đa " + SettingsTool.MaxPinned + " công cụ hiện trên thanh"
                : shown.Count == 0 ? "Không có công cụ nào khớp" : "";
        }

        UIElement Item(Module m, bool selected)
        {
            bool on = editing && SettingsTool.IsPinned(m.Title);
            var icon = UI.Icon(m.Icon, 20, on ? UI.Primary : UI.Text);
            var name = UI.T(m.Title, 12, on ? UI.Text : UI.Muted);
            name.HorizontalAlignment = HorizontalAlignment.Center; name.Margin = new Thickness(0, 9, 0, 0);
            var b = new Button
            {
                Content = UI.Col(icon, name), Padding = new Thickness(4, 14, 4, 12), Margin = new Thickness(3),
                Background = on || selected ? UI.Card2 : UI.Card
            };
            System.Windows.Automation.AutomationProperties.SetName(b,
                !editing ? m.Title : m.Title + (on ? ", đang trên thanh" : ", chưa trên thanh"));
            var mod = m;
            b.Click += delegate { Choose(mod); };
            return b;
        }

        void Choose(Module m)
        {
            if (!editing) { pick(m); return; }
            if (!SettingsTool.TogglePinned(m.Title)) { note.Text = "Thanh đã đủ " + SettingsTool.MaxPinned + ". Bỏ bớt một công cụ trước."; note.Foreground = UI.Accent; return; }
            note.Foreground = UI.Muted;
            Build();
        }

        void OnKey(object s, KeyEventArgs e)
        {
            int step = e.Key == Key.Down ? Columns : e.Key == Key.Up ? -Columns
                : query.Text.Length > 0 ? 0   // with text in the box, left/right belong to the caret
                : e.Key == Key.Right ? 1 : e.Key == Key.Left ? -1 : 0;
            if (e.Key == Key.Enter && shown.Count > 0) { Choose(shown[Math.Max(0, sel)]); e.Handled = true; }
            else if (step != 0 && shown.Count > 0)
            {
                int next = sel < 0 ? 0 : sel + step;
                if (next >= 0 && next < shown.Count) sel = next;
                Build(); e.Handled = true;
            }
        }

        // Lower case, no accents: "Lịch" -> "lich".
        static string Plain(string s)
        {
            var sb = new StringBuilder();
            foreach (char c in s.ToLowerInvariant().Replace('đ', 'd').Normalize(NormalizationForm.FormD))
                if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
            return sb.ToString();
        }
    }
}
