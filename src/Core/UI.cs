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
        public static readonly Brush Bg = B("#0F0F0F"), Card = B("#1A1A1A"), Card2 = B("#242424"), Line = B("#2A2A2A"),
            Text = B("#EDEDED"), Muted = B("#8C8C8C"),
            Accent = B("#FB923C"), Danger = B("#F87171"), Ok = B("#4ADE80");
        // Shared, non-frozen accent brushes: SetAccent mutates their Color in place so live visuals update.
        public static readonly SolidColorBrush Primary = Raw("#2DD4BF"), OnPrimary = Raw("#04201C");
        public static readonly FontFamily Font = new FontFamily("Segoe UI"),
            IconFont = new FontFamily("Segoe MDL2 Assets, Segoe UI Symbol");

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

        // Rounded surface. title is optional small caps label on top.
        public static Border CardBox(UIElement child, string title = null)
        {
            UIElement content = child;
            if (title != null)
            {
                var d = new DockPanel();
                var h = T(title.ToUpperInvariant(), 11, Muted); h.Margin = new Thickness(0, 0, 0, 6);
                DockPanel.SetDock(h, Dock.Top); d.Children.Add(h); d.Children.Add(child); content = d;
            }
            return new Border { Background = Card, CornerRadius = new CornerRadius(12), Padding = new Thickness(12), Child = content };
        }

        public static Button Btn(string text, Action click, bool primary = false)
        {
            var b = new Button { Content = text };
            if (primary) { b.Background = Primary; b.Foreground = OnPrimary; b.FontWeight = FontWeights.SemiBold; }
            if (click != null) b.Click += delegate { click(); };
            return b;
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
            if (multiline) { t.AcceptsReturn = true; t.TextWrapping = TextWrapping.Wrap; t.VerticalScrollBarVisibility = ScrollBarVisibility.Auto; }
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
            return (ResourceDictionary)XamlReader.Parse(@"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
 <Style TargetType='Button'>
  <Setter Property='Foreground' Value='#E8F1F0'/><Setter Property='Background' Value='#1E2729'/>
  <Setter Property='Padding' Value='12,6'/><Setter Property='FontSize' Value='13'/><Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Button'>
   <Border x:Name='bd' Background='{TemplateBinding Background}' CornerRadius='8' Padding='{TemplateBinding Padding}' BorderThickness='1' BorderBrush='Transparent'>
    <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/></Border>
   <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='bd' Property='Opacity' Value='0.82'/></Trigger>
    <Trigger Property='IsPressed' Value='True'><Setter TargetName='bd' Property='Opacity' Value='0.6'/></Trigger>
    <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='bd' Property='BorderBrush' Value='{DynamicResource SillPrimaryBrush}'/></Trigger>
    <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='TextBox'>
  <Setter Property='Foreground' Value='#E8F1F0'/><Setter Property='Background' Value='#1E2729'/><Setter Property='CaretBrush' Value='{DynamicResource SillPrimaryBrush}'/>
  <Setter Property='Padding' Value='6,5'/><Setter Property='FontSize' Value='13'/><Setter Property='SelectionBrush' Value='{DynamicResource SillPrimaryBrush}'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='TextBox'>
   <Border x:Name='bd' Background='{TemplateBinding Background}' CornerRadius='8' BorderThickness='1' BorderBrush='Transparent'>
    <Grid><TextBlock x:Name='ph' Text='{TemplateBinding Tag}' Foreground='#8FA3A3' Margin='9,6,6,5' Visibility='Collapsed' IsHitTestVisible='False'/>
     <ScrollViewer x:Name='PART_ContentHost' Margin='{TemplateBinding Padding}'/></Grid></Border>
   <ControlTemplate.Triggers>
    <Trigger Property='Text' Value=''><Setter TargetName='ph' Property='Visibility' Value='Visible'/></Trigger>
    <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='bd' Property='BorderBrush' Value='{DynamicResource SillPrimaryBrush}'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ListBox'>
  <Setter Property='Background' Value='Transparent'/><Setter Property='BorderThickness' Value='0'/><Setter Property='Foreground' Value='#E8F1F0'/>
  <Setter Property='ScrollViewer.HorizontalScrollBarVisibility' Value='Disabled'/>
 </Style>
 <Style TargetType='ListBoxItem'>
  <Setter Property='HorizontalContentAlignment' Value='Stretch'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ListBoxItem'>
   <Border x:Name='bd' Background='Transparent' CornerRadius='8' Padding='8,6' Margin='0,1'><ContentPresenter/></Border>
   <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='bd' Property='Background' Value='#151B1D'/></Trigger>
    <Trigger Property='IsSelected' Value='True'><Setter TargetName='bd' Property='Background' Value='#1E2729'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='CheckBox'>
  <Setter Property='Foreground' Value='#E8F1F0'/><Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='CheckBox'>
   <StackPanel Orientation='Horizontal' Background='Transparent'>
    <Border x:Name='box' Width='18' Height='18' CornerRadius='5' Background='#1E2729' BorderBrush='#3A4749' BorderThickness='1' VerticalAlignment='Center'>
     <TextBlock x:Name='tick' Text='&#xE73E;' FontFamily='Segoe MDL2 Assets' FontSize='11' FontWeight='Bold' Foreground='{DynamicResource SillOnPrimaryBrush}' HorizontalAlignment='Center' VerticalAlignment='Center' Visibility='Collapsed'/></Border>
    <ContentPresenter Margin='8,0,0,0' VerticalAlignment='Center'/></StackPanel>
   <ControlTemplate.Triggers>
    <Trigger Property='IsChecked' Value='True'><Setter TargetName='box' Property='Background' Value='{DynamicResource SillPrimaryBrush}'/><Setter TargetName='box' Property='BorderBrush' Value='{DynamicResource SillPrimaryBrush}'/><Setter TargetName='tick' Property='Visibility' Value='Visible'/></Trigger>
    <Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='box' Property='BorderBrush' Value='{DynamicResource SillPrimaryBrush}'/></Trigger>
    <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.4'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ScrollBar'>
  <Setter Property='Width' Value='8'/><Setter Property='MinWidth' Value='8'/><Setter Property='Background' Value='Transparent'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
   <Track x:Name='PART_Track' IsDirectionReversed='True'>
    <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'><Border Background='#3A4749' CornerRadius='3' Margin='2,0,0,0'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
   </Track></ControlTemplate></Setter.Value></Setter>
  <Style.Triggers><Trigger Property='Orientation' Value='Horizontal'>
   <Setter Property='Width' Value='Auto'/><Setter Property='MinWidth' Value='0'/><Setter Property='Height' Value='8'/><Setter Property='MinHeight' Value='8'/>
   <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
    <Track x:Name='PART_Track'>
     <Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'><Border Background='#3A4749' CornerRadius='3' Margin='0,2,0,0'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
    </Track></ControlTemplate></Setter.Value></Setter>
  </Trigger></Style.Triggers>
 </Style>
 <Style TargetType='Slider'>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='Slider'>
   <Grid MinHeight='22' Background='Transparent'>
    <Border Height='4' CornerRadius='2' Background='#2A3537' VerticalAlignment='Center'/>
    <Track x:Name='PART_Track'>
     <Track.DecreaseRepeatButton><RepeatButton Command='Slider.DecreaseLarge' Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'>
      <Border Background='Transparent'><Border Height='4' CornerRadius='2' Background='{DynamicResource SillPrimaryBrush}' VerticalAlignment='Center'/></Border></ControlTemplate></RepeatButton.Template></RepeatButton></Track.DecreaseRepeatButton>
     <Track.IncreaseRepeatButton><RepeatButton Command='Slider.IncreaseLarge' Focusable='False'><RepeatButton.Template><ControlTemplate TargetType='RepeatButton'>
      <Border Background='Transparent'/></ControlTemplate></RepeatButton.Template></RepeatButton></Track.IncreaseRepeatButton>
     <Track.Thumb><Thumb Cursor='Hand'><Thumb.Template><ControlTemplate TargetType='Thumb'><Ellipse Width='16' Height='16' Fill='#E8F1F0'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb>
    </Track></Grid></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ComboBox'>
  <Setter Property='Foreground' Value='#E8F1F0'/><Setter Property='FontSize' Value='13'/><Setter Property='MinHeight' Value='32'/><Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ComboBox'>
   <Grid>
    <ToggleButton IsChecked='{Binding IsDropDownOpen, Mode=TwoWay, RelativeSource={RelativeSource TemplatedParent}}' Focusable='False' ClickMode='Press'>
     <ToggleButton.Template><ControlTemplate TargetType='ToggleButton'>
      <Border x:Name='bd' Background='#1E2729' CornerRadius='8' BorderThickness='1' BorderBrush='Transparent'>
       <TextBlock Text='&#xE70D;' FontFamily='Segoe MDL2 Assets' FontSize='10' Foreground='#8FA3A3' HorizontalAlignment='Right' VerticalAlignment='Center' Margin='0,0,10,0'/></Border>
      <ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='bd' Property='BorderBrush' Value='#3A4749'/></Trigger></ControlTemplate.Triggers>
     </ControlTemplate></ToggleButton.Template></ToggleButton>
    <ContentPresenter IsHitTestVisible='False' Content='{TemplateBinding SelectionBoxItem}' ContentTemplate='{TemplateBinding SelectionBoxItemTemplate}' Margin='10,0,28,0' VerticalAlignment='Center'/>
    <Border x:Name='ring' CornerRadius='8' BorderThickness='1' BorderBrush='{DynamicResource SillPrimaryBrush}' IsHitTestVisible='False' Visibility='Collapsed'/>
    <Popup x:Name='PART_Popup' IsOpen='{TemplateBinding IsDropDownOpen}' Placement='Bottom' AllowsTransparency='True' Focusable='False' PopupAnimation='Fade'>
     <Border Background='#1E2729' BorderBrush='#3A4749' BorderThickness='1' CornerRadius='8' Padding='3' Margin='0,3,0,0' MinWidth='{TemplateBinding ActualWidth}' MaxHeight='210'>
      <ScrollViewer VerticalScrollBarVisibility='Auto'><ItemsPresenter/></ScrollViewer></Border></Popup>
   </Grid>
   <ControlTemplate.Triggers><Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='ring' Property='Visibility' Value='Visible'/></Trigger></ControlTemplate.Triggers>
  </ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ComboBoxItem'>
  <Setter Property='Foreground' Value='#E8F1F0'/>
  <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ComboBoxItem'>
   <Border x:Name='bd' Background='Transparent' CornerRadius='6' Padding='9,6'><ContentPresenter/></Border>
   <ControlTemplate.Triggers>
    <Trigger Property='IsHighlighted' Value='True'><Setter TargetName='bd' Property='Background' Value='#2A3537'/></Trigger>
    <Trigger Property='IsSelected' Value='True'><Setter Property='Foreground' Value='{DynamicResource SillPrimaryBrush}'/></Trigger>
   </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
 </Style>
 <Style TargetType='ToolTip'><Setter Property='Background' Value='#1E2729'/><Setter Property='Foreground' Value='#E8F1F0'/><Setter Property='BorderBrush' Value='#2A3537'/></Style>
</ResourceDictionary>");
        }
    }
}
