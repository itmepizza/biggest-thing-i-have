using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Sill
{
    // Dashboard: one summary tile from every module that offers HomeTile(). Click a tile to jump to its tab.
    public class Home : Module
    {
        readonly UniformGrid grid = new UniformGrid { Columns = 3 };
        public override string Title { get { return "Home"; } }
        public override string Icon { get { return ""; } }
        public override string Subtitle { get { return DateTime.Now.ToString("dddd, d MMM"); } }
        public override int Order { get { return 0; } }

        public override FrameworkElement CreateView() { return UI.Scroll(grid); }

        public override void OnShow()
        {
            grid.Children.Clear();
            foreach (var m in App.Modules)
            {
                FrameworkElement tile = null;
                try { tile = m.HomeTile(); } catch (Exception e) { Store.Log(e); }
                if (tile == null) continue;
                var mod = m;
                var card = UI.CardBox(tile, m.Title);
                card.Margin = new Thickness(4); card.MinHeight = 118; card.Cursor = System.Windows.Input.Cursors.Hand;
                card.MouseLeftButtonUp += delegate { App.Notch.Select(mod); };
                grid.Children.Add(card);
            }
            if (grid.Children.Count == 0) grid.Children.Add(UI.T("Chưa có công cụ nào.", 13, UI.Muted));
        }
    }
}
