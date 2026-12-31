using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;

namespace Sill
{
    // Dashboard: one summary tile from every module that has something to say right now. Click a tile to jump to its tab.
    public class Home : Module
    {
        readonly StackPanel grid = new StackPanel();
        public override string Title { get { return "Home"; } }
        public override string Icon { get { return ""; } }
        public override string Subtitle { get { return DateTime.Now.ToString("dddd, d MMMM", new System.Globalization.CultureInfo("vi-VN")); } }
        public override int Order { get { return 0; } }

        public override FrameworkElement CreateView() { grid.Margin = new Thickness(-4); return UI.Scroll(grid); }

        public override void OnShow()
        {
            grid.Children.Clear();
            var tiles = new List<UIElement>();
            foreach (var m in App.Modules)
            {
                FrameworkElement tile = null;
                try { if (!m.HomeEmpty) tile = m.HomeTile(); } catch (Exception e) { Store.Log(e); }
                if (tile == null) continue;
                var mod = m;
                var card = UI.Tile(tile, m.Title, m.Icon, delegate { App.Notch.Select(mod); });
                card.Margin = new Thickness(4); card.MinHeight = 132;
                tiles.Add(card);
            }
            // Up to 3 per row, spread so no row ends with a hole: 4 = 2 + 2, 5 = 3 + 2.
            int rows = (tiles.Count + 2) / 3, at = 0;
            for (int r = 0; r < rows; r++)
            {
                int n = (tiles.Count - at + rows - r - 1) / (rows - r);
                var row = new System.Windows.Controls.Primitives.UniformGrid { Rows = 1, Columns = n };
                for (int k = 0; k < n; k++) row.Children.Add(tiles[at++]);
                grid.Children.Add(row);
            }
            if (grid.Children.Count == 0) grid.Children.Add(UI.T("Chưa có công cụ nào.", 13, UI.Muted));
        }
    }
}
