using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Sill
{
    // Pet: a small friendly character drawn with WPF shapes. One timer, running only while the tab is shown.
    public class PetTool : Module
    {
        // Persisted as Store "pet".
        public class Settings
        {
            public string Name { get; set; }
            public Settings() { Name = "Bông"; }
        }

        const double FigLeft = 30, BaseTop = 34, EyeY = 76;
        const int HopSteps = 8;
        static readonly double[] EyeX = { 80, 120 };

        // Two lines per time of day: morning, afternoon, evening, late night.
        static readonly string[] Lines =
        {
            "Chào buổi sáng! Uống nước rồi bắt đầu nhé.",
            "Sáng nay bạn ngủ ngon chứ?",
            "Buổi chiều rồi, nghỉ tay một chút nhé.",
            "Đừng quên ăn trưa đầy đủ nha!",
            "Tối nay bạn có kế hoạch gì vui không?",
            "Cuối ngày rồi, bạn giỏi lắm!",
            "Khuya rồi, đi ngủ sớm nhé.",
            "Đừng thức quá khuya, mình buồn ngủ rồi..."
        };
        static readonly string[] Moods =
        {
            "Tươi tỉnh, sẵn sàng làm việc",
            "Hơi uể oải sau bữa trưa",
            "Thư giãn buổi tối",
            "Buồn ngủ rồi, đi nghỉ thôi"
        };

        Settings cfg;
        readonly Random rng = new Random();
        Canvas stage, figure;
        Ellipse[] eyes, pupils;
        Border bubble;
        TextBlock bubbleText, moodText;
        TextBox nameBox;
        DispatcherTimer timer;
        int tick, blinkLeft, nextBlink = 30, hopStep = HopSteps, bubbleLeft;

        public override string Title { get { return "Pet"; } }
        public override string Icon { get { return ""; } }
        public override int Order { get { return 170; } }
        public override string Keywords { get { return "thú cưng bạn nhỏ"; } }

        public override FrameworkElement CreateView()
        {
            EnsureCfg();

            stage = new Canvas { Width = 260, Height = 210 };
            figure = new Canvas { Width = 200, Height = 170, Background = Brushes.Transparent, Cursor = Cursors.Hand };
            Canvas.SetLeft(figure, FigLeft);
            Canvas.SetTop(figure, BaseTop);
            figure.MouseLeftButtonUp += delegate { Speak(); };

            var body = Dot(130, 120, UI.Primary, 100, 85);
            var cheekL = Dot(14, 8, UI.Accent, 62, 98);
            var cheekR = Dot(14, 8, UI.Accent, 138, 98);
            cheekL.Opacity = 0.6; cheekR.Opacity = 0.6;

            var saucer = new Rectangle { Width = 36, Height = 4, Fill = UI.Muted, RadiusX = 2, RadiusY = 2 };
            Canvas.SetLeft(saucer, 146); Canvas.SetTop(saucer, 142);
            var handle = new Ellipse { Width = 12, Height = 12, Stroke = UI.Accent, StrokeThickness = 3 };
            Canvas.SetLeft(handle, 170); Canvas.SetTop(handle, 120);
            var cup = new Rectangle { Width = 26, Height = 24, Fill = UI.Accent, RadiusX = 4, RadiusY = 4 };
            Canvas.SetLeft(cup, 150); Canvas.SetTop(cup, 118);

            eyes = new Ellipse[2];
            pupils = new Ellipse[2];
            for (int i = 0; i < 2; i++)
            {
                eyes[i] = Dot(18, 22, UI.Text, EyeX[i], EyeY);
                pupils[i] = Dot(8, 8, UI.Bg, EyeX[i], EyeY);
            }

            var mouth = new Path
            {
                Data = Geometry.Parse("M 0,0 Q 10,12 20,0"), Stroke = UI.Bg, StrokeThickness = 2.5,
                StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round
            };
            Canvas.SetLeft(mouth, 90); Canvas.SetTop(mouth, 100);

            foreach (UIElement e in new UIElement[] { body, cheekL, cheekR, saucer, handle, cup, eyes[0], eyes[1], pupils[0], pupils[1], mouth })
                figure.Children.Add(e);

            bubbleText = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = UI.Text, FontSize = 13, MaxWidth = 230 };
            bubble = new Border
            {
                Background = UI.Card2, CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 6, 10, 6),
                MaxWidth = 240, Visibility = Visibility.Collapsed, Child = bubbleText
            };
            Canvas.SetLeft(bubble, 10); Canvas.SetTop(bubble, 2);

            stage.Children.Add(figure);
            stage.Children.Add(bubble);
            var left = UI.CardBox(stage, "Bạn nhỏ");
            left.Margin = new Thickness(0, 0, 8, 0);

            nameBox = UI.Input("Đặt tên cho bạn");
            nameBox.Text = cfg.Name ?? "";
            nameBox.TextChanged += delegate { cfg.Name = nameBox.Text; Store.Save("pet", cfg); };

            moodText = UI.T(Mood(DateTime.Now), 13, UI.Text);
            var hello = UI.Btn("Chào trên notch", delegate { App.Notch.Flash(DisplayName() + " chào bạn!", 3, UI.Primary); }, true);
            hello.HorizontalAlignment = HorizontalAlignment.Left;

            var right = UI.CardBox(UI.Col(
                UI.T("Tên", 11, UI.Muted),
                UI.Pad(nameBox, 0, 4, 0, 0),
                UI.Pad(UI.T("Tâm trạng", 11, UI.Muted), 0, 14, 0, 0),
                moodText,
                UI.Pad(hello, 0, 16, 0, 0),
                UI.Pad(UI.T("Bấm vào bạn nhỏ để trò chuyện.", 11, UI.Muted), 0, 14, 0, 0)), "Thông tin");

            return UI.Cols("300,*", left, right);
        }

        public override void OnShow()
        {
            if (timer == null)
            {
                timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
                timer.Tick += delegate { Tick(); };
            }
            if (moodText != null) moodText.Text = Mood(DateTime.Now);
            timer.Start();
        }

        public override void OnHide()
        {
            if (timer != null) timer.Stop();
        }

        public override FrameworkElement HomeTile()
        {
            EnsureCfg();
            return UI.Col(UI.T(DisplayName(), 20, UI.Text, true), UI.T(Mood(DateTime.Now), 12, UI.Muted));
        }

        void Tick()
        {
            if (figure == null) return;
            tick++;

            bool blinking = false;
            if (blinkLeft > 0) { blinking = true; blinkLeft--; }
            else if (tick >= nextBlink) { blinking = true; blinkLeft = 1; nextBlink = tick + 30 + rng.Next(20); }

            double bob = Math.Sin(tick * 0.3) * 3;
            double hop = 0;
            if (hopStep < HopSteps) { hop = -Math.Sin((double)hopStep / HopSteps * Math.PI) * 16; hopStep++; }
            double top = BaseTop + bob + hop;
            Canvas.SetTop(figure, top);

            Point m = Mouse.GetPosition(stage);
            for (int i = 0; i < 2; i++)
            {
                // Pupils look toward the pointer, at most 3.5 px from centre.
                double dx = m.X - (FigLeft + EyeX[i]), dy = m.Y - (top + EyeY);
                double len = Math.Sqrt(dx * dx + dy * dy);
                double gx = 0, gy = 0;
                if (len > 0.5)
                {
                    double f = Math.Min(len, 80) / 80.0 * 3.5;
                    gx = dx / len * f; gy = dy / len * f;
                }

                eyes[i].Height = blinking ? 3 : 22;
                Canvas.SetLeft(eyes[i], EyeX[i] - 9);
                Canvas.SetTop(eyes[i], EyeY - eyes[i].Height / 2);
                pupils[i].Visibility = blinking ? Visibility.Collapsed : Visibility.Visible;
                Canvas.SetLeft(pupils[i], EyeX[i] + gx - 4);
                Canvas.SetTop(pupils[i], EyeY + gy - 4);
            }

            if (bubbleLeft > 0)
            {
                bubbleLeft--;
                if (bubbleLeft == 0) bubble.Visibility = Visibility.Collapsed;
            }
        }

        void Speak()
        {
            int phase = Phase(DateTime.Now.Hour);
            bubbleText.Text = Lines[phase * 2 + rng.Next(2)];
            bubble.Visibility = Visibility.Visible;
            bubbleLeft = 35;   // about 3.5 s at 10 ticks per second
            hopStep = 0;
        }

        // 0 morning (5-10h), 1 afternoon (11-16h), 2 evening (17-21h), 3 late night.
        static int Phase(int h)
        {
            if (h >= 5 && h < 11) return 0;
            if (h >= 11 && h < 17) return 1;
            if (h >= 17 && h < 22) return 2;
            return 3;
        }

        static string Mood(DateTime t)
        {
            return Moods[Phase(t.Hour)];
        }

        static Ellipse Dot(double w, double h, Brush fill, double cx, double cy)
        {
            var e = new Ellipse { Width = w, Height = h, Fill = fill };
            Canvas.SetLeft(e, cx - w / 2);
            Canvas.SetTop(e, cy - h / 2);
            return e;
        }

        string DisplayName()
        {
            EnsureCfg();
            string n = cfg.Name == null ? "" : cfg.Name.Trim();
            return n.Length == 0 ? "Bông" : n;
        }

        void EnsureCfg()
        {
            if (cfg != null) return;
            cfg = Store.Load<Settings>("pet");
            if (cfg == null) cfg = new Settings();
        }
    }
}
