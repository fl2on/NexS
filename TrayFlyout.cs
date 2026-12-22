using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using WColor = System.Windows.Media.Color;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using Cursors = System.Windows.Input.Cursors;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using Pen = System.Windows.Media.Pen;
using Point = System.Windows.Point;
using Size = System.Windows.Size;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace NexS;

/// <summary>
/// The tray flyout (WPF), in the style of Windows 11's quick settings: status and live speeds on
/// top, one big connect button, switches for the protections, tiles for everything else. Opens
/// above the tray from the click point and closes when you click anywhere else.
/// </summary>
internal sealed class TrayFlyout : Window
{
    internal sealed record Actions(
        Func<(string Title, string Detail, string Down, string Up, WColor State, bool Connected, bool Busy)> Status,
        Action Toggle, Action Window, Action Dashboard, Action Wizard, Action Network, Action Quit,
        Func<bool> Clean, Action<bool> SetClean, Func<bool> Docs, Action<bool> SetDocs);

    internal static readonly WColor Back = WColor.FromRgb(0x20, 0x20, 0x20), Card = WColor.FromRgb(0x2B, 0x2B, 0x2B),
        Hover = WColor.FromRgb(0x36, 0x36, 0x36), Line = WColor.FromRgb(0x3A, 0x3A, 0x3A), Text = WColor.FromRgb(0xF3, 0xF3, 0xF3),
        Muted = WColor.FromRgb(0xA0, 0xA0, 0xA0);
    internal static readonly WColor Green = WColor.FromRgb(0x2E, 0xCC, 0x71), Yellow = WColor.FromRgb(0xF1, 0xC4, 0x0F),
        Red = WColor.FromRgb(0xE7, 0x4C, 0x3C), Gray = WColor.FromRgb(0x80, 0x80, 0x80);

