using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Sill
{
    // Design tokens + control factories. Modules use these instead of raw colors so a restyle is one file.
    public static class UI
    {
        // Neutral greys only: the accent is reserved for the main action and live state, never for "selected".
        public static readonly Brush Bg = B("#0B0B0C"), Card = B("#161618"), Card2 = B("#222225"), Line = B("#29292D"),
            Text = B("#F4F4F5"), Muted = B("#9C9CA5"),
            Accent = B("#FB923C"), Danger = B("#F87171"), Ok = B("#4ADE80"),
            Trough = B("#12FFFFFF"), Selected = B("#2EFFFFFF");   // segmented control: groove and chosen item, on any surface
        // Shared, non-frozen accent brushes: SetAccent mutates their Color in place so live visuals update.
        public static readonly SolidColorBrush Primary = Raw("#2DD4BF"), OnPrimary = Raw("#04201C");
        // Windows 11 faces first, Windows 10 faces as fallback (same glyph codes).
        public static readonly FontFamily Font = new FontFamily("Segoe UI Variable Text, Segoe UI Variable, Segoe UI"),
            IconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets, Segoe UI Symbol");

        public static SolidColorBrush B(string hex)
        {
            var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex); b.Freeze(); return b;
        }

        static SolidColorBrush Raw(string hex)
        {
            return (SolidColorBrush)new BrushConverter().ConvertFromString(hex);
        }

        static Color HexColor(string hex)
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }

        public class AccentPreset
        {
            public string Key, Name;
            public Color Primary, OnPrimary;
            public AccentPreset(string key, string name, Color primary, Color onPrimary)
            {
                Key = key; Name = name; Primary = primary; OnPrimary = onPrimary;
            }
        }

        public static readonly AccentPreset[] Accents = new AccentPreset[]
        {
            new AccentPreset("teal", "Xanh ngọc", HexColor("#2DD4BF"), HexColor("#04201C")),
            new AccentPreset("blue", "Xanh dương", HexColor("#60A5FA"), HexColor("#0B1B33")),
            new AccentPreset("violet", "Tím", HexColor("#A78BFA"), HexColor("#1B1035")),
            new AccentPreset("amber", "Hổ phách", HexColor("#FBBF24"), HexColor("#251A00")),
            new AccentPreset("rose", "Hồng", HexColor("#FB7185"), HexColor("#2B0B12")),
            new AccentPreset("green", "Lá", HexColor("#4ADE80"), HexColor("#052E16"))
        };

        public static string AccentKey = "teal";

        public static string NormalizeAccent(string key)
        {
            if (string.IsNullOrEmpty(key)) return "teal";
            key = key.Trim().ToLowerInvariant();
            foreach (var a in Accents) if (a.Key == key) return key;
            return "teal";
        }

        public static void SetAccent(string key)
        {
            string k = NormalizeAccent(key);
            foreach (var a in Accents)
            {
                if (a.Key != k) continue;
                AccentKey = a.Key;
                Primary.Color = a.Primary;
                OnPrimary.Color = a.OnPrimary;
                // Styles receive fresh brushes: WPF freezes brushes that live in sealed templates/resources.
                var app = Application.Current;
                if (app != null)
                {
                    app.Resources["SillPrimaryBrush"] = new SolidColorBrush(a.Primary);
                    app.Resources["SillOnPrimaryBrush"] = new SolidColorBrush(a.OnPrimary);
                }
                return;
            }
        }

        public static string MotionKey = "balanced";
        public static double MotionScale = 1.0;

        public static string NormalizeMotion(string key)
        {
            if (string.IsNullOrEmpty(key)) return "balanced";
            key = key.Trim().ToLowerInvariant();
            if (key == "snappy" || key == "gentle") return key;
            return "balanced";
        }

        public static void SetMotion(string key)
        {
            MotionKey = NormalizeMotion(key);
            MotionScale = MotionKey == "snappy" ? 0.72 : MotionKey == "gentle" ? 1.35 : 1.0;
        }

        public static TimeSpan Dur(double ms)
        {
            return TimeSpan.FromMilliseconds(Math.Max(1.0, ms * MotionScale));
        }

        public static TextBlock T(string s, double size = 13, Brush fg = null, bool bold = false)
        {
            return new TextBlock
            {
                Text = s, FontSize = size, Foreground = fg ?? Text, VerticalAlignment = VerticalAlignment.Center,
                FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis
            };
        }

        public static TextBlock Icon(string glyph, double size = 16, Brush fg = null)
        {
            var t = T(glyph, size, fg); t.FontFamily = IconFont; t.HorizontalAlignment = HorizontalAlignment.Center; return t;
        }

        static BitmapSource logo;
        public static Image Logo(double height = 20)
        {
            if (logo == null)
            {
                using (var s = typeof(UI).Assembly.GetManifestResourceStream("sill-logo.png"))
                {
                    if (s != null)
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.DecodePixelHeight = 256;
                        bmp.StreamSource = s;
                        bmp.EndInit();
                        bmp.Freeze();
                        logo = bmp;
                    }
                }
            }
            var img = new Image { Height = height, Source = logo, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }

        // Rounded surface. title is an optional quiet label on top.
        public static Border CardBox(UIElement child, string title = null)
        {
            UIElement content = child;
            if (title != null)
            {
                var d = new DockPanel();
                var h = T(title, 12, Muted); h.Margin = new Thickness(0, 0, 0, 6);
                DockPanel.SetDock(h, Dock.Top); d.Children.Add(h); d.Children.Add(child); content = d;
            }
            return new Border { Background = Card, CornerRadius = new CornerRadius(16), Padding = new Thickness(14, 12, 14, 12), Child = content };
        }

        // Clickable card for Home: icon + label on top, summary below. A real Button, so it works from the keyboard too.
        public static Button Tile(UIElement child, string title, string glyph, Action click)
        {
            var head = Row(Pad(Icon(glyph, 13, Muted), 0, 0, 7), T(title, 12, Muted));
            head.Margin = new Thickness(0, 0, 0, 10);
            var b = new Button { Content = Col(head, child), Style = Named("SillTile") };
            System.Windows.Automation.AutomationProperties.SetName(b, title);
            if (click != null) b.Click += delegate { click(); };
            return b;
        }

        static Style Named(string key) { return (Style)Application.Current.Resources[key]; }

        public static Button Btn(string text, Action click, bool primary = false)
        {
            var b = new Button { Content = text };
            if (primary) { b.Background = Primary; b.Foreground = OnPrimary; b.FontWeight = FontWeights.SemiBold; }
            if (click != null) b.Click += delegate { click(); };
            return b;
        }

        // Quiet button for secondary actions: no fill until hovered.
        public static Button Ghost(string text, Action click)
        {
            var b = Btn(text, click);
            b.Background = Brushes.Transparent; b.Foreground = Muted;
            return b;
        }

        // Segmented control: pick one of a few. Wrap the buttons in Segment, then Mark the chosen one.
        public static Border Segment(params UIElement[] buttons)
        {
            foreach (var u in buttons)
            {
                var b = u as Button;
                if (b != null) { b.Margin = new Thickness(0); b.Padding = new Thickness(11, 5, 11, 5); b.MinHeight = 28; }
            }
            return new Border
            {
                Background = Trough, CornerRadius = new CornerRadius(11), Padding = new Thickness(2),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Child = Row(buttons)
            };
        }

        public static void Mark(Button b, bool on)
        {
            b.Background = on ? Selected : Brushes.Transparent;
            b.Foreground = on ? Text : Muted;
        }

        public static CheckBox Switch()
        {
            return new CheckBox { Style = Named("SillSwitch"), VerticalAlignment = VerticalAlignment.Center };
        }

        // Button that opens a small menu: one control instead of a row of similar ones. Args: label, action, label, action...
        public static Button MenuBtn(string text, bool primary, params object[] items)
        {
            var menu = new ContextMenu();
            for (int i = 0; i + 1 < items.Length; i += 2)
            {
                var act = (Action)items[i + 1];
                var it = new MenuItem { Header = (string)items[i] };
                it.Click += delegate { act(); };
                menu.Items.Add(it);
            }
            var b = Btn(text, null, primary);
            b.Click += delegate
            {
                menu.PlacementTarget = b; menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
                menu.VerticalOffset = 4; menu.IsOpen = true;
            };
            return b;
        }

        // Row action (remove, unpin...) that stays out of sight until its row is hovered or it gets keyboard focus.
        public static void RevealOnHover(FrameworkElement row, Button b)
        {
            Action sync = delegate { b.Opacity = row.IsMouseOver || b.IsKeyboardFocused ? 1 : 0.3; };
            row.MouseEnter += delegate { sync(); }; row.MouseLeave += delegate { sync(); };
            b.GotKeyboardFocus += delegate { sync(); }; b.LostKeyboardFocus += delegate { sync(); };
            sync();
        }

        public static Button IconBtn(string glyph, string tip, Action click)
        {
            var b = new Button
            {
                Content = Icon(glyph, 14), ToolTip = tip, Background = Brushes.Transparent,
                Padding = new Thickness(8), MinWidth = 32, MinHeight = 32
            };
            System.Windows.Automation.AutomationProperties.SetName(b, tip ?? "");
            if (click != null) b.Click += delegate { click(); };
            return b;
        }

        public static TextBox Input(string placeholder = null, bool multiline = false)
        {
            var t = new TextBox { Tag = placeholder };
            if (multiline) { t.VerticalContentAlignment = VerticalAlignment.Top; t.AcceptsReturn = true; t.TextWrapping = TextWrapping.Wrap; t.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; }
            return t;
        }

        public static ScrollViewer Scroll(UIElement child)
        {
            return new ScrollViewer { Content = child, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        }

        public static StackPanel Row(params UIElement[] kids) { return Stack(Orientation.Horizontal, kids); }
        public static StackPanel Col(params UIElement[] kids) { return Stack(Orientation.Vertical, kids); }
        static StackPanel Stack(Orientation o, UIElement[] kids)
        {
            var s = new StackPanel { Orientation = o };
            foreach (var k in kids) if (k != null) s.Children.Add(k);
            return s;
        }

        // Grid with columns from a spec like "220,*,auto". Children are placed left to right.
        public static Grid Cols(string spec, params UIElement[] kids) { return Split(spec, true, kids); }
        public static Grid Rows(string spec, params UIElement[] kids) { return Split(spec, false, kids); }
        static Grid Split(string spec, bool cols, UIElement[] kids)
        {
            var g = new Grid(); var parts = spec.Split(',');
            for (int i = 0; i < parts.Length; i++)
            {
                var p = parts[i].Trim().ToLowerInvariant();
                GridLength len = p == "*" ? new GridLength(1, GridUnitType.Star)
                    : p == "auto" ? GridLength.Auto
                    : p.EndsWith("*") ? new GridLength(double.Parse(p.TrimEnd('*')), GridUnitType.Star)
                    : new GridLength(double.Parse(p));
                if (cols) g.ColumnDefinitions.Add(new ColumnDefinition { Width = len });
                else g.RowDefinitions.Add(new RowDefinition { Height = len });
                if (i < kids.Length && kids[i] != null)
                {
                    if (cols) Grid.SetColumn(kids[i], i); else Grid.SetRow(kids[i], i);
                    g.Children.Add(kids[i]);
                }
            }
            return g;
        }

        public static T Pad<T>(T el, double l, double t = 0, double r = 0, double b = 0) where T : FrameworkElement
        {
            el.Margin = new Thickness(l, t, r, b); return el;
        }

        public static ResourceDictionary Styles()
        {
            string xaml = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
 <Style x:Key='SillFocus'><Setter Property='Control.Template'><Setter.Value><ControlTemplate>
  <Rectangle Margin='-2' RadiusX='11' RadiusY='11' StrokeThickness='1.5' Stroke='{DynamicResource SillPrimaryBrush}'/></ControlTemplate></Setter.Value></Setter></Style>
 <Style TargetType='Button'>
  <Setter Property='Foreground' Value='{Text}'/><Setter Property='Background' Value='{Card2}'/><Setter Property='FocusVisualStyle' Value='{StaticResource SillFocus}'/>
  <Setter Property='Padding' Value='13,6'/><Setter Property='MinHeight' Value='32'/><Setter Property='FontSize' Value='13'/><Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
   <Grid x:Name='root'>
    <Border Background='{TemplateBinding Background}' CornerRadius='9'/>
    <Border x:Name='ov' Background='White' CornerRadius='9' Opacity='0' IsHitTestVisible='False'/>
    <ContentPresenter Margin='{TemplateBinding Padding}' HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='{TemplateBinding VerticalContentAlignment}'/></Grid>
   <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'>
     <Trigger.EnterActions><BeginStoryboard><Storyboard><DoubleAnimation Storyboard.TargetName='ov' Storyboard.TargetProperty='Opacity' To='0.09' Duration='0:0:0.12'/></Storyboard></BeginStoryboard></Trigger.EnterActions>
     <Trigger.ExitActions><BeginStoryboard><Storyboard><DoubleAnimation Storyboard.TargetName='ov' Storyboard.TargetProperty='Opacity' To='0' Duration='0:0:0.18'/></Storyboard></BeginStoryboard></Trigger.ExitActions></Trigger>
    <Trigger Property='IsPressed' Value='True'><Setter TargetName='root' Property='Opacity' Value='0.7'/></Trigger>
    <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style x:Key='SillTile' TargetType='Button'>
  <Setter Property='Foreground' Value='{Text}'/><Setter Property='Background' Value='{Card}'/><Setter Property='Padding' Value='16,14'/><Setter Property='Cursor' Value='Hand'/>
  <Setter Property='HorizontalContentAlignment' Value='Stretch'/><Setter Property='VerticalContentAlignment' Value='Top'/><Setter Property='FocusVisualStyle' Value='{StaticResource SillFocus}'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
   <Grid>
    <Border Background='{TemplateBinding Background}' CornerRadius='16'/>
    <Border x:Name='ov' Background='White' CornerRadius='16' Opacity='0' IsHitTestVisible='False'/>
    <ContentPresenter Margin='{TemplateBinding Padding}' HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='{TemplateBinding VerticalContentAlignment}'/></Grid>
   <ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'>
     <Trigger.EnterActions><BeginStoryboard><Storyboard><DoubleAnimation Storyboard.TargetName='ov' Storyboard.TargetProperty='Opacity' To='0.05' Duration='0:0:0.12'/></Storyboard></BeginStoryboard></Trigger.EnterActions>
     <Trigger.ExitActions><BeginStoryboard><Storyboard><DoubleAnimation Storyboard.TargetName='ov' Storyboard.TargetProperty='Opacity' To='0' Duration='0:0:0.18'/></Storyboard></BeginStoryboard></Trigger.ExitActions></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='TextBox'>
  <Setter Property='Foreground' Value='{Text}'/><Setter Property='Background' Value='{Card2}'/><Setter Property='CaretBrush' Value='{DynamicResource SillPrimaryBrush}'/>
  <Setter Property='Padding' Value='9,6'/><Setter Property='MinHeight' Value='32'/><Setter Property='FontSize' Value='13'/><Setter Property='SelectionBrush' Value='{DynamicResource SillPrimaryBrush}'/>
  <Setter Property='VerticalContentAlignment' Value='Center'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='TextBox'>
   <Border x:Name='bd' Background='{TemplateBinding Background}' CornerRadius='9' BorderThickness='1' BorderBrush='Transparent'>
    <Grid><TextBlock x:Name='ph' Text='{TemplateBinding Tag}' Foreground='{Muted}' Margin='{TemplateBinding Padding}' Padding='2,0,0,0' TextTrimming='CharacterEllipsis' VerticalAlignment='{TemplateBinding VerticalContentAlignment}' Visibility='Collapsed' IsHitTestVisible='False'/>
     <ScrollViewer x:Name='PART_ContentHost' VerticalAlignment='{TemplateBinding VerticalContentAlignment}'/></Grid></Border>
   <ControlTemplate.Triggers>
    <Trigger Property='Text' Value=''><Setter TargetName='ph' Property='Visibility' Value='Visible'/></Trigger>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='bd' Property='BorderBrush' Value='#1FFFFFFF'/></Trigger>
    <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='bd' Property='BorderBrush' Value='{DynamicResource SillPrimaryBrush}'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ListBox'>
  <Setter Property='Background' Value='Transparent'/><Setter Property='BorderThickness' Value='0'/><Setter Property='Foreground' Value='{Text}'/>
  <Setter Property='ScrollViewer.HorizontalScrollBarVisibility' Value='Disabled'/>
 </Style>
 <Style TargetType='ListBoxItem'>
  <Setter Property='HorizontalContentAlignment' Value='Stretch'/><Setter Property='FocusVisualStyle' Value='{StaticResource SillFocus}'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ListBoxItem'>
   <Border x:Name='bd' Background='Transparent' CornerRadius='9' Padding='10,6' Margin='0,1'><ContentPresenter/></Border>
   <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='bd' Property='Background' Value='#0DFFFFFF'/></Trigger>
    <Trigger Property='IsSelected' Value='True'><Setter TargetName='bd' Property='Background' Value='#1FFFFFFF'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='CheckBox'>
  <Setter Property='Foreground' Value='{Text}'/><Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource SillFocus}'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='CheckBox'>
   <StackPanel Orientation='Horizontal' Background='Transparent'>
    <Border x:Name='box' Width='18' Height='18' CornerRadius='6' Background='Transparent' BorderBrush='#55555C' BorderThickness='1.5' VerticalAlignment='Center'>
     <TextBlock x:Name='tick' Text='&#xE73E;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='11' Foreground='{DynamicResource SillOnPrimaryBrush}' HorizontalAlignment='Center' VerticalAlignment='Center' Visibility='Collapsed'/></Border>
    <ContentPresenter Margin='8,0,0,0' VerticalAlignment='Center'/></StackPanel>
   <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='box' Property='BorderBrush' Value='{Muted}'/></Trigger>
    <Trigger Property='IsChecked' Value='True'><Setter TargetName='box' Property='Background' Value='{DynamicResource SillPrimaryBrush}'/><Setter TargetName='box' Property='BorderBrush' Value='{DynamicResource SillPrimaryBrush}'/><Setter TargetName='tick' Property='Visibility' Value='Visible'/></Trigger>
    <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style x:Key='SillSwitch' TargetType='CheckBox'>
  <Setter Property='Foreground' Value='{Text}'/><Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource SillFocus}'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='CheckBox'>
   <DockPanel Background='Transparent' LastChildFill='True'>
    <Border x:Name='tr' DockPanel.Dock='Right' Width='38' Height='22' CornerRadius='11' Background='#3A3A40' VerticalAlignment='Center'>
     <Ellipse x:Name='kn' Width='16' Height='16' Fill='#F4F4F5' HorizontalAlignment='Left' Margin='3,0,0,0'><Ellipse.RenderTransform><TranslateTransform X='0'/></Ellipse.RenderTransform></Ellipse></Border>
    <ContentPresenter VerticalAlignment='Center' Margin='0,0,10,0'/></DockPanel>
   <ControlTemplate.Triggers>
    <Trigger Property='IsChecked' Value='True'><Setter TargetName='tr' Property='Background' Value='{DynamicResource SillPrimaryBrush}'/><Setter TargetName='kn' Property='Fill' Value='{DynamicResource SillOnPrimaryBrush}'/>
     <Trigger.EnterActions><BeginStoryboard><Storyboard><DoubleAnimation Storyboard.TargetName='kn' Storyboard.TargetProperty='(UIElement.RenderTransform).(TranslateTransform.X)' To='16' Duration='0:0:0.14'/></Storyboard></BeginStoryboard></Trigger.EnterActions>
     <Trigger.ExitActions><BeginStoryboard><Storyboard><DoubleAnimation Storyboard.TargetName='kn' Storyboard.TargetProperty='(UIElement.RenderTransform).(TranslateTransform.X)' To='0' Duration='0:0:0.14'/></Storyboard></BeginStoryboard></Trigger.ExitActions></Trigger>
    <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ScrollBar'>
  <Setter Property='Width' Value='8'/><Setter Property='MinWidth' Value='8'/><Setter Property='Background' Value='Transparent'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
   <Track x:Name='PART_Track' IsDirectionReversed='True'>
    <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'><Border Background='Transparent'><Border x:Name='th' Background='#26FFFFFF' CornerRadius='2' Margin='4,0,0,0'/></Border>
     <ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='th' Property='Background' Value='#59FFFFFF'/></Trigger></ControlTemplate.Triggers></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
   </Track></ControlTemplate></Setter.Value></Setter>
  <Style.Triggers><Trigger Property='Orientation' Value='Horizontal'>
   <Setter Property='Width' Value='Auto'/><Setter Property='MinWidth' Value='0'/><Setter Property='Height' Value='8'/><Setter Property='MinHeight' Value='8'/>
   <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
    <Track x:Name='PART_Track'>
     <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'><Border Background='#26FFFFFF' CornerRadius='2' Margin='0,4,0,0'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
    </Track></ControlTemplate></Setter.Value></Setter>
  </Trigger></Style.Triggers>
 </Style>
 <Style TargetType='Slider'>
  <Setter Property='FocusVisualStyle' Value='{StaticResource SillFocus}'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Slider'>
   <Grid MinHeight='22' Background='Transparent'>
    <Border Height='4' CornerRadius='2' Background='#33FFFFFF' VerticalAlignment='Center'/>
    <Track x:Name='PART_Track'>
     <Track.DecreaseRepeatButton><RepeatButton Command='Slider.DecreaseLarge' Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'>
      <Border Background='Transparent'><Border Height='4' CornerRadius='2' Background='{DynamicResource SillPrimaryBrush}' VerticalAlignment='Center'/></Border></ControlTemplate></RepeatButton.Template></RepeatButton></Track.DecreaseRepeatButton>
     <Track.IncreaseRepeatButton><RepeatButton Command='Slider.IncreaseLarge' Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'>
      <Border Background='Transparent'/></ControlTemplate></RepeatButton.Template></RepeatButton></Track.IncreaseRepeatButton>
     <Track.Thumb><Thumb Cursor='Hand'><Thumb.Template><ControlTemplate TargetType='Thumb'><Ellipse Width='14' Height='14' Fill='{Text}'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
    </Track></Grid></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ComboBox'>
  <Setter Property='Foreground' Value='{Text}'/><Setter Property='FontSize' Value='13'/><Setter Property='MinHeight' Value='32'/><Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource SillFocus}'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ComboBox'>
   <Grid>
    <ToggleButton IsChecked='{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}' Focusable='False' ClickMode='Press'>
     <ToggleButton.Template><ControlTemplate TargetType='ToggleButton'>
      <Border x:Name='bd' Background='{Card2}' CornerRadius='9' BorderThickness='1' BorderBrush='Transparent'>
       <TextBlock Text='&#xE70D;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='10' Foreground='{Muted}' HorizontalAlignment='Right' VerticalAlignment='Center' Margin='0,0,11,0'/></Border>
      <ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='bd' Property='BorderBrush' Value='#1FFFFFFF'/></Trigger></ControlTemplate.Triggers>
     </ControlTemplate></ToggleButton.Template></ToggleButton>
    <ContentPresenter IsHitTestVisible='False' Content='{TemplateBinding SelectionBoxItem}' ContentTemplate='{TemplateBinding SelectionBoxItemTemplate}' Margin='12,0,28,0' VerticalAlignment='Center'/>
    <Popup x:Name='PART_Popup' IsOpen='{TemplateBinding IsDropDownOpen}' Placement='Bottom' AllowsTransparency='True' Focusable='False' PopupAnimation='Fade'>
     <Border Background='{Card2}' BorderBrush='#24FFFFFF' BorderThickness='1' CornerRadius='11' Padding='4' Margin='0,4,0,0' MinWidth='{TemplateBinding ActualWidth}' MaxHeight='210'>
      <ScrollViewer VerticalScrollBarVisibility='Auto'><ItemsPresenter/></ScrollViewer></Border></Popup>
   </Grid>
  </ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ComboBoxItem'>
  <Setter Property='Foreground' Value='{Text}'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ComboBoxItem'>
   <Border x:Name='bd' Background='Transparent' CornerRadius='7' Padding='9,6'><ContentPresenter/></Border>
   <ControlTemplate.Triggers>
    <Trigger Property='IsHighlighted' Value='True'><Setter TargetName='bd' Property='Background' Value='#17FFFFFF'/></Trigger>
    <Trigger Property='IsSelected' Value='True'><Setter Property='Foreground' Value='{DynamicResource SillPrimaryBrush}'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ContextMenu'>
  <Setter Property='Foreground' Value='{Text}'/><Setter Property='FontSize' Value='13'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ContextMenu'>
   <Border Background='{Card2}' BorderBrush='#24FFFFFF' BorderThickness='1' CornerRadius='11' Padding='4' MinWidth='150'><StackPanel IsItemsHost='True'/></Border></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='MenuItem'>
  <Setter Property='Foreground' Value='{Text}'/><Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='MenuItem'>
   <Border x:Name='bd' Background='Transparent' CornerRadius='7' Padding='10,7'><ContentPresenter ContentSource='Header'/></Border>
   <ControlTemplate.Triggers><Trigger Property='IsHighlighted' Value='True'><Setter TargetName='bd' Property='Background' Value='#17FFFFFF'/></Trigger></ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ToolTip'>
  <Setter Property='Foreground' Value='{Text}'/><Setter Property='FontSize' Value='12'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ToolTip'>
   <Border Background='{Card2}' BorderBrush='#24FFFFFF' BorderThickness='1' CornerRadius='8' Padding='9,5'><ContentPresenter/></Border></ControlTemplate></Setter.Value></Setter>
 </Style>
</ResourceDictionary>";
            // One source for colours: the tokens above. {Card2} etc. in the XAML are filled in here.
            foreach (var p in new[] {
                new { K = "{Bg}", V = Bg }, new { K = "{Card}", V = Card }, new { K = "{Card2}", V = Card2 }, new { K = "{Line}", V = Line },
                new { K = "{Text}", V = Text }, new { K = "{Muted}", V = Muted } })
                xaml = xaml.Replace(p.K, p.V.ToString());
            return (ResourceDictionary)XamlReader.Parse(xaml);
        }
    }
}
