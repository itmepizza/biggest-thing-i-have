using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Sill
{
    // Fixed transparent window at the top-centre of the primary screen. Transparent pixels are click-through,
    // so only the pill (idle) or the panel (open) ever takes the mouse.
    public class NotchWindow : Window
    {
        const double W = 840, H = 360, PanelH = 348;
        const double ExpW = 340, ExpH = 26;
        const double RestScaleX = 0.75, RestScaleY = 0.90, RestOpacity = 0.85, RestH = 6.0;
        const double RestSlideY = RestH - ExpH * RestScaleY;   // -17.4

        readonly List<Module> mods;
        readonly Dictionary<Module, FrameworkElement> views = new Dictionary<Module, FrameworkElement>();
        // Top bar: Home + the user's pinned tools + "all tools". Every tool owns a tab; only those (and the open one) are visible.
        class Tab { public Button Btn; public TextBlock Icon, Label; }
        readonly Dictionary<Module, Tab> tabs = new Dictionary<Module, Tab>();
        Tab allTab; Launcher launcher; bool launcherOpen;
        Button pinBtn;
        class LiveItem { public string Key, Text; public Brush Color; }
        readonly List<LiveItem> live = new List<LiveItem>();
        readonly Border pill, panel, peekHit;
        readonly ScaleTransform pillScale = new ScaleTransform(RestScaleX, RestScaleY);
        readonly TranslateTransform pillSlide = new TranslateTransform(0, RestSlideY);   // Dynamic Island slide: resting value sits above the top edge
        readonly SolidColorBrush pillBg = new SolidColorBrush(Color.FromRgb(0, 0, 0));   // #000000 solid black (animated/synced to UI.Bg below)
        readonly TextBlock pillText, pillRight, subtitle;   // pill: left = music and the rest, right = timer
        readonly Grid pillRow;
        readonly Border pillTextClip;
        readonly TranslateTransform pillTextShift = new TranslateTransform(0, 0);
        readonly Canvas pillTextCanvas;
        const double MarqueeGap = 48.0;   // khoảng trống giữa 2 lần lặp
        readonly StackPanel pillMarquee = new StackPanel { Orientation = Orientation.Horizontal };
        string _marqueeKey = "";
        string _lastMarqueeSig = "";
        string _lastRightKey = "";
        readonly ContentControl host = new ContentControl();
        readonly DispatcherTimer watch, flashTimer, collapseTimer;
        Module current; bool open, _pinned, closing, edgeExpanded; int misses;
        bool _introPlayed, _isIntroRunning, _introDone;
        bool _isExpandRunning;
        Stopwatch _expWatch = new Stopwatch();
        TimeSpan _expLast = TimeSpan.Zero;
        double _expProgress = 0.0;
        double _expStartSX, _expStartSY, _expStartSlideY, _expStartOp, _expStartRowOp;
        Color _expStartBg, _expTargetBg;
        string _staticMarqueeKey = "";
        Stopwatch _introWatch = new Stopwatch();
        TimeSpan _introLast = TimeSpan.Zero;
        double _introProgress = 0.0;
        DispatcherTimer _introDelayTimer, _expandDelayTimer;
        bool _homeWarmed;
        int _homeWarmSeq;
        DispatcherTimer _homeWarmTimer;

        private double _lastPillW = ExpW;
        private double _lastPillH = ExpH;

        private Stopwatch _panelOpenWatch = new Stopwatch();
        private TimeSpan _panelOpenLast = TimeSpan.Zero;
        private bool _isPanelOpening = false;
        private ScaleTransform _panelOpenScale = new ScaleTransform(1.0, 1.0);
        private double _curSX = 1.0, _velSX = 0.0;
        private double _curSY = 1.0, _velSY = 0.0;
        private int _openSeq = 0;

        private double _idlePillScaleX = RestScaleX;
        private double _idlePillScaleY = RestScaleY;
        private double _idlePillSlideY = RestSlideY;
        private double _idlePillOpacity = RestOpacity;

        bool pinned
        {
            get { return _pinned; }
            set
            {
                _pinned = value;
                if (pinBtn == null) return;
                ((TextBlock)pinBtn.Content).Text = value ? "\uE841" : "\uE718";
                ((TextBlock)pinBtn.Content).Foreground = value ? UI.Primary : UI.Muted;
            }
        }

        public bool IsOpen { get { return open; } }
        public bool HoldOpen;   // a module sets this while it must not auto-close (e.g. a dialog is up)
        public bool SuppressEscape;   // settings hotkey capture swallows Esc so it does not close the panel
        IntPtr _hotkeyHwnd;
        uint _hotkeyMods = 0x2 | 0x1;
        uint _hotkeyVk = 0x20;

        public NotchWindow(List<Module> modules)
        {
            mods = modules;
            WindowStyle = WindowStyle.None; AllowsTransparency = true; Background = Brushes.Transparent;
            Topmost = true; ShowInTaskbar = false; ResizeMode = ResizeMode.NoResize; ShowActivated = false;
            Width = W; Height = H; Top = 0; Left = (SystemParameters.PrimaryScreenWidth - W) / 2;
            FontFamily = UI.Font; Foreground = UI.Text; UseLayoutRounding = true;
            TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

            pillText = UI.T("", 12);
            pillText.TextWrapping = TextWrapping.NoWrap;
            pillText.TextTrimming = TextTrimming.None;

            pillTextCanvas = new Canvas { Height = 20, VerticalAlignment = VerticalAlignment.Center };
            pillTextCanvas.Children.Add(pillMarquee);
            Canvas.SetLeft(pillMarquee, 0);
            Canvas.SetTop(pillMarquee, 1);
            pillMarquee.RenderTransform = pillTextShift;
            pillMarquee.UseLayoutRounding = false;
            RenderOptions.SetBitmapScalingMode(pillMarquee, BitmapScalingMode.Linear);

            pillTextClip = new Border
            {
                ClipToBounds = true,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Center,
                Child = pillTextCanvas
            };
            pillTextClip.SizeChanged += delegate { UpdateMarquee(false); };

            pillRight = UI.T("", 12); pillRight.Margin = new Thickness(0, 0, 0, 1);
            pillRight.TextWrapping = TextWrapping.NoWrap; pillRight.TextTrimming = TextTrimming.CharacterEllipsis;
            pillRow = UI.Cols("*,auto,auto", pillTextClip, null, pillRight);
            pillRow.VerticalAlignment = VerticalAlignment.Center;
            pillRow.Opacity = 0; pillRow.IsHitTestVisible = false;   // pillRow stays Visible: the pill is always laid out, only revealed by transforms/opacity

            // Dynamic Island slide-down: the pill keeps its full ExpW x ExpH layout size; a TransformGroup scales it
            // about the top edge and slides it in/out via RenderTransform, so the window/HWND is never resized.
            var pillTransform = new TransformGroup();
            pillTransform.Children.Add(pillScale);   // scale first (about the origin)
            pillTransform.Children.Add(pillSlide);   // then slide, so RestSlideY is in unscaled pixels
            pill = new Border
            {
                Background = pillBg, CornerRadius = new CornerRadius(0, 0, 12, 12), Width = ExpW, Height = ExpH, Opacity = RestOpacity,
                RenderTransform = pillTransform, RenderTransformOrigin = new Point(0.5, 0.0),
                Padding = new Thickness(14, 0, 14, 0), HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Top, Child = pillRow, AllowDrop = true, Cursor = Cursors.Hand
            };
            // Resting pill is a slim edge bar: hover expands it, a click opens the panel.
            // Dragging a file over it still opens it, because you cannot click in the middle of a drag.
            pill.MouseEnter += delegate { HoverEnter(); };
            pill.MouseLeave += delegate { StartCollapseTimer(); };
            pill.MouseLeftButtonUp += delegate { Open(false); };
            pill.DragEnter += delegate { Open(false); };

            // Lưu trạng thái pill ban đầu (khi đang thu gọn) để Close2() co thẳng về đó
            SaveIdlePillState();

            if (SystemParameters.ClientAreaAnimation)
            {
                pillScale.ScaleX = 0.0;
                pill.Opacity = 0.0;
            }

            subtitle = UI.T("", 12, UI.Muted);
            var brand = UI.Logo(18);
            brand.Margin = new Thickness(2, 0, 10, 0);
            pinBtn = UI.IconBtn("\uE718", "Ghim mở", delegate { pinned = !pinned; });
            var closeBtn = UI.IconBtn("", "Đóng (Esc)", Close2);
            ((TextBlock)closeBtn.Content).FontSize = 12;
            ((TextBlock)closeBtn.Content).Foreground = UI.Muted;
            pinned = false;

            var nav = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var m in mods)
            {
                var mod = m;
                tabs[m] = MakeTab(m.Icon, m.Title, m.Title, delegate { Select(mod); });
                nav.Children.Add(tabs[m].Btn);
            }
            allTab = MakeTab("\uF0E2", "Tất cả", "Tất cả công cụ (Ctrl+K)", ShowLauncher);
            nav.Children.Add(allTab.Btn);
            launcher = new Launcher(mods, Select);
            SettingsTool.Changed += PaintTabs;
            PaintTabs();

            var head = UI.Cols("auto,auto,*,auto,auto", brand, nav, subtitle, pinBtn, closeBtn);
            subtitle.HorizontalAlignment = HorizontalAlignment.Right;
            subtitle.Margin = new Thickness(12, 0, 8, 0);
            head.Margin = new Thickness(14, 8, 10, 8);

            host.Margin = new Thickness(14, 0, 14, 14); host.Focusable = false;
            host.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            host.VerticalContentAlignment = VerticalAlignment.Stretch;
            var grid = UI.Rows("auto,*", head, host);
            panel = new Border
            {
                Background = UI.Bg, CornerRadius = new CornerRadius(0, 0, 24, 24), Child = grid,
                BorderBrush = UI.Line, BorderThickness = new Thickness(1, 0, 1, 1), Visibility = Visibility.Collapsed,
                VerticalAlignment = VerticalAlignment.Top, HorizontalAlignment = HorizontalAlignment.Center,
                Width = W, Height = PanelH, RenderTransform = _panelOpenScale,
                RenderTransformOrigin = new Point(0.5, 0.0), Opacity = 0, ClipToBounds = true
            };
            // Transparent hover/click strip around the slim bar: alpha must stay >= 1 or WPF makes it click-through.
            peekHit = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)),
                Width = ExpW * RestScaleX + 36, Height = 10,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, AllowDrop = true
            };
            peekHit.MouseEnter += delegate { HoverEnter(); };
            peekHit.MouseLeave += delegate { StartCollapseTimer(); };
            peekHit.MouseLeftButtonUp += delegate { Open(false); };
            peekHit.DragEnter += delegate { Open(false); };

            var root = new Grid(); root.Children.Add(panel); root.Children.Add(peekHit); root.Children.Add(pill);
            Content = root;

            watch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            watch.Tick += delegate { Watch(); };
            collapseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            collapseTimer.Tick += delegate
            {
                collapseTimer.Stop();
                if (open || closing || flashTimer.IsEnabled || HasLiveMedia() || pill.IsMouseOver || peekHit.IsMouseOver) return;
                Collapse();
            };
            flashTimer = new DispatcherTimer();
            flashTimer.Tick += delegate
            {
                flashTimer.Stop(); ShowPill(null, null);
                if (!open && !pill.IsMouseOver && !peekHit.IsMouseOver) StartCollapseTimer();
            };
            // step aside for full-screen apps (games, video): hide the idle pill (and its hit strip) while one is in front
            var fs = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            fs.Tick += delegate { if (!open && !closing) ShowIdlePill(); };
            fs.Start();
            PreviewKeyDown += delegate(object s, KeyEventArgs e)
            {
                if (e.Key == Key.Escape && !SuppressEscape)
                {
                    if (launcherOpen && current != null) Select(current); else Close2();   // Esc in "all tools" goes back first
                    e.Handled = true;
                }
                else if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control && !SuppressEscape) { ShowLauncher(); e.Handled = true; }
            };
            SourceInitialized += delegate { HookWindow(); };
            ContentRendered += delegate { ScheduleIntro(); };
        }

        // ---- open / close ----
        public void Open(bool pin)
        {
            StopIntro(true);
            CancelHomeWarmup();
            if (pin) pinned = true;
            if (open) return;
            open = true; closing = false; misses = 0;
            collapseTimer.Stop();

            // 1. Đo kích thước FULL của pill khi đang rê chuột TRƯỚC khi ẩn nó
            // (ActualWidth/ActualHeight của WPF bỏ qua RenderTransform/ScaleTransform)
            double pillW = pill.ActualWidth > 0 ? pill.ActualWidth : _lastPillW;
            double pillH = pill.ActualHeight > 0 ? pill.ActualHeight : _lastPillH;
            _lastPillW = pillW;
            _lastPillH = pillH;

            pill.Visibility = Visibility.Collapsed;
            peekHit.Visibility = Visibility.Collapsed;
            StopExpand();
            StopMarquee();
            pillMarquee.CacheMode = null;
            _lastMarqueeSig = "";
            _staticMarqueeKey = "";

            // 2. Ghim sát mép trên (y = 0) & căn giữa để phồng thẳng từ pill ra
            panel.VerticalAlignment = VerticalAlignment.Top;
            panel.HorizontalAlignment = HorizontalAlignment.Center;
            Thickness margin = panel.Margin;
            panel.Margin = new Thickness(margin.Left, 0, margin.Right, margin.Bottom);
            panel.Visibility = Visibility.Visible;

            // 3. Xóa animation fade cũ từ Close2() để nền đen đặc 100%
            this.BeginAnimation(UIElement.OpacityProperty, null);
            this.Opacity = 1.0;
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            panel.Opacity = 1.0;
            panel.IsHitTestVisible = true;

            // 4. Nạp nội dung TRƯỚC rồi mới đo kích thước thật của panel
            if (current == null) Select(mods.FirstOrDefault()); else if (launcherOpen) Select(current); else Shown(current);
            panel.UpdateLayout();

            double homeW = panel.ActualWidth > 0
                ? panel.ActualWidth
                : (double.IsNaN(panel.Width) ? W : panel.Width);
            double homeH = panel.ActualHeight > 0
                ? panel.ActualHeight
                : (double.IsNaN(panel.Height) ? PanelH : panel.Height);

            double startSX = Math.Max(0.05, Math.Min(1.0, pillW / homeW));
            double startSY = Math.Max(0.03, Math.Min(1.0, pillH / homeH));

            // 5. Bung lò xo riêng cho ScaleX & ScaleY từ đúng cỡ thanh pill
            StartOpenFromPillSpring(startSX, startSY);

            watch.Start();
        }

        public void Close2()
        {
            if (!open) return;
            int mySeq = ++_openSeq;
            open = false; pinned = false; closing = true; watch.Stop();
            collapseTimer.Stop();
            if (current != null && !launcherOpen) Safe(current.OnHide);

            // Dừng lò xo mở nếu bấm đóng giữa chừng
            if (_isPanelOpening)
            {
                _isPanelOpening = false;
                CompositionTarget.Rendering -= OnPanelOpenSpringFrame;
            }

            Border b = panel as Border;
            UIElement inner = (b != null) ? b.Child : null;

            if (!SystemParameters.ClientAreaAnimation)
            {
                closing = false;
                panel.Visibility = Visibility.Collapsed;
                panel.BeginAnimation(UIElement.OpacityProperty, null);
                panel.Opacity = 1.0;
                _panelOpenScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                _panelOpenScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                _panelOpenScale.ScaleX = 1.0;
                _panelOpenScale.ScaleY = 1.0;
                if (inner != null)
                {
                    inner.CacheMode = null;
                    inner.BeginAnimation(UIElement.OpacityProperty, null);
                    inner.Opacity = 1.0;
                    inner.IsHitTestVisible = true;
                }
                ResetPill();
                return;
            }

            double homeW = panel.ActualWidth > 0
                ? panel.ActualWidth
                : (double.IsNaN(panel.Width) ? W : panel.Width);
            double homeH = panel.ActualHeight > 0
                ? panel.ActualHeight
                : (double.IsNaN(panel.Height) ? PanelH : panel.Height);

            // Kích thước thực của thanh pill ban đầu (tính cả Scale và SlideY)
            bool keepExpanded = HasLiveActivity();
            double targetW = keepExpanded
                ? _lastPillW
                : Math.Max(4.0, _lastPillW * Math.Max(0.05, _idlePillScaleX));
            double targetH = keepExpanded
                ? _lastPillH
                : Math.Max(2.0, _lastPillH * Math.Max(0.05, _idlePillScaleY) + _idlePillSlideY);
            double targetOpacity = keepExpanded ? 1.0 : _idlePillOpacity;

            double targetSX = Math.Max(0.01, Math.Min(1.0, targetW / homeW));
            double targetSY = Math.Max(0.01, Math.Min(1.0, targetH / homeH));
            double startSX = Math.Max(0.01, _panelOpenScale.ScaleX);
            double startSY = Math.Max(0.01, _panelOpenScale.ScaleY);

            // Ghim sát mép trên (y = 0)
            panel.VerticalAlignment = VerticalAlignment.Top;
            panel.HorizontalAlignment = HorizontalAlignment.Center;
            panel.RenderTransformOrigin = new Point(0.5, 0.0);
            panel.RenderTransform = _panelOpenScale;

            this.BeginAnimation(UIElement.OpacityProperty, null);
            this.Opacity = 1.0;
            panel.BeginAnimation(UIElement.OpacityProperty, null);
            panel.Opacity = 1.0;

            _panelOpenScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _panelOpenScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _panelOpenScale.ScaleX = startSX;
            _panelOpenScale.ScaleY = startSY;

            // 1. Mờ nhanh nội dung con (~75ms) để chữ/card khỏi bị bẹp khi thu nhỏ
            if (inner != null)
            {
                if (inner.CacheMode == null) inner.CacheMode = new BitmapCache { SnapsToDevicePixels = false };
                double curOp = inner.Opacity;
                inner.BeginAnimation(UIElement.OpacityProperty, null);
                inner.Opacity = curOp;
                inner.IsHitTestVisible = false;
                inner.BeginAnimation(
                    UIElement.OpacityProperty,
                    new DoubleAnimation(0.0, UI.Dur(120))
                    {
                        EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut }
                    }
                );
            }

            // 2. Co thẳng về thanh pill ban đầu; dùng EaseIn cho Opacity để giữ nền đặc gần hết chặng rồi mới hòa vào pill
            var dur = UI.Dur(320);
            var shrinkEase = new CubicEase { EasingMode = EasingMode.EaseInOut };
            var fadeEase = new QuarticEase { EasingMode = EasingMode.EaseIn };

            var animSX = new DoubleAnimation(startSX, targetSX, dur) { EasingFunction = shrinkEase };
            var animSY = new DoubleAnimation(startSY, targetSY, dur) { EasingFunction = shrinkEase };
            var animOp = new DoubleAnimation(1.0, targetOpacity, dur) { EasingFunction = fadeEase };

            animSY.Completed += delegate
            {
                if (mySeq != _openSeq || open || !closing) return;
                closing = false;

                panel.Visibility = Visibility.Collapsed;
                panel.BeginAnimation(UIElement.OpacityProperty, null);
                panel.Opacity = 1.0;
                _panelOpenScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
                _panelOpenScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
                _panelOpenScale.ScaleX = 1.0;
                _panelOpenScale.ScaleY = 1.0;
                if (inner != null)
                {
                    inner.CacheMode = null;
                    inner.BeginAnimation(UIElement.OpacityProperty, null);
                    inner.Opacity = 1.0;
                    inner.IsHitTestVisible = true;
                }

                // Bàn giao thẳng về thanh pill ban đầu
                ResetPill();
            };

            _panelOpenScale.BeginAnimation(ScaleTransform.ScaleXProperty, animSX);
            _panelOpenScale.BeginAnimation(ScaleTransform.ScaleYProperty, animSY);
            panel.BeginAnimation(UIElement.OpacityProperty, animOp);
        }

        public void Toggle() { if (open) Close2(); else { Open(true); Activate(); } }

        // ---- edge-peek expand / collapse ----
        static Color ColorOf(Brush b) { return ((SolidColorBrush)b).Color; }

        void ClearPillAnimations()
        {
            StopExpand();
            pillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            pillScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            pillSlide.BeginAnimation(TranslateTransform.YProperty, null);
            pill.BeginAnimation(OpacityProperty, null);
            pillRow.BeginAnimation(OpacityProperty, null);
            pillBg.BeginAnimation(SolidColorBrush.ColorProperty, null);
        }

        void HoverEnter()
        {
            collapseTimer.Stop();
            if (!open && !edgeExpanded) Expand();
        }

        void StartCollapseTimer()
        {
            if (open || closing || !edgeExpanded || flashTimer.IsEnabled || HasLiveMedia()) return;   // a flash keeps the bar open until its timer ends
            collapseTimer.Stop(); collapseTimer.Start();
        }

        void StopExpand()
        {
            if (_expandDelayTimer != null) _expandDelayTimer.Stop();
            if (_isExpandRunning)
            {
                _isExpandRunning = false;
                CompositionTarget.Rendering -= OnExpandFrame;
            }
        }

        static Color LerpColor(Color a, Color b, double t)
        {
            return Color.FromArgb(
                (byte)Math.Round(a.A + (b.A - a.A) * t),
                (byte)Math.Round(a.R + (b.R - a.R) * t),
                (byte)Math.Round(a.G + (b.G - a.G) * t),
                (byte)Math.Round(a.B + (b.B - a.B) * t));
        }

        void Expand()
        {
            StopIntro(true);
            if (open || closing || _isExpandRunning) return;
            if (edgeExpanded &&
                Math.Abs(pillScale.ScaleX - 1.0) < 0.005 &&
                Math.Abs(pillScale.ScaleY - 1.0) < 0.005 &&
                pillRow.Opacity >= 0.995)
                return;

            collapseTimer.Stop();
            if (pill.Visibility != Visibility.Visible) ShowIdlePill();

            // Đọc giá trị thực tế đang hiển thị TRƯỚC khi gỡ animation cũ để tránh giật frame nếu đang Collapse dở
            _expStartSX = pillScale.ScaleX;
            _expStartSY = pillScale.ScaleY;
            _expStartSlideY = pillSlide.Y;
            _expStartOp = pill.Opacity;
            _expStartRowOp = pillRow.Opacity;
            _expStartBg = pillBg.Color;

            ClearPillAnimations();
            pillScale.ScaleX = _expStartSX;
            pillScale.ScaleY = _expStartSY;
            pillSlide.Y = _expStartSlideY;
            pill.Opacity = _expStartOp;
            pillRow.Opacity = _expStartRowOp;
            pillBg.Color = _expStartBg;

            edgeExpanded = true;
            pillRow.IsHitTestVisible = true;
            _expTargetBg = ColorOf(UI.Bg);

            if (!SystemParameters.ClientAreaAnimation)
            {
                pillScale.ScaleX = 1.0;
                pillScale.ScaleY = 1.0;
                pillSlide.Y = 0.0;
                pill.Opacity = 1.0;
                pillRow.Opacity = 1.0;
                pillBg.Color = _expTargetBg;
                if (pillText.Inlines.Count > 0) UpdateMarquee(true);
                return;
            }

            // Dựng sẵn chữ tĩnh, chưa cuộn marquee cho tới khi Expand() chạy xong
            if (pillText.Inlines.Count > 0) PrepareStaticMarquee();

            _expProgress = 0.0;
            _isExpandRunning = true;
            _expWatch.Restart();
            _expLast = _expWatch.Elapsed;
            CompositionTarget.Rendering += OnExpandFrame;
        }

        void OnExpandFrame(object sender, EventArgs e)
        {
            if (open || closing)
            {
                StopExpand();
                return;
            }

            TimeSpan now = _expWatch.Elapsed;
            double dt = (now - _expLast).TotalSeconds;
            _expLast = now;
            if (dt <= 0) return;
            if (dt > 0.033) dt = 0.033;   // kẹp dt: khựng frame đầu cũng không nhảy vọt sang trạng thái mở

            double ExpandDuration = Math.Max(0.05, 0.30 * UI.MotionScale);   // 300ms * motion speed
            _expProgress += dt / ExpandDuration;

            if (_expProgress >= 1.0)
            {
                StopExpand();
                pillScale.ScaleX = 1.0;
                pillScale.ScaleY = 1.0;
                pillSlide.Y = 0.0;
                pill.Opacity = 1.0;
                pillRow.Opacity = 1.0;
                pillBg.Color = _expTargetBg;

                // Bung xong mới bắt đầu cuộn marquee để không tranh CPU với chuyển động mở
                if (pillText.Inlines.Count > 0) UpdateMarquee(true);
                if (!_homeWarmed) ScheduleHomeWarmup(250);
                return;
            }

            double t = _expProgress;
            // Cubic EaseOut cho kích thước/vị trí pill
            double ease = 1.0 - Math.Pow(1.0 - t, 3.0);

            pillScale.ScaleX = _expStartSX + (1.0 - _expStartSX) * ease;
            pillScale.ScaleY = _expStartSY + (1.0 - _expStartSY) * ease;
            pillSlide.Y = _expStartSlideY + (0.0 - _expStartSlideY) * ease;
            pill.Opacity = _expStartOp + (1.0 - _expStartOp) * ease;
            pillBg.Color = LerpColor(_expStartBg, _expTargetBg, ease);

            // Trễ nhẹ việc hiện chữ trong 18% đầu để chữ không bị bẹp khi pill còn mảnh
            double rowT = (t - 0.18) / 0.65;
            if (rowT < 0.0) rowT = 0.0;
            else if (rowT > 1.0) rowT = 1.0;
            pillRow.Opacity = _expStartRowOp + (1.0 - _expStartRowOp) * rowT;
        }

        void Collapse()
        {
            StopExpand();
            collapseTimer.Stop();
            if (open || closing || !edgeExpanded || flashTimer.IsEnabled || HasLiveMedia()) return;
            StopMarquee();
            EnsureStaticMarqueeSnapshot();
            edgeExpanded = false;
            pillRow.IsHitTestVisible = false;
            if (!SystemParameters.ClientAreaAnimation) { FinishCollapse(); return; }
            var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
            var d = UI.Dur(180);
            var sy = new DoubleAnimation(RestScaleY, d) { EasingFunction = ease };
            sy.Completed += delegate { if (!edgeExpanded && !open && !closing) FinishCollapse(); };
            pillSlide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(RestSlideY, d) { EasingFunction = ease });
            pillScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(RestScaleX, d) { EasingFunction = ease });
            pillScale.BeginAnimation(ScaleTransform.ScaleYProperty, sy);
            pill.BeginAnimation(OpacityProperty, new DoubleAnimation(RestOpacity, d) { EasingFunction = ease });
            pillRow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.0, UI.Dur(90)) { EasingFunction = ease });
            pillBg.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(ColorOf(UI.Bg), d) { EasingFunction = ease });
        }

        // Base values + no animations: avoids a held animation value overriding later property writes.
        void FinishCollapse()
        {
            edgeExpanded = false;
            ClearPillAnimations();
            pillScale.ScaleX = RestScaleX; pillScale.ScaleY = RestScaleY; pillSlide.Y = RestSlideY; pill.Opacity = RestOpacity;
            pillRow.Opacity = 0; pillRow.IsHitTestVisible = false;
            pillBg.Color = ColorOf(UI.Bg);
            StopMarquee();
            pillMarquee.CacheMode = null;
            _lastMarqueeSig = "";
            _staticMarqueeKey = "";
        }

        // Idle bar + hit strip are shown/hidden together; hidden behind a full-screen app.
        void ShowIdlePill()
        {
            var v = FullScreenInFront() ? Visibility.Collapsed : Visibility.Visible;
            pill.Visibility = v; peekHit.Visibility = v;
        }

        private void SaveIdlePillState()
        {
            _idlePillScaleX = pillScale.ScaleX;
            _idlePillScaleY = pillScale.ScaleY;
            _idlePillSlideY = pillSlide.Y;
            _idlePillOpacity = pill.Opacity;
        }

        void ResetPill()
        {
            collapseTimer.Stop();
            ShowIdlePill();
            if (pill.Visibility != Visibility.Visible) return;

            if (HasLiveActivity())
            {
                edgeExpanded = true;
                ClearPillAnimations();
                pillScale.ScaleX = 1.0;
                pillScale.ScaleY = 1.0;
                pillSlide.Y = 0.0;
                pill.Opacity = 1.0;
                pillRow.Opacity = 1.0;
                pillRow.IsHitTestVisible = true;
                pillBg.Color = ColorOf(UI.Bg);
                if (!flashTimer.IsEnabled) ShowPill(null, null);
                pillMarquee.CacheMode = null;
                pill.UpdateLayout();
                UpdateMarquee(true);
                if (pillText.Inlines.Count > 0 && pillTextClip.ActualWidth <= 0)
                {
                    Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate
                    {
                        if (!open && !closing && edgeExpanded && HasLiveActivity())
                            UpdateMarquee(true);
                    }));
                }
            }
            else
            {
                FinishCollapse();
            }
        }

        void StopIntro(bool markDone)
        {
            if (markDone) _introDone = true;
            if (_introDelayTimer != null) _introDelayTimer.Stop();
            if (_expandDelayTimer != null) _expandDelayTimer.Stop();
            if (_isIntroRunning)
            {
                _isIntroRunning = false;
                CompositionTarget.Rendering -= OnIntroFrame;
            }
        }

        void WarmupMarquee()
        {
            // Làm nóng font, TextFormattingMode.Ideal và BitmapCache khi pill.Opacity vẫn đang = 0
            if (pillMarquee.CacheMode == null)
                pillMarquee.CacheMode = new BitmapCache { SnapsToDevicePixels = false, EnableClearType = false };
            if (pillText.Inlines.Count != 0) return;

            var prevVis = pillTextClip.Visibility;
            var tb = UI.T("♪ ", 12);
            tb.TextWrapping = TextWrapping.NoWrap;
            tb.TextTrimming = TextTrimming.None;
            tb.UseLayoutRounding = false;
            TextOptions.SetTextFormattingMode(tb, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(tb, TextRenderingMode.Grayscale);

            pillMarquee.Children.Clear();
            pillMarquee.Children.Add(tb);
            pillTextClip.Visibility = Visibility.Visible;
            pill.UpdateLayout();
            pillMarquee.Children.Clear();
            pillTextClip.Visibility = prevVis;
        }

        void QueuePendingExpand(int delayMs)
        {
            if (!_introDone || open || closing || edgeExpanded || !HasLiveMedia() || flashTimer.IsEnabled)
                return;

            if (_expandDelayTimer == null)
            {
                _expandDelayTimer = new DispatcherTimer();
                _expandDelayTimer.Tick += delegate
                {
                    _expandDelayTimer.Stop();
                    if (!_introDone || open || closing || edgeExpanded || !HasLiveMedia() || flashTimer.IsEnabled)
                        return;
                    if (pill.Visibility != Visibility.Visible) ShowIdlePill();
                    Expand();
                };
            }

            _expandDelayTimer.Stop();
            _expandDelayTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
            _expandDelayTimer.Start();
        }

        void ScheduleIntro()
        {
            if (_introPlayed) return;
            _introPlayed = true;

            if (!SystemParameters.ClientAreaAnimation)
            {
                _introDone = true;
                pillScale.ScaleX = RestScaleX;
                pill.Opacity = RestOpacity;
                if (HasLiveActivity()) { ShowPill(null, null); pill.UpdateLayout(); UpdateMarquee(false); }
                if (HasLiveMedia() && !open && !closing && !edgeExpanded) QueuePendingExpand(60);
                else ScheduleHomeWarmup(200);
                return;
            }

            WarmupMarquee();

            _introDelayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _introDelayTimer.Tick += delegate
            {
                _introDelayTimer.Stop();
                StartIntro();
            };
            _introDelayTimer.Start();
        }

        void StartIntro()
        {
            // Không abort khi có nhạc/timer nữa: bắt buộc chạy hết intro trước
            if (open || closing || edgeExpanded || flashTimer.IsEnabled)
            {
                _introDone = true;
                return;
            }

            ShowIdlePill();
            if (pill.Visibility != Visibility.Visible)
            {
                _introDone = true;
                pillScale.ScaleX = RestScaleX;
                pill.Opacity = RestOpacity;
                return;
            }

            pillScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            pill.BeginAnimation(OpacityProperty, null);

            pillScale.ScaleX = 0.04;
            pill.Opacity = 0.0;
            _introProgress = 0.0;

            if (!_isIntroRunning)
            {
                _isIntroRunning = true;
                _introWatch.Restart();
                _introLast = _introWatch.Elapsed;
                CompositionTarget.Rendering += OnIntroFrame;
            }
        }

        void OnIntroFrame(object sender, EventArgs e)
        {
            if (open || closing || edgeExpanded || flashTimer.IsEnabled)
            {
                StopIntro(true);
                return;
            }

            TimeSpan now = _introWatch.Elapsed;
            double dt = (now - _introLast).TotalSeconds;
            _introLast = now;
            if (dt <= 0) return;
            if (dt > 0.033) dt = 0.033;

            double IntroDuration = Math.Max(0.05, 0.55 * UI.MotionScale);
            _introProgress += dt / IntroDuration;

            if (_introProgress >= 1.0)
            {
                StopIntro(true);
                pillScale.ScaleX = RestScaleX;
                pill.Opacity = RestOpacity;

                // Intro vừa xong hẳn: chuẩn bị text/layout trước, nghỉ 120ms rồi mới bung sang pill nhạc
                if (HasLiveActivity())
                {
                    ShowPill(null, null);
                    pill.UpdateLayout();
                    UpdateMarquee(false);
                }
                if (HasLiveMedia())
                    QueuePendingExpand(120);
                else
                    ScheduleHomeWarmup(200);
                return;
            }

            double t = _introProgress;
            double ease = t < 0.5
                ? 4.0 * t * t * t
                : 1.0 - Math.Pow(-2.0 * t + 2.0, 3.0) / 2.0;

            pillScale.ScaleX = 0.04 + (RestScaleX - 0.04) * ease;

            double opT = Math.Min(1.0, t / 0.28);
            pill.Opacity = opT * RestOpacity;
        }

        void CancelHomeWarmup()
        {
            _homeWarmed = true;
            _homeWarmSeq++;
            if (_homeWarmTimer != null) _homeWarmTimer.Stop();
        }

        void ScheduleHomeWarmup(int delayMs)
        {
            if (_homeWarmed || open || closing) return;
            if (_homeWarmTimer == null)
            {
                _homeWarmTimer = new DispatcherTimer();
                _homeWarmTimer.Tick += delegate
                {
                    _homeWarmTimer.Stop();
                    PrewarmHome();
                };
            }
            _homeWarmTimer.Stop();
            _homeWarmTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
            _homeWarmTimer.Start();
        }

        void PrewarmHome()
        {
            if (_homeWarmed || open || closing) return;
            var first = mods.FirstOrDefault();
            if (first == null) { _homeWarmed = true; return; }

            _homeWarmed = true;
            int seq = ++_homeWarmSeq;

            // Hiện tạm ở Opacity = 0 để WPF dựng Visual Tree, tính layout và nạp sẵn font/icon mà không lộ ra màn hình
            panel.IsHitTestVisible = false;
            panel.Opacity = 0.0;
            panel.Visibility = Visibility.Visible;

            try
            {
                if (current == null) Select(first);
                panel.UpdateLayout();
            }
            catch (Exception e)
            {
                Store.Log(e);
                panel.Visibility = Visibility.Collapsed;
                panel.Opacity = 1.0;
                panel.IsHitTestVisible = true;
                return;
            }

            // Chờ xong 1 nhịp render nền (ContextIdle) rồi trả về Collapsed để lần mở thật không phải render lại từ đầu
            Dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, new Action(delegate
            {
                if (seq != _homeWarmSeq || open || closing) return;
                if (current != null) Safe(current.OnHide);
                panel.Visibility = Visibility.Collapsed;
                panel.Opacity = 1.0;
                panel.IsHitTestVisible = true;
            }));
        }

        // ---- bung lò xo từ pill ra panel (spring physics, không dùng BackEase cho Y) ----
        private void StartOpenFromPillSpring(double startSX, double startSY)
        {
            int mySeq = ++_openSeq;

            _curSX = startSX; _velSX = 0.0;
            _curSY = startSY; _velSY = 0.0;

            _panelOpenScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _panelOpenScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _panelOpenScale.ScaleX = startSX;
            _panelOpenScale.ScaleY = startSY;

            panel.RenderTransformOrigin = new Point(0.5, 0.0);
            panel.RenderTransform = _panelOpenScale;

            // Fade nội dung con đi trước (giữ nền đen panel đặc)
            Border b = panel as Border;
            UIElement inner = (b != null) ? b.Child : null;
            if (inner != null)
            {
                inner.BeginAnimation(UIElement.OpacityProperty, null);
                inner.Opacity = 0.0;
                inner.IsHitTestVisible = false;

                DoubleAnimation innerFade = new DoubleAnimation(1.0, UI.Dur(110));
                innerFade.BeginTime = UI.Dur(30);
                innerFade.EasingFunction = new QuarticEase { EasingMode = EasingMode.EaseOut };
                innerFade.Completed += delegate
                {
                    if (mySeq != _openSeq) return;
                    inner.IsHitTestVisible = true;
                };
                inner.BeginAnimation(UIElement.OpacityProperty, innerFade);
            }

            if (!SystemParameters.ClientAreaAnimation)
            {
                _panelOpenScale.ScaleX = 1.0;
                _panelOpenScale.ScaleY = 1.0;
                if (inner != null) { inner.BeginAnimation(UIElement.OpacityProperty, null); inner.Opacity = 1.0; inner.IsHitTestVisible = true; }
                return;
            }

            if (inner != null && inner.CacheMode == null)
                inner.CacheMode = new BitmapCache { SnapsToDevicePixels = false };

            if (!_isPanelOpening)
            {
                _isPanelOpening = true;
                _panelOpenWatch.Restart();
                _panelOpenLast = _panelOpenWatch.Elapsed;
                CompositionTarget.Rendering += OnPanelOpenSpringFrame;
            }
        }

        private void OnPanelOpenSpringFrame(object sender, EventArgs e)
        {
            TimeSpan now = _panelOpenWatch.Elapsed;
            double dt = (now - _panelOpenLast).TotalSeconds;
            _panelOpenLast = now;

            if (dt <= 0) return;
            if (dt > 0.033) dt = 0.033;

            // Fast out, soft landing (lố cực nhẹ ~1.7%, êm ru ở cuối)
            double stiffness = 700.0;
            double damping = 42.0;

            // Motion speed: snappy runs the same spring faster, gentle slower; substep for stability.
            double total = dt * (1.0 / Math.Max(0.05, UI.MotionScale));
            double remaining = total;
            while (remaining > 0.0)
            {
                double step = remaining > 0.008 ? 0.008 : remaining;
                remaining -= step;

                double aX = -stiffness * (_curSX - 1.0) - damping * _velSX;
                _velSX += aX * step;
                _curSX += _velSX * step;

                double aY = -stiffness * (_curSY - 1.0) - damping * _velSY;
                _velSY += aY * step;
                _curSY += _velSY * step;
            }

            _panelOpenScale.ScaleX = Math.Max(0.01, _curSX);
            _panelOpenScale.ScaleY = Math.Max(0.01, _curSY);

            if (Math.Abs(_curSX - 1.0) < 0.002 && Math.Abs(_velSX) < 0.005 &&
                Math.Abs(_curSY - 1.0) < 0.002 && Math.Abs(_velSY) < 0.005)
            {
                _panelOpenScale.ScaleX = 1.0;
                _panelOpenScale.ScaleY = 1.0;
                _isPanelOpening = false;
                CompositionTarget.Rendering -= OnPanelOpenSpringFrame;
                if (panel.Child != null) panel.Child.CacheMode = null;
            }
        }

        // Cursor polling instead of MouseLeave: mouse events stop during OLE drag-drop and over popups.
        void Watch()
        {
            POINT p; GetCursorPos(out p);
            var q = panel.PointFromScreen(new Point(p.X, p.Y));
            bool inside = q.X >= -8 && q.Y >= -8 && q.X <= panel.ActualWidth + 8 && q.Y <= panel.ActualHeight + 8;
            if (inside || pinned || HoldOpen || Mouse.Captured != null) { misses = 0; return; }
            if (++misses >= 2) Close2();
        }

        // ---- tabs ----
        public void Select(Module m)
        {
            if (m == null) return;
            if (current != null && current != m && !launcherOpen) Safe(current.OnHide);
            current = m; launcherOpen = false;
            FrameworkElement v;
            if (!views.TryGetValue(m, out v))
            {
                try { v = m.CreateView(); }
                catch (Exception e) { Store.Log(e); v = UI.T("Lỗi khi mở " + m.Title + ": " + e.Message, 13, UI.Danger); }
                views[m] = v;
            }
            host.Content = v;
            PaintTabs();
            Shown(m);
        }

        static Tab MakeTab(string glyph, string text, string tip, Action click)
        {
            var t = new Tab { Icon = UI.Icon(glyph, 15, UI.Muted), Label = UI.Pad(UI.T(text, 13), 8, 0, 2) };
            t.Btn = UI.Btn("", click);
            t.Btn.Content = UI.Row(t.Icon, t.Label);
            t.Btn.ToolTip = tip; t.Btn.Padding = new Thickness(10, 6, 10, 6); t.Btn.Margin = new Thickness(0, 0, 2, 0);
            System.Windows.Automation.AutomationProperties.SetName(t.Btn, tip);
            return t;
        }

        void PaintTabs()
        {
            foreach (var t in tabs)
            {
                bool on = t.Key == current && !launcherOpen;
                Paint(t.Value, on);
                t.Value.Btn.Visibility = on || t.Key.Order == 0 || SettingsTool.IsPinned(t.Key.Title) ? Visibility.Visible : Visibility.Collapsed;
            }
            Paint(allTab, launcherOpen);
        }

        // The open tab carries its name; the others are icons with a tooltip.
        static void Paint(Tab t, bool on)
        {
            t.Btn.Background = on ? UI.Card2 : Brushes.Transparent;
            t.Icon.Foreground = on ? UI.Text : UI.Muted;
            t.Label.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        void ShowLauncher()
        {
            if (launcherOpen) { if (current != null) Select(current); return; }
            if (current != null) Safe(current.OnHide);
            launcherOpen = true;
            host.Content = launcher.View;
            subtitle.Text = "";
            PaintTabs();
            launcher.Show();
        }

        public void Select(string moduleTitle) { Select(mods.FirstOrDefault(x => x.Title == moduleTitle)); }

        void Shown(Module m) { Safe(m.OnShow); subtitle.Text = m.Subtitle; }

        static void Safe(Action a) { try { a(); } catch (Exception e) { Store.Log(e); } }

        // ---- live activity on the idle pill ----
        public void Flash(string text, int seconds = 2, Brush color = null)
        {
            ShowPill(text, color);
            collapseTimer.Stop();   // a pending hover-leave must not cut the flash short
            flashTimer.Stop(); flashTimer.Interval = TimeSpan.FromSeconds(Math.Max(1, seconds)); flashTimer.Start();
            if (!open && !edgeExpanded) Expand();   // show the flash text even from the resting bar
        }

        // Each item keeps its place and its own colour: a timer tick or a new song must not reorder the pill.

        bool HasLiveMedia()
        {
            return live.Any(x => x.Key != "timer" && !string.IsNullOrEmpty(x.Text));
        }

        bool HasLiveActivity()
        {
            return live.Any(x => !string.IsNullOrEmpty(x.Text));
        }

        public void SetLive(string key, string text, Brush color = null)
        {
            int i = live.FindIndex(x => x.Key == key);
            if (string.IsNullOrEmpty(text)) { if (i >= 0) live.RemoveAt(i); }
            else if (i >= 0) { live[i].Text = text; live[i].Color = color; }
            else live.Add(new LiveItem { Key = key, Text = text, Color = color });

            // Đang chạy intro lúc mới mở app: chỉ lưu vào list `live`, chờ OnIntroFrame xong mới hiển thị & bung
            if (!_introDone) return;

            if (!flashTimer.IsEnabled) ShowPill(null, null);

            if (HasLiveMedia())
            {
                collapseTimer.Stop();
                if (!open && !closing && !edgeExpanded)
                {
                    if (pill.Visibility != Visibility.Visible) ShowIdlePill();
                    // Cho WPF đo layout & dựng marquee xong frame hiện tại rồi mới bung (40ms) -> lần bật đầu hết giật bụp
                    pill.UpdateLayout();
                    if (edgeExpanded && !_isExpandRunning) UpdateMarquee(false);
                    else PrepareStaticMarquee();
                    QueuePendingExpand(40);
                }
            }
            else
            {
                if (_expandDelayTimer != null) _expandDelayTimer.Stop();
                if (!open && !closing && edgeExpanded && !flashTimer.IsEnabled && !pill.IsMouseOver && !peekHit.IsMouseOver)
                    StartCollapseTimer();
            }
        }

        void ShowPill(string text, Brush color)
        {
            string newKey;
            if (!string.IsNullOrWhiteSpace(text))
                newKey = text;
            else
            {
                var sb = new System.Text.StringBuilder();
                foreach (var item in live)
                {
                    if (item.Key == "timer") continue;
                    if (sb.Length > 0) sb.Append("   ·   ");
                    sb.Append(item.Text);
                }
                newKey = sb.ToString();
            }

            bool textChanged = (newKey != _marqueeKey);
            if (textChanged)
            {
                _marqueeKey = newKey;
                _staticMarqueeKey = "";
                pillText.Inlines.Clear();
                if (!string.IsNullOrWhiteSpace(text))
                    pillText.Inlines.Add(new System.Windows.Documents.Run(text) { Foreground = color ?? UI.Text });
                else
                    foreach (var item in live)
                    {
                        if (item.Key == "timer") continue;
                        if (pillText.Inlines.Count > 0)
                            pillText.Inlines.Add(new System.Windows.Documents.Run("   ·   ") { Foreground = UI.Muted });
                        pillText.Inlines.Add(new System.Windows.Documents.Run(item.Text) { Foreground = item.Color ?? UI.Text });
                    }
            }

            var rSb = new System.Text.StringBuilder();
            foreach (var item in live)
            {
                if (item.Key != "timer") continue;
                if (rSb.Length > 0) rSb.Append("|");
                rSb.Append(item.Text).Append(":").Append(item.Color != null ? item.Color.ToString() : "");
            }
            string rightKey = rSb.ToString();
            if (rightKey != _lastRightKey)
            {
                _lastRightKey = rightKey;
                pillRight.Inlines.Clear();
                foreach (var item in live)
                {
                    if (item.Key != "timer") continue;
                    if (pillRight.Inlines.Count > 0)
                        pillRight.Inlines.Add(new System.Windows.Documents.Run("   ·   ") { Foreground = UI.Muted });
                    pillRight.Inlines.Add(new System.Windows.Documents.Run(item.Text) { Foreground = item.Color ?? UI.Text });
                }
            }

            bool l = pillText.Inlines.Count > 0, r = pillRight.Inlines.Count > 0;
            pillTextClip.Visibility = l ? Visibility.Visible : Visibility.Collapsed;
            pillText.Visibility = l ? Visibility.Visible : Visibility.Collapsed;
            pillRight.Visibility = r ? Visibility.Visible : Visibility.Collapsed;
            pillRow.ColumnDefinitions[1].MinWidth = l && r ? 12 : 0;
            if (!open && !edgeExpanded && !pillBg.HasAnimatedProperties) pillBg.Color = ColorOf(UI.Bg);

            if (textChanged)
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(delegate { UpdateMarquee(false); }));
        }

        void StopMarquee()
        {
            pillTextShift.BeginAnimation(TranslateTransform.XProperty, null);
            pillTextShift.X = 0;
        }

        TextBlock CloneRunBlock(TextBlock source)
        {
            var tb = UI.T("", 12);
            tb.TextWrapping = TextWrapping.NoWrap;
            tb.TextTrimming = TextTrimming.None;
            tb.Margin = new Thickness(0, 0, MarqueeGap, 0);
            tb.UseLayoutRounding = false;
            TextOptions.SetTextFormattingMode(tb, TextFormattingMode.Ideal);
            TextOptions.SetTextRenderingMode(tb, TextRenderingMode.Grayscale);
            TextOptions.SetTextHintingMode(tb, TextHintingMode.Animated);
            foreach (var inline in source.Inlines)
            {
                var run = inline as System.Windows.Documents.Run;
                if (run != null)
                    tb.Inlines.Add(new System.Windows.Documents.Run(run.Text) { Foreground = run.Foreground });
            }
            return tb;
        }

        void PopulateMarquee(double clipW, double textW)
        {
            double period = textW + MarqueeGap;
            int copies = Math.Max(2, (int)Math.Ceiling(clipW / period) + 1);

            pillMarquee.Children.Clear();
            for (int i = 0; i < copies; i++)
                pillMarquee.Children.Add(CloneRunBlock(pillText));

            if (pillMarquee.CacheMode == null)
                pillMarquee.CacheMode = new BitmapCache { SnapsToDevicePixels = false, EnableClearType = false };
        }

        void PrepareStaticMarquee()
        {
            StopMarquee();
            _lastMarqueeSig = "";
            if (pillText.Inlines.Count == 0)
            {
                _staticMarqueeKey = "";
                pillMarquee.Children.Clear();
                return;
            }
            if (_staticMarqueeKey == _marqueeKey && pillMarquee.Children.Count > 0) return;

            double clipW = pillTextClip.ActualWidth;
            if (clipW <= 0) clipW = 340.0;

            pillText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double textW = pillText.DesiredSize.Width;
            if (textW <= 0) { _staticMarqueeKey = ""; pillMarquee.Children.Clear(); return; }

            _staticMarqueeKey = _marqueeKey;
            PopulateMarquee(clipW, textW);
        }

        void EnsureStaticMarqueeSnapshot()
        {
            if (pillText.Inlines.Count == 0)
            {
                _staticMarqueeKey = "";
                pillMarquee.Children.Clear();
                return;
            }
            if (_staticMarqueeKey == _marqueeKey && pillMarquee.Children.Count > 0) return;

            double clipW = pillTextClip.ActualWidth;
            if (clipW <= 0) clipW = 340.0;
            pillText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double textW = pillText.DesiredSize.Width;
            if (textW <= 0) { _staticMarqueeKey = ""; pillMarquee.Children.Clear(); return; }

            _staticMarqueeKey = _marqueeKey;
            PopulateMarquee(clipW, textW);
        }

        void UpdateMarquee(bool force)
        {
            if (_isExpandRunning || open || closing) return;

            if (!SystemParameters.ClientAreaAnimation || pillText.Inlines.Count == 0)
            {
                StopMarquee();
                pillMarquee.CacheMode = null;
                pillMarquee.Children.Clear();
                _staticMarqueeKey = "";
                if (pillText.Inlines.Count > 0) pillMarquee.Children.Add(CloneRunBlock(pillText));
                return;
            }

            if (!edgeExpanded)
            {
                PrepareStaticMarquee();
                return;
            }

            double clipW = pillTextClip.ActualWidth;
            if (clipW <= 0) return;

            pillText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            double textW = pillText.DesiredSize.Width;
            if (textW <= 0) return;

            string sig = _marqueeKey + "|" + Math.Round(clipW) + "|" + Math.Round(textW);
            if (!force && _lastMarqueeSig == sig) return;
            _lastMarqueeSig = sig;
            _staticMarqueeKey = "";

            StopMarquee();
            PopulateMarquee(clipW, textW);

            // Đo lại đúng chiều rộng đã gồm MarqueeGap từ chính bản clone -> hết giật ở điểm nối vòng
            double period = textW + MarqueeGap;
            if (pillMarquee.Children.Count > 0)
            {
                var first = (TextBlock)pillMarquee.Children[0];
                first.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                if (first.DesiredSize.Width > 0) period = first.DesiredSize.Width;
            }

            int copies = Math.Max(2, (int)Math.Ceiling(clipW / period) + 1);
            while (pillMarquee.Children.Count < copies)
                pillMarquee.Children.Add(CloneRunBlock(pillText));

            if (period * copies <= 2048.0)
            {
                var bc = pillMarquee.CacheMode as BitmapCache;
                if (bc == null || bc.RenderAtScale != 1.0)
                    pillMarquee.CacheMode = new BitmapCache { RenderAtScale = 1.0, SnapsToDevicePixels = false, EnableClearType = false };
            }
            else
            {
                pillMarquee.CacheMode = null;
            }

            pillTextShift.BeginAnimation(TranslateTransform.XProperty, null);
            pillTextShift.X = 0;

            double speed = 25.0; // px/s; vẫn thấy bước chậm hơi gợn thì nhích lên 30.0 - 32.0
            double durationSec = Math.Max(1.5, period / speed);

            var anim = new DoubleAnimation(0, -period, TimeSpan.FromSeconds(durationSec))
            {
                BeginTime = TimeSpan.FromMilliseconds(180), // né cú vọt CPU ngay lúc chuyển bài
                RepeatBehavior = RepeatBehavior.Forever
            };
            // Không gọi Timeline.SetDesiredFrameRate để WPF tự đồng bộ đúng tần số quét thật
            pillTextShift.BeginAnimation(TranslateTransform.XProperty, anim);
        }

        // Self-check: "Sill.exe --shot <file.png> <tab title> <seconds>" opens one tab, waits, saves it, exits.
        public void ShotOne(string file, string tab, int seconds)
        {
            Open(true); Select(tab);
            var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(Math.Max(1, seconds)) };
            t.Tick += delegate
            {
                t.Stop();
                var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                bmp.Render(panel);
                var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                using (var f = System.IO.File.Create(file)) enc.Save(f);
                Application.Current.Shutdown();
            };
            t.Start();
        }

        // Self-check: "Sill.exe --shots <dir>" opens every tab, saves a PNG of each, then exits.
        public void Shots(string dir)
        {
            System.IO.Directory.CreateDirectory(dir);
            Open(true); int i = 0;
            var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1800) };
            t.Tick += delegate
            {
                if (i > 0)
                {
                    var bmp = new System.Windows.Media.Imaging.RenderTargetBitmap((int)panel.ActualWidth, (int)panel.ActualHeight, 96, 96, PixelFormats.Pbgra32);
                    bmp.Render(panel);
                    var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
                    enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bmp));
                    using (var f = System.IO.File.Create(System.IO.Path.Combine(dir, i.ToString("00") + "-" + mods[i - 1].Title + ".png"))) enc.Save(f);
                }
                if (i == mods.Count) { t.Stop(); Application.Current.Shutdown(); return; }
                Select(mods[i++]);
            };
            t.Start();
        }

        // ---- Win32: hide from Alt-Tab, configurable global hotkey ----
        public string ActiveHotkey { get { return Hotkey.Format(_hotkeyMods, _hotkeyVk); } }

        public bool SetHotkey(string text)
        {
            uint mods, vk;
            if (!Hotkey.TryParse(text, out mods, out vk)) return false;
            if (_hotkeyHwnd == IntPtr.Zero)
            {
                _hotkeyMods = mods; _hotkeyVk = vk;
                return true;
            }
            uint oldMods = _hotkeyMods, oldVk = _hotkeyVk;
            UnregisterHotKey(_hotkeyHwnd, 1);
            if (RegisterHotKey(_hotkeyHwnd, 1, mods | 0x4000, vk))
            {
                _hotkeyMods = mods; _hotkeyVk = vk;
                return true;
            }
            RegisterHotKey(_hotkeyHwnd, 1, oldMods | 0x4000, oldVk);
            return false;
        }

        void HookWindow()
        {
            var h = new WindowInteropHelper(this).Handle;
            SetWindowLong(h, -20, GetWindowLong(h, -20) | 0x80);          // WS_EX_TOOLWINDOW
            _hotkeyHwnd = h;
            if (!RegisterHotKey(h, 1, _hotkeyMods | 0x4000, _hotkeyVk))   // NOREPEAT + configured hotkey
                Store.Log(new Exception("RegisterHotKey failed: " + Hotkey.Format(_hotkeyMods, _hotkeyVk)));
            HwndSource.FromHwnd(h).AddHook(delegate(IntPtr hwnd, int msg, IntPtr w, IntPtr l, ref bool handled)
            {
                if (msg == 0x0312) { Toggle(); handled = true; }
                return IntPtr.Zero;
            });
        }

        bool FullScreenInFront()
        {
            var h = GetForegroundWindow();
            if (h == IntPtr.Zero || h == new WindowInteropHelper(this).Handle) return false;
            var cls = new System.Text.StringBuilder(64); GetClassName(h, cls, 64);
            var c = cls.ToString();
            if (c == "Progman" || c == "WorkerW" || c == "Shell_TrayWnd") return false;   // the desktop itself is "full screen"
            RECT r; if (!GetWindowRect(h, out r)) return false;
            var s = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            return r.L <= s.Left && r.T <= s.Top && r.R >= s.Right && r.B >= s.Bottom;
        }

        [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
        [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
        [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
        [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
        [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint vk);
        [DllImport("user32.dll")] static extern bool UnregisterHotKey(IntPtr h, int id);
    }
}