    private readonly Actions actions;
    private readonly Ellipse dot = new() { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock title = Label("", 15, Text, FontWeights.SemiBold), detail = Label("", 12, Muted),
        down = Label("", 20, Text, FontWeights.SemiBold), up = Label("", 20, Text, FontWeights.SemiBold);
    private readonly Button connect;
    private readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private bool closing;

    internal TrayFlyout(Actions actions)
    {
        this.actions = actions;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        Topmost = true;
        SizeToContent = SizeToContent.Height;
        Width = 340;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");

        var root = new StackPanel { Margin = new Thickness(16) };

        // Status
        var head = new DockPanel();
        var face = new Image { Source = LogoImage(), Width = 34, Height = 34, Margin = new Thickness(0, 0, 12, 0) };
        DockPanel.SetDock(face, Dock.Left);
        head.Children.Add(face);
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(title);
        dot.Margin = new Thickness(8, 2, 0, 0);
        line.Children.Add(dot);
        names.Children.Add(line);
        names.Children.Add(detail);
        head.Children.Add(names);
        root.Children.Add(head);

        var speeds = new Grid { Margin = new Thickness(0, 14, 0, 14) };
        speeds.ColumnDefinitions.Add(new ColumnDefinition());
        speeds.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        speeds.ColumnDefinitions.Add(new ColumnDefinition());
        speeds.Children.Add(Speed(UiLang.Pick("↓  Bajada", "↓  Download"), down, Green, 0));
        speeds.Children.Add(Speed(UiLang.Pick("↑  Subida", "↑  Upload"), up, Yellow, 2));
        root.Children.Add(speeds);

        connect = Pill("", () => { actions.Toggle(); Refresh(); });
        root.Children.Add(connect);

        // Only what people change often. Photos, documents and the rest live in the window.
        root.Children.Add(Section(UiLang.Pick("Rápido", "Quick actions")));
        string mergeOff = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "sumar-desactivado");
        root.Children.Add(Switch(UiLang.Pick("Usar también el internet de la PC", "Also use my PC's internet"), UiLang.Pick("Ethernet o Wi-Fi de la PC junto con el móvil", "Use Ethernet or Wi-Fi alongside your phone"), !System.IO.File.Exists(mergeOff), on =>
        {
            try { if (on) System.IO.File.Delete(mergeOff); else System.IO.File.WriteAllText(mergeOff, ""); }
            catch (System.IO.IOException) { } catch (UnauthorizedAccessException) { }
        }));
        var open = Pill(UiLang.Pick("Abrir NexS", "Open NexS"), () => { Dismiss(); actions.Window(); });
        open.Margin = new Thickness(0, 6, 0, 0);
        root.Children.Add(open);

        // Footer
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        var quit = Link(UiLang.Pick("Salir de NexS", "Quit NexS"), actions.Quit);
        DockPanel.SetDock(quit, Dock.Right);
        footer.Children.Add(quit);
        footer.Children.Add(Label(UiLang.Pick("NexS · protección activa", "NexS · Protection active"), 11, Muted));
        root.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Line), Margin = new Thickness(0, 12, 0, 0) });
        root.Children.Add(footer);

        Content = new Border
        {
            Background = new SolidColorBrush(Back),
            BorderBrush = new SolidColorBrush(Line),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Margin = new Thickness(12), // room for the shadow
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.45 },
            Child = root,
        };

        Refresh();
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        Deactivated += (_, _) => Dismiss();
        KeyDown += (_, e) => { if (e.Key == Key.Escape) Dismiss(); };
        Closed += (_, _) => { timer.Stop(); Trim(); };
    }

    /// <summary>Opens above the tray, next to the click, and slides up into place.</summary>
    internal void ShowAt(System.Drawing.Point cursor)
    {
        var area = System.Windows.Forms.Screen.FromPoint(cursor).WorkingArea;
        Opacity = 0;
        Show();
        UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(this);
        double width = ActualWidth, height = ActualHeight;
        double right = area.Right / dpi.DpiScaleX, bottom = area.Bottom / dpi.DpiScaleY;
        Left = Math.Min(cursor.X / dpi.DpiScaleX - width / 2, right - width);
        Left = Math.Max(Left, area.Left / dpi.DpiScaleX);
        Top = bottom - height;
        Activate();
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
        BeginAnimation(TopProperty, new DoubleAnimation(Top + 12, Top, TimeSpan.FromMilliseconds(180)) { EasingFunction = ease });
    }

    private void Dismiss()
    {
        if (closing) return;
        closing = true;
        var fade = new DoubleAnimation(Opacity, 0, TimeSpan.FromMilliseconds(90));
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }

    private void Refresh()
    {
        var s = actions.Status();
        title.Text = s.Title;
        detail.Text = s.Detail;
        down.Text = s.Down;
        up.Text = s.Up;
        dot.Fill = new SolidColorBrush(s.State);
        bool pcOnly = !s.Connected && s.State == Green; // online through the PC's own internet: the phone is an extra
        ((TextBlock)connect.Content).Text = s.Busy ? UiLang.Pick("Un momento…", "Please wait…") : s.Connected ? UiLang.Pick("Desconectar", "Disconnect")
            : pcOnly ? UiLang.Pick("Conectar el móvil", "Connect your phone") : UiLang.Pick("Conectar Android", "Connect Android");
        connect.IsEnabled = !s.Busy;
        connect.Background = new SolidColorBrush(s.Connected || pcOnly ? Card : Green);
        ((TextBlock)connect.Content).Foreground = new SolidColorBrush(s.Connected || pcOnly ? Text : WColor.FromRgb(0x10, 0x10, 0x10));
    }

    // ── building blocks ──

    internal static TextBlock Label(string text, double size, WColor color, FontWeight? weight = null) =>
        new() { Text = text, FontSize = size, Foreground = new SolidColorBrush(color), FontWeight = weight ?? FontWeights.Normal, TextWrapping = TextWrapping.Wrap };

    internal static TextBlock Section(string text)
    {
        var label = Label(text.ToUpperInvariant(), 11, Muted, FontWeights.SemiBold);
        label.Margin = new Thickness(2, 18, 0, 8);
        return label;
    }

    internal static Border Speed(string caption, TextBlock value, WColor accent, int column)
    {
        var stack = new StackPanel();
        stack.Children.Add(Label(caption, 12, accent));
        stack.Children.Add(new Viewbox
        {
            Child = value,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = HorizontalAlignment.Left,
            Height = Math.Ceiling(value.FontSize * 1.4)
        });
        var card = new Border { Background = new SolidColorBrush(Card), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 10, 12, 10), Child = stack };
        Grid.SetColumn(card, column);
        return card;
    }

    /// <summary>A flat button with a hover color, built from a template so nothing looks like Win95.</summary>
    internal static Button Flat(UIElement content, Action click, WColor background, double radius, Thickness padding)
    {
        var template = new ControlTemplate(typeof(Button));
        var border = new FrameworkElementFactory(typeof(Border));
        border.Name = "b";
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(radius));
        border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        border.SetValue(Border.PaddingProperty, padding);
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetBinding(HorizontalAlignmentProperty, new System.Windows.Data.Binding("HorizontalContentAlignment") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
        presenter.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(presenter);
        template.VisualTree = border;
        var over = new Trigger { Property = IsMouseOverProperty, Value = true };
        over.Setters.Add(new Setter(OpacityProperty, 0.85));
        template.Triggers.Add(over);
        var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(OpacityProperty, 0.7));
        template.Triggers.Add(pressed);
        var button = new Button { HorizontalContentAlignment = HorizontalAlignment.Center, Template = template, Content = content, Background = new SolidColorBrush(background), Cursor = Cursors.Hand, Focusable = false };
        button.Click += (_, _) => click();
        return button;
    }

    private static Button Pill(string text, Action click) =>
        Flat(Label(text, 14, Text, FontWeights.SemiBold), click, Green, 8, new Thickness(0, 10, 0, 10));

    private Button Tile(string glyph, string text, Action click)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 18, Foreground = new SolidColorBrush(Text), HorizontalAlignment = HorizontalAlignment.Center });
        var label = Label(text, 11, Muted);
        label.HorizontalAlignment = HorizontalAlignment.Center;
        label.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(label);
        var tile = Flat(stack, () => { Dismiss(); click(); }, Card, 8, new Thickness(0, 12, 0, 10));
        tile.Margin = new Thickness(3, 0, 3, 0);
        return tile;
    }

    private Button Link(string text, Action click) => Flat(Label(text, 12, Muted), () => { Dismiss(); click(); }, WColor.FromArgb(0, 0, 0, 0), 4, new Thickness(6, 2, 6, 2));

    /// <summary>A row with a title, a hint and a Windows 11 style switch.</summary>
    internal static Border Switch(string text, string hint, bool on, Action<bool> changed)
    {
        var knob = new Ellipse { Width = 12, Height = 12, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(4, 0, 0, 0) };
        var track = new Border { Width = 40, Height = 20, CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Child = knob, VerticalAlignment = VerticalAlignment.Center };
        void Paint(bool value, bool animate)
        {
            track.Background = new SolidColorBrush(value ? Green : WColor.FromArgb(0, 0, 0, 0));
            track.BorderBrush = new SolidColorBrush(value ? Green : Muted);
            knob.Fill = new SolidColorBrush(value ? WColor.FromRgb(0x10, 0x10, 0x10) : Muted);
            var to = new Thickness(value ? 23 : 4, 0, 0, 0);
            if (animate) knob.BeginAnimation(MarginProperty, new ThicknessAnimation(to, TimeSpan.FromMilliseconds(140)) { EasingFunction = new CubicEase() });
            else knob.Margin = to;
        }
        Paint(on, false);
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Label(text, 13, Text));
        var note = Label(hint, 11, Muted); // wraps: a cut hint hides what the switch does
        note.TextTrimming = TextTrimming.None;
        note.TextWrapping = TextWrapping.Wrap;
        note.Margin = new Thickness(0, 3, 0, 0);
        note.LineHeight = 15;
        texts.Children.Add(note);
        track.Margin = new Thickness(16, 0, 0, 0);
        var row = new DockPanel();
        DockPanel.SetDock(track, Dock.Right);
        row.Children.Add(track);
        row.Children.Add(texts);
        var card = new Border { Background = new SolidColorBrush(Card), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 11, 14, 11), Margin = new Thickness(0, 0, 0, 6), Child = row, Cursor = Cursors.Hand };
        card.MouseEnter += (_, _) => card.Background = new SolidColorBrush(Hover);
        card.MouseLeave += (_, _) => card.Background = new SolidColorBrush(Card);
        card.MouseLeftButtonUp += (_, _) => { on = !on; Paint(on, true); changed(on); };
        return card;
    }

    private static ImageSource? logo;

    /// <summary>The NexS logo (the app icon), at its largest size. The face is only the tray icon.</summary>
    internal static ImageSource LogoImage()
    {
        if (logo != null) return logo;
        using var stream = typeof(TrayFlyout).Assembly.GetManifestResourceStream("NexS.ico")!;
        var decoder = new System.Windows.Media.Imaging.IconBitmapDecoder(stream, System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad);
        logo = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
        logo.Freeze();
        return logo;
    }

    /// <summary>The NexS face, like the tray icon: its color and mouth follow the link (green smile = fast).</summary>
    internal static ImageSource MascotImage(WColor body)
    {
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(new SolidColorBrush(body), null, new EllipseGeometry(new Point(17, 17), 16, 16)));
        foreach (double x in new[] { 11.0, 23.0 })
        {
            group.Children.Add(new GeometryDrawing(Brushes.White, null, new EllipseGeometry(new Point(x, 13), 4.2, 4.2)));
            group.Children.Add(new GeometryDrawing(Brushes.Black, null, new EllipseGeometry(new Point(x, 14), 2, 2)));
        }
        Geometry mouth = body == Green
            ? new PathGeometry([new PathFigure(new Point(10, 21), [new ArcSegment(new Point(24, 21), new Size(8, 6), 0, false, SweepDirection.Counterclockwise, true)], false)])
            : body == Red
            ? new PathGeometry([new PathFigure(new Point(11, 25), [new ArcSegment(new Point(23, 25), new Size(8, 6), 0, false, SweepDirection.Clockwise, true)], false)])
            : new LineGeometry(new Point(12, 23), new Point(22, 23));
        group.Children.Add(new GeometryDrawing(null, new Pen(Brushes.Black, 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, mouth));
        var image = new DrawingImage(group);
        image.Freeze();
        return image;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);

    /// <summary>After a window closes, give its memory back to Windows (a tray app should weigh little).</summary>
    internal static void Trim()
    {
        GC.Collect(2, GCCollectionMode.Forced, true, true);
        SetProcessWorkingSetSize(System.Diagnostics.Process.GetCurrentProcess().Handle, -1, -1);
    }
}
