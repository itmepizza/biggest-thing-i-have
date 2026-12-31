using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Sill
{
    // Ghi chú: plain text notes and checklists, autosaved 600 ms after the last keystroke.
    public class NotesTool : Module
    {
        public class Item { public string Text = ""; public bool Done; }
        public class Note
        {
            public string Id = ""; public int Kind;           // 0 = text, 1 = checklist
            public string Title = ""; public string Body = "";
            public bool Pinned; public string Edited = "";    // sortable ISO string
            public List<Item> Items = new List<Item>();
        }
        public class Data { public List<Note> Notes = new List<Note>(); }

        Data data; Note cur; bool dirty, confirmDel;
        StackPanel listPanel = new StackPanel();
        Border editorHost = new Border(), toolbarHost = new Border();
        TextBox search;
        DispatcherTimer timer;

        public override string Title { get { return "Notes"; } }
        public override string Icon { get { return ""; } }
        public override string Subtitle { get { return "Ghi chú & checklist"; } }
        public override int Order { get { return 70; } }
        public override string Keywords { get { return "ghi chú checklist việc cần làm"; } }
        public override bool HomeEmpty { get { Ensure(); return data.Notes.Count == 0; } }

        void Ensure()
        {
            if (data != null) return;
            data = Store.Load<Data>("notes");
            if (data.Notes == null) data.Notes = new List<Note>();
            foreach (var n in data.Notes)
            {
                if (n.Items == null) n.Items = new List<Item>();
                if (n.Title == null) n.Title = "";
                if (n.Body == null) n.Body = "";
                if (n.Edited == null) n.Edited = "";
            }
        }

        static string Stamp() { return DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"); }

        static string Progress(Note n)
        {
            int done = n.Items.Count(i => i.Done);
            return done + "/" + n.Items.Count + " xong";
        }

        static string NameOf(Note n) { return string.IsNullOrWhiteSpace(n.Title) ? "(không tiêu đề)" : n.Title; }

        public override FrameworkElement CreateView()
        {
            Ensure();
            timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            timer.Tick += delegate { timer.Stop(); Flush(); };

            search = UI.Input("Tìm ghi chú...");
            search.TextChanged += delegate { RefreshList(); };

            var add = UI.MenuBtn("+ Mới", true,
                "Ghi chú", new Action(delegate { NewNote(0); }),
                "Checklist", new Action(delegate { NewNote(1); }));
            var top = UI.Cols("*,auto", search, UI.Pad(add, 6));

            var left = UI.Rows("auto,*", UI.Pad(top, 0, 0, 0, 8), UI.Scroll(listPanel));
            var right = new Border { Padding = new Thickness(14, 0, 0, 0), Child = editorHost };

            var sorted = Sorted(null);
            if (sorted.Count > 0) cur = sorted[0];
            BuildEditor();
            RefreshList();
            return UI.Cols("230,*", left, right);
        }

        public override void OnShow() { Ensure(); RefreshList(); }
        public override void OnHide() { Flush(); }

        public override FrameworkElement HomeTile()
        {
            Ensure();
            if (data.Notes.Count == 0) return UI.T("Chưa có ghi chú", 13, UI.Muted);
            var n = data.Notes.OrderByDescending(x => x.Edited).First();
            string sub = n.Kind == 1 ? Progress(n) : FirstLine(n.Body);
            return UI.Col(UI.T(NameOf(n), 14, null, true), UI.T(sub, 12, UI.Muted));
        }

        static string FirstLine(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int i = s.IndexOf('\n');
            return (i < 0 ? s : s.Substring(0, i)).Trim();
        }

        // ---- data ops ----
        List<Note> Sorted(string q)
        {
            IEnumerable<Note> src = data.Notes;
            if (!string.IsNullOrWhiteSpace(q))
            {
                q = q.Trim();
                src = src.Where(n => n.Title.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0
                    || n.Body.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0
                    || n.Items.Any(i => i.Text != null && i.Text.IndexOf(q, StringComparison.CurrentCultureIgnoreCase) >= 0));
            }
            return src.OrderByDescending(n => n.Pinned).ThenByDescending(n => n.Edited).ToList();
        }

        void Touch()
        {
            dirty = true;
            if (timer == null) return;
            timer.Stop(); timer.Start();
        }

        void Flush()
        {
            if (timer != null) timer.Stop();
            if (!dirty || data == null) return;
            dirty = false;
            if (cur != null) cur.Edited = Stamp();
            Store.Save("notes", data);
            RefreshList();
        }

        void NewNote(int kind)
        {
            Flush();
            var n = new Note { Id = Guid.NewGuid().ToString("N"), Kind = kind, Edited = Stamp() };
            if (kind == 1) n.Items.Add(new Item());
            data.Notes.Add(n);
            cur = n; confirmDel = false;
            Store.Save("notes", data);
            if (search != null) search.Text = "";
            BuildEditor(); RefreshList();
            editorHost.Dispatcher.BeginInvoke(new Action(delegate
            {
                var tb = editorHost.Tag as TextBox;
                if (tb != null) tb.Focus();
            }), DispatcherPriority.Input);
        }

        void Select(Note n)
        {
            if (n == cur) return;
            Flush();
            cur = n; confirmDel = false;
            BuildEditor(); RefreshList();
        }

        // ---- list ----
        void RefreshList()
        {
            if (data == null) return;
            listPanel.Children.Clear();
            var items = Sorted(search == null ? null : search.Text);
            if (items.Count == 0)
            {
                bool searching = search != null && !string.IsNullOrWhiteSpace(search.Text);
                var e = UI.T(searching ? "Không tìm thấy." : "Chưa có ghi chú. Bấm + Mới để tạo.", 12, UI.Muted);
                e.TextWrapping = TextWrapping.Wrap; e.Margin = new Thickness(4, 8, 4, 0);
                listPanel.Children.Add(e);
                return;
            }
            foreach (var n in items)
            {
                var note = n;
                var title = UI.T((note.Pinned ? "📌 " : "") + NameOf(note), 13, null, true);
                var sub = UI.T(note.Kind == 1 ? Progress(note) : (FirstLine(note.Body).Length == 0 ? "Trống" : FirstLine(note.Body)), 11, UI.Muted);
                var box = new Border
                {
                    CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 1, 6, 1),
                    Background = note == cur ? UI.Card2 : UI.Card, Cursor = Cursors.Hand, Child = UI.Col(title, sub)
                };
                box.MouseLeftButtonUp += delegate { Select(note); };
                listPanel.Children.Add(box);
            }
        }

        // ---- editor ----
        void BuildEditor()
        {
            editorHost.Tag = null;
            if (cur == null)
            {
                var m = UI.T("Chọn hoặc tạo một ghi chú.", 13, UI.Muted);
                m.HorizontalAlignment = HorizontalAlignment.Center;
                editorHost.Child = m;
                return;
            }
            var note = cur;
            var title = UI.Input("Tiêu đề");
            title.FontSize = 16; title.FontWeight = FontWeights.SemiBold;
            title.Text = note.Title;
            title.TextChanged += delegate { note.Title = title.Text; Touch(); };
            editorHost.Tag = title;

            FrameworkElement body;
            if (note.Kind == 1) body = BuildChecklist(note);
            else
            {
                var tb = UI.Input("Viết gì đó...", true);
                tb.Text = note.Body; tb.VerticalContentAlignment = VerticalAlignment.Top;
                tb.TextChanged += delegate { note.Body = tb.Text; Touch(); };
                body = tb;
            }
            body.Margin = new Thickness(0, 8, 0, 8);
            BuildToolbar();
            editorHost.Child = UI.Rows("auto,*,auto", title, body, toolbarHost);
        }

        void BuildToolbar()
        {
            if (cur == null) return;
            var note = cur;
            var pin = UI.Ghost(note.Pinned ? "Bỏ ghim" : "Ghim", delegate
            {
                note.Pinned = !note.Pinned; Touch(); Flush(); BuildToolbar();
            });
            pin.ToolTip = "Ghim lên đầu danh sách";
            var copy = UI.Ghost("Chép", delegate { CopyNote(note); });
            copy.ToolTip = "Chép nội dung dạng văn bản";
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(pin); copy.Margin = new Thickness(6, 0, 0, 0); row.Children.Add(copy);
            if (!confirmDel)
            {
                var del = UI.Ghost("Xóa", delegate { confirmDel = true; BuildToolbar(); });
                del.Margin = new Thickness(6, 0, 0, 0); del.Foreground = UI.Danger;
                row.Children.Add(del);
            }
            else
            {
                var q = UI.T("Xóa ghi chú này?", 12, UI.Danger); q.Margin = new Thickness(12, 0, 6, 0);
                var yes = UI.Btn("Xóa luôn", delegate { DeleteNote(note); });
                yes.Background = UI.Danger; yes.Foreground = UI.OnPrimary;
                var no = UI.Ghost("Hủy", delegate { confirmDel = false; BuildToolbar(); });
                no.Margin = new Thickness(6, 0, 0, 0);
                row.Children.Add(q); row.Children.Add(yes); row.Children.Add(no);
            }
            toolbarHost.Child = row;
        }

        void DeleteNote(Note n)
        {
            if (timer != null) timer.Stop();
            dirty = false; confirmDel = false;
            data.Notes.Remove(n);
            Store.Save("notes", data);
            var next = Sorted(null);
            cur = next.Count > 0 ? next[0] : null;
            BuildEditor(); RefreshList();
        }

        void CopyNote(Note n)
        {
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(n.Title)) sb.AppendLine(n.Title);
            if (n.Kind == 1)
                foreach (var i in n.Items) sb.AppendLine((i.Done ? "[x] " : "[ ] ") + i.Text);
            else sb.Append(n.Body);
            try
            {
                Clipboard.SetText(sb.ToString());
                App.Notch.Flash("Đã chép ghi chú", 2, UI.Primary);
            }
            catch (Exception e) { Store.Log(e); App.Notch.Flash("Không chép được", 2, UI.Danger); }
        }

        // ---- checklist ----
        FrameworkElement BuildChecklist(Note note)
        {
            var rows = new StackPanel();
            var add = UI.Btn("+ Thêm việc", null);
            add.HorizontalAlignment = HorizontalAlignment.Left; add.Margin = new Thickness(0, 6, 0, 0);
            var wrap = new StackPanel(); wrap.Children.Add(rows); wrap.Children.Add(add);
            add.Click += delegate
            {
                note.Items.Add(new Item()); Touch();
                BuildRows(note, rows, note.Items.Count - 1);
            };
            BuildRows(note, rows, -1);
            return UI.Scroll(wrap);
        }

        void BuildRows(Note note, StackPanel rows, int focusIdx)
        {
            rows.Children.Clear();
            var boxes = new List<TextBox>();
            foreach (var item in note.Items)
            {
                var it = item;
                var cb = new CheckBox { IsChecked = it.Done, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0) };
                var tb = UI.Input("Việc cần làm");
                tb.Background = Brushes.Transparent; tb.Padding = new Thickness(4, 6, 4, 6); tb.Text = it.Text ?? "";
                ApplyDone(tb, it.Done);
                cb.ToolTip = "Đánh dấu xong";
                cb.Click += delegate { it.Done = cb.IsChecked == true; ApplyDone(tb, it.Done); Touch(); };
                tb.TextChanged += delegate { it.Text = tb.Text; Touch(); };
                tb.PreviewKeyDown += delegate(object s, KeyEventArgs e)
                {
                    int idx = note.Items.IndexOf(it);
                    if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None)
                    {
                        note.Items.Insert(idx + 1, new Item()); Touch();
                        BuildRows(note, rows, idx + 1); e.Handled = true;
                    }
                    else if (e.Key == Key.Back && tb.Text.Length == 0 && note.Items.Count > 1)
                    {
                        note.Items.RemoveAt(idx); Touch();
                        BuildRows(note, rows, Math.Max(0, idx - 1)); e.Handled = true;
                    }
                };
                boxes.Add(tb);
                var row = UI.Cols("auto,*", cb, tb);
                row.Margin = new Thickness(0, 1, 6, 1);
                rows.Children.Add(row);
            }
            if (focusIdx >= 0 && focusIdx < boxes.Count)
            {
                var f = boxes[focusIdx];
                rows.Dispatcher.BeginInvoke(new Action(delegate { f.Focus(); f.CaretIndex = f.Text.Length; }), DispatcherPriority.Input);
            }
        }

        static void ApplyDone(TextBox tb, bool done)
        {
            tb.TextDecorations = done ? TextDecorations.Strikethrough : null;
            tb.Opacity = done ? 0.5 : 1.0;
        }
    }
}
