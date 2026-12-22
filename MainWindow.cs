using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using static NexS.TrayFlyout;
using WColor = System.Windows.Media.Color;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using Brushes = System.Windows.Media.Brushes;
using FontFamily = System.Windows.Media.FontFamily;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Orientation = System.Windows.Controls.Orientation;
using TextBox = System.Windows.Controls.TextBox;
using Cursors = System.Windows.Input.Cursors;

namespace NexS;

/// <summary>
/// The NexS window (WPF): one place for everything, with a sidebar like Windows 11 Settings.
/// Inicio (link, speeds, connect), Protección (what was blocked), Ajustes, and the welcome page
/// shown the first time. The link itself lives in UsbLinkForm; this window only shows and asks.
/// </summary>
internal sealed class MainWindow : Window
{
    internal sealed record Host(
        Func<(bool Connected, bool Busy, string Title, string Detail, string Pairing, string Down, string Up, string Total, string Latency, WColor State)> Status,
        Action<string?> Toggle, Action Measure, Action CopyProxy, Action<string> Open, Action Quit,
        Func<double> LinkMs, Func<int> SocksPort, Func<bool> SystemWide, Action<bool> SetSystemWide, Func<bool> Clean, Action<bool> SetClean, Func<bool> Docs, Action<bool> SetDocs);

    internal enum Page { Inicio, Velocidad, Apps, Juegos, Datos, Vpn, Proteccion, Privacidad, VirusTotal, Puertos, Ajustes, Bienvenida }

    private readonly Host host;
    private readonly ContentControl body = new();
    private readonly Dictionary<Page, (Button Nav, Func<UIElement> Build)> pages = [];
    private readonly System.Windows.Threading.DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private Action? refresh;
    private Page current;

    internal MainWindow(Host host, Page start)
    {
        this.host = host;
        Title = "NexS";
        Width = 900;
        Height = 640;
        MinWidth = 720;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = new SolidColorBrush(Back);
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        Icon = LogoImage();
        Loaded += (_, _) => DarkTitleBar();

        var nav = new StackPanel { Width = 210, Margin = new Thickness(12, 16, 0, 16) };
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(10, 0, 0, 22) };
        brand.Children.Add(new Image { Source = LogoImage(), Width = 30, Height = 30, Margin = new Thickness(0, 0, 10, 0) });
        brand.Children.Add(new TextBlock { Text = "NexS", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Text), VerticalAlignment = VerticalAlignment.Center });
        nav.Children.Add(brand);
        AddPage(nav, Page.Inicio, "\uE80F", UiLang.Pick("Inicio", "Home"), BuildHome);
        AddPage(nav, Page.Velocidad, "\uEC4A", UiLang.Pick("Test de velocidad", "Speed test"), BuildSpeed);
        AddPage(nav, Page.Apps, "\uE9E9", UiLang.Pick("Prioridad de apps", "App priority"), BuildApps);
        AddPage(nav, Page.Juegos, "\uE7FC", UiLang.Pick("Juegos", "Games"), BuildGames);
        AddPage(nav, Page.Datos, "\uE9D2", UiLang.Pick("Datos", "Data"), BuildData);
        AddPage(nav, Page.Vpn, Brand.WireGuard, "VPN", BuildVpnPage);
        AddPage(nav, Page.Proteccion, "\uE72E", UiLang.Pick("Protección", "Protection"), BuildProtection);
        AddPage(nav, Page.Privacidad, "\uE928", UiLang.Pick("Privacidad", "Privacy"), BuildPrivacy);
        AddPage(nav, Page.VirusTotal, Brand.VirusTotal, "VirusTotal", BuildVirusTotal);
        AddPage(nav, Page.Puertos, "\uE968", UiLang.Pick("Puertos", "Ports"), BuildPorts);
        AddPage(nav, Page.Ajustes, "\uE713", UiLang.Pick("Ajustes", "Settings"), BuildSettings);
        pages[Page.Bienvenida] = (new Button(), BuildWelcome);

        var layout = new DockPanel();
        var navScroll = new ScrollViewer { Content = nav, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        DockPanel.SetDock(navScroll, Dock.Left);
        layout.Children.Add(navScroll);
        layout.Children.Add(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(24, 20, 28, 24) });
        var shell = new Grid();
        shell.Children.Add(layout);
        dialog.Visibility = Visibility.Collapsed;
        dialog.Background = new SolidColorBrush(WColor.FromArgb(0x99, 0, 0, 0));
        shell.Children.Add(dialog);
        Content = shell;
        KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape) dialog.Visibility = Visibility.Collapsed; };

        timer.Tick += (_, _) => { if (WindowState != WindowState.Minimized) refresh?.Invoke(); }; // minimized: no work at all
        timer.Start();
        Closed += (_, _) => { timer.Stop(); Dispatcher.BeginInvoke(Trim); };
        // A bug in one page must not take the link down with it: written to the log, the window stays.
        Dispatcher.UnhandledException += (_, e) => { Program.Log(e.Exception); e.Handled = true; };
        Resources.Add(typeof(System.Windows.Controls.Primitives.ScrollBar), ScrollBarStyle());
        Resources.Add(typeof(Slider), SliderStyle());
        // Drop a WireGuard .conf anywhere on the window to import it.
        AllowDrop = true;
        DragOver += (_, e) => { e.Effects = ConfFile(e) != null ? System.Windows.DragDropEffects.Copy : System.Windows.DragDropEffects.None; e.Handled = true; };
        Drop += (_, e) => { if (ConfFile(e) is { } file) { ImportVpn(file); Show(Page.Vpn); } };
        Show(start);
    }

    private readonly Grid dialog = new();

    /// <summary>
    /// «¿Seguro?» before anything that deletes, closes or changes something hard to undo. Cancel (or Esc,
    /// or a click outside) leaves everything as it was.
    /// </summary>
    private void Confirm(string title, string text, string action, Action yes, bool danger = true)
    {
        var card = new StackPanel { Width = 380 };
        card.Children.Add(Label(title, 16, Text, FontWeights.SemiBold));
        var body = Label(text, 13, Muted);
        body.TextWrapping = TextWrapping.Wrap;
        body.Margin = new Thickness(0, 8, 0, 18);
        card.Children.Add(body);
        var buttons = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(Flat(Label(UiLang.Pick("Cancelar", "Cancel"), 13, Text), () => dialog.Visibility = Visibility.Collapsed, Back, 6, new Thickness(18, 8, 18, 8)));
        var go = Flat(Label(action, 13, danger ? Text : WColor.FromRgb(0x10, 0x10, 0x10), FontWeights.SemiBold), () => { dialog.Visibility = Visibility.Collapsed; yes(); },
            danger ? WColor.FromRgb(0xC0, 0x39, 0x2B) : Green, 6, new Thickness(18, 8, 18, 8));
        go.Margin = new Thickness(8, 0, 0, 0);
        buttons.Children.Add(go);
        card.Children.Add(buttons);
        var box = new Border { Background = new SolidColorBrush(Card), CornerRadius = new CornerRadius(12), Padding = new Thickness(22, 20, 22, 18),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Child = card,
            BorderBrush = new SolidColorBrush(WColor.FromRgb(0x3A, 0x3A, 0x3A)), BorderThickness = new Thickness(1) };
        box.MouseDown += (_, e) => e.Handled = true;
        dialog.Children.Clear();
        dialog.Children.Add(box);
        dialog.MouseDown -= CloseDialog;
        dialog.MouseDown += CloseDialog;
        dialog.Visibility = Visibility.Visible;
        dialog.Opacity = 0;
        dialog.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
    }

    private void CloseDialog(object sender, System.Windows.Input.MouseButtonEventArgs e) => dialog.Visibility = Visibility.Collapsed;

    internal void Show(Page page)
    {
        current = page;
        foreach (var (key, entry) in pages)
            entry.Nav.Background = new SolidColorBrush(key == page ? Card : WColor.FromArgb(0, 0, 0, 0));
        refresh = null;
        var content = pages[page].Build();
        content.Opacity = 0;
        body.Content = content;
        content.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
        refresh?.Invoke();
    }

    private void AddPage(StackPanel nav, Page page, string glyph, string text, Func<UIElement> build)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = Brand.Icon(glyph, 16, Text);
        icon.Margin = new Thickness(0, 0, 14, 0);
        row.Children.Add(icon);
        row.Children.Add(Label(text, 14, Text));
        var button = Flat(row, () => Show(page), WColor.FromArgb(0, 0, 0, 0), 6, new Thickness(12, 9, 12, 9));
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        button.Margin = new Thickness(0, 0, 0, 4);
        nav.Children.Add(button);
        pages[page] = (button, build);
    }

    // ── Inicio ──

    private UIElement BuildHome()
    {
        var root = new StackPanel();
        root.Children.Add(Heading(UiLang.Pick("Inicio", "Home")));

        var dot = new System.Windows.Shapes.Ellipse { Width = 12, Height = 12, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var state = Label("", 22, Text, FontWeights.SemiBold);
        var detail = Label("", 13, Muted);
        detail.TextWrapping = TextWrapping.Wrap;
        var pairing = Label("", 13, Green);
        pairing.TextWrapping = TextWrapping.Wrap;
        var connect = Flat(Label("", 14, Text, FontWeights.SemiBold), () => host.Toggle(null), Green, 8, new Thickness(28, 11, 28, 11));
        connect.HorizontalAlignment = HorizontalAlignment.Left;
        connect.Margin = new Thickness(0, 16, 0, 0);
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(dot);
        line.Children.Add(state);
        var heroText = new StackPanel();
        heroText.Children.Add(line);
        heroText.Children.Add(Spaced(detail, 6));
        heroText.Children.Add(Spaced(pairing, 4));
        heroText.Children.Add(connect);
        var hero = new DockPanel();
        var face = new Image { Source = MascotImage(Gray), Width = 72, Height = 72, Margin = new Thickness(0, 0, 24, 0), VerticalAlignment = VerticalAlignment.Top };
        DockPanel.SetDock(face, Dock.Left);
        hero.Children.Add(face);
        hero.Children.Add(heroText);
        root.Children.Add(CardOf(hero, new Thickness(24)));

        TextBlock Big() => Label("—", 22, Text, FontWeights.SemiBold);
        TextBlock down = Big(), up = Big(), latency = Big(), total = Big();
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 4, Margin = new Thickness(-4, 12, -4, 0) };
        var phoneTiles = new List<UIElement>(); // latency and session only mean something with the phone linked
        foreach (var (caption, value, color) in new[] { (UiLang.Pick("↓  Bajada", "↓  Download"), down, Green), (UiLang.Pick("↑  Subida", "↑  Upload"), up, Yellow), (UiLang.Pick("Latencia", "Latency"), latency, Text), (UiLang.Pick("Esta sesión", "This session"), total, Muted) })
        {
            var tile = Speed(caption, value, color, 0);
            tile.Margin = new Thickness(4, 0, 4, 0);
            grid.Children.Add(tile);
            if (value == latency || value == total) phoneTiles.Add(tile);
        }
        root.Children.Add(grid);

        // Connection balancing in its own place, with its own switch: nothing about it mixes with the link above.
        root.Children.Add(Section(UiLang.Pick("Usar varias conexiones", "Use several connections")));
        string mergeOff = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "sumar-desactivado");
        root.Children.Add(Switch(UiLang.Pick("Usar también el internet de la PC", "Also use my PC's internet"),
            UiLang.Pick("Reparte las conexiones entre el Ethernet o la Wi-Fi de la PC y el móvil. Más velocidad, y si uno se cae sigue el otro.", "Share traffic between your PC and phone. If one connection fails, new requests use the other."),
            !File.Exists(mergeOff), on =>
            {
                try { if (on) File.Delete(mergeOff); else File.WriteAllText(mergeOff, ""); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }));
        var merged = Spaced(Label("", 12, Muted), 8); // which links carry the PC's traffic now
        merged.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(merged);

        // How to connect the phone: only while it isn't connected (nothing to learn once it works).
        var howTo = new StackPanel();
        var outer = root;
        root = howTo;
        root.Children.Add(Section(UiLang.Pick("Cómo conectar el móvil", "How to connect your phone")));
        var ways = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(-4, 0, -4, 0) };
        ways.Children.Add(Way("\uE88E", UiLang.Pick("Cable USB", "USB cable"), UiLang.Pick("Conecta el cable y listo. La latencia más baja y carga el móvil.", "Plug in for the lowest latency.")));
        ways.Children.Add(Way("\uE701", "Wi-Fi Direct", UiLang.Pick("Vincula por USB una vez. Luego elige Wi-Fi Direct en el móvil para conectar sin escribir la clave.", "Pair once via USB, then choose Wi-Fi Direct on your phone.")));
        ways.Children.Add(Way("\uE839", UiLang.Pick("Misma Wi-Fi", "Same Wi-Fi"), UiLang.Pick("PC y móvil en el mismo router. Toca esta PC en el móvil.", "Connect both devices to the same router and tap your PC on your phone.")));
        root.Children.Add(ways);

        var manualBox = new StackPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 16, 0, 0) };
        var showManual = Flat(Label(UiLang.Pick("¿No aparece tu móvil? Conectar con un código", "Phone not found? Connect with a code"), 12, Green), () => { }, WColor.FromArgb(0, 0, 0, 0), 6, new Thickness(0, 6, 0, 6));
        showManual.HorizontalAlignment = HorizontalAlignment.Left;
        showManual.Margin = new Thickness(0, 10, 0, 0);
        showManual.Click += (_, _) => { manualBox.Visibility = Visibility.Visible; showManual.Visibility = Visibility.Collapsed; };
        root.Children.Add(showManual);
        root.Children.Add(manualBox);
        root = manualBox;
        var codeBox = new TextBox
        {
            Background = new SolidColorBrush(Card), Foreground = new SolidColorBrush(Text), CaretBrush = new SolidColorBrush(Text),
            BorderBrush = new SolidColorBrush(Line), BorderThickness = new Thickness(1), Padding = new Thickness(10, 8, 10, 8), FontSize = 13,
        };
        var go = Flat(Label(UiLang.Pick("Conectar", "Connect"), 13, Text, FontWeights.SemiBold), () => host.Toggle(codeBox.Text.Trim()), Card, 6, new Thickness(18, 8, 18, 8));
        go.Margin = new Thickness(8, 0, 0, 0);
        var manual = new DockPanel();
        DockPanel.SetDock(go, Dock.Right);
        manual.Children.Add(go);
        manual.Children.Add(codeBox);
        root.Children.Add(manual);
        root.Children.Add(Spaced(Label(UiLang.Pick("En el móvil, abre NexS y copia aquí el código que muestra.", "On your phone, open NexS and type the code it shows."), 12, Muted), 6));
        root = outer;
        root.Children.Add(howTo);

        refresh = () =>
        {
            var s = host.Status();
            dot.Fill = new SolidColorBrush(s.State);
            if (face.Tag is not WColor shownColor || shownColor != s.State) { face.Source = MascotImage(s.State); face.Tag = s.State; }
            state.Text = s.Title;
            detail.Text = s.Detail;
            pairing.Text = s.Connected ? "" : s.Pairing;
            pairing.Visibility = pairing.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            var label = (TextBlock)connect.Content;
            bool pcOnly = !s.Connected && s.State == Green; // online through the PC's own internet: the phone is an extra
            label.Text = s.Busy ? UiLang.Pick("Un momento…", "Please wait…") : s.Connected ? UiLang.Pick("Desconectar", "Disconnect")
                : pcOnly ? UiLang.Pick("Conectar el móvil", "Connect your phone") : UiLang.Pick("Conectar", "Connect");
            connect.IsEnabled = !s.Busy;
            connect.Background = new SolidColorBrush(s.Connected || pcOnly ? Hover : Green);
            label.Foreground = new SolidColorBrush(s.Connected || pcOnly ? Text : WColor.FromRgb(0x10, 0x10, 0x10));
            down.Text = s.Down;
            up.Text = s.Up;
            latency.Text = s.Latency;
            total.Text = s.Total;
            foreach (var tile in phoneTiles) tile.Visibility = s.Connected ? Visibility.Visible : Visibility.Collapsed;
            grid.Columns = s.Connected ? 4 : 2;
            howTo.Visibility = s.Connected ? Visibility.Collapsed : Visibility.Visible;
            using var stats = ReadStats();
            var links = stats?.RootElement.TryGetProperty("merge", out var m) == true && m.ValueKind == JsonValueKind.Array ? m.EnumerateArray().ToList() : [];
            if (!s.Connected) links.RemoveAll(l => l.GetProperty("name").GetString() == "Móvil"); // not linked: the phone carries nothing
            merged.Text = File.Exists(mergeOff) ? UiLang.Pick("Desactivado: todo va por el móvil.", "Off. All traffic uses your phone.")
                : links.Count == 0 ? UiLang.Pick("La PC no tiene otro internet ahora mismo.", "No other internet connection on this PC.")
                : links.Count < 2 && s.Connected ? UiLang.Pick("La PC no tiene otro internet ahora mismo: todo va por el móvil.", "No other internet connection on this PC.")
                : UiLang.Pick("Ahora usa: ", "Now using: ") + string.Join(UiLang.Pick(" y ", " and "), links.Select(l => l.GetProperty("name").GetString() is "Móvil" ? UiLang.Pick("el móvil", "your phone") : l.GetProperty("name").GetString())); // speeds are in the tiles above
        };
        return root;
    }

    private static Border Way(string glyph, string title, string text)
    {
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 20, Foreground = new SolidColorBrush(Green) });
        stack.Children.Add(Spaced(Label(title, 14, Text, FontWeights.SemiBold), 10));
        var hint = Label(text, 12, Muted);
        hint.TextWrapping = TextWrapping.Wrap;
        stack.Children.Add(Spaced(hint, 4));
        var card = CardOf(stack, new Thickness(16));
        card.Margin = new Thickness(4, 0, 4, 0);
        return card;
    }

    // ── Datos y juegos ──

    /// <summary>Bytes in the unit that reads best: 820 KB, 12 MB, 1.4 GB, 2.05 TB.</summary>
    internal static string Size(long bytes) => bytes switch
    {
        < 1 << 20 => $"{Math.Max(0, bytes) / 1024.0:F0} KB",
        < 1L << 30 => $"{bytes / (double)(1 << 20):F0} MB",
        < 1L << 40 => $"{bytes / (double)(1L << 30):F2} GB",
        _ => $"{bytes / (double)(1L << 40):F2} TB",
    };

    private static JsonDocument? ReadStats()
    {
        try { return JsonDocument.Parse(File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "stats.json"))); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    // Per-app rules, read by the NexS service (it rereads the file when it changes).
    private static readonly string RulesPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "apps.json");

    private static Dictionary<string, Dictionary<string, JsonElement>> LoadRules()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(File.ReadAllText(RulesPath)) ?? new(); }
        catch (Exception error) when (error is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    private static JsonElement? RuleOf(string app, string key) =>
        LoadRules().TryGetValue(app.ToLowerInvariant(), out var rule) && rule.TryGetValue(key, out var value) ? value : null;

    private static int IntRule(string app, string key) => RuleOf(app, key) is { ValueKind: JsonValueKind.Number } v ? v.GetInt32() : 0;
    private static string TextRule(string app, string key) => RuleOf(app, key) is { ValueKind: JsonValueKind.String } v ? v.GetString() ?? "" : "";

    /// <summary>Sets one field of an app's rule; null or a default value removes it.</summary>
    private static void SetRule(string app, string key, object? value)
    {
        var all = LoadRules();
        string id = app.ToLowerInvariant();
        var rule = all.TryGetValue(id, out var found) ? found : new();
        if (value is null or "" or 0 or false) rule.Remove(key);
        else rule[key] = JsonSerializer.SerializeToElement(value);
        if (rule.Count == 0) all.Remove(id); else all[id] = rule;
        try { File.WriteAllText(RulesPath, JsonSerializer.Serialize(all)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private static readonly Dictionary<string, ImageSource?> icons = [];

    /// <summary>The app's own icon, from its .exe (cached).</summary>
    private static ImageSource? AppIcon(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (icons.TryGetValue(path, out var cached)) return cached;
        ImageSource? image = null;
        try
        {
            using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon != null)
            {
                image = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
            }
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        return icons[path] = image;
    }

    private static TextBlock Glyph(string glyph, double size, WColor color) =>
        new() { Text = glyph, FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = size, Foreground = new SolidColorBrush(color), VerticalAlignment = VerticalAlignment.Center };

    private static readonly Dictionary<string, (string Glyph, string Name)> Categories = new()
    {
        ["juego"] = ("\uE7FC", UiLang.Pick("Juego", "Game")), ["voz"] = ("\uE720", UiLang.Pick("Voz y llamadas", "Voice and calls")), ["web"] = ("\uE774", UiLang.Pick("Navegación", "Browsing")),
        ["streaming"] = ("\uE714", UiLang.Pick("Directos", "Streaming")), ["ia"] = ("\uE99A", UiLang.Pick("IA", "AI")), ["descargas"] = ("\uE896", UiLang.Pick("Descargas", "Downloads")), ["otros"] = ("\uE71D", UiLang.Pick("Otras apps", "Other apps")),
    };

    /// <summary>The app's icon in a fixed 24 px box (its own icon, or a neutral glyph).</summary>
    private static FrameworkElement IconBox(string? path)
    {
        var box = new Border { Width = 24, Height = 24, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        if (AppIcon(path) is { } image) box.Child = new Image { Source = image, Width = 22, Height = 22 };
        else
        {
            var glyph = Glyph("\uE7B8", 16, Muted);
            glyph.HorizontalAlignment = HorizontalAlignment.Center;
            box.Child = glyph;
        }
        return box;
    }

    private static ColumnDefinition Col(double width) => new() { Width = width > 0 ? new GridLength(width) : new GridLength(1, GridUnitType.Star) };

    private static T At<T>(T element, int column) where T : UIElement
    {
        Grid.SetColumn(element, column);
        return element;
    }

    /// <summary>
    /// One app, in two aligned rows:
    /// [icon] name · category ............ [Red] [Internet]  size
    ///        Prioridad − 4 +   ↑ ━━━━● 100 %   ↓ ━━━━● 100 %
    /// </summary>
    private UIElement AppRow(JsonElement app)
    {
        string name = app.GetProperty("app").GetString() ?? "";
        string cat = app.TryGetProperty("cat", out var c) ? c.GetString() ?? "otros" : "otros";
        int autoLevel = app.TryGetProperty("level", out var l) ? l.GetInt32() : 4;
        string? path = app.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        bool editable = name is not ("Otros" or "Sistema");
        var panel = new StackPanel { Margin = new Thickness(14, 10, 14, 10) };

        var top = new Grid();
        foreach (var w in new double[] { 36, 0, -1, 70 }) top.ColumnDefinitions.Add(w < 0 ? new ColumnDefinition { Width = GridLength.Auto } : Col(w));
        top.Children.Add(At(IconBox(path), 0));
        var (catGlyph, catName) = Categories.GetValueOrDefault(cat, Categories["otros"]);
        // Name on top, category under it: nothing overlaps the pills.
        var title = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), ToolTip = name };
        title.Children.Add(Label(name switch { "Otros" => UiLang.Pick("Otros", "Other"), "Sistema" => UiLang.Pick("Sistema", "System"), _ => name }, 14, Text, FontWeights.SemiBold));
        var catLine = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 0) };
        var catView = Glyph(catGlyph, 11, Muted);
        catView.Margin = new Thickness(0, 1, 5, 0);
        catLine.Children.Add(catView);
        catLine.Children.Add(Label(catName, 11, Muted));
        title.Children.Add(catLine);
        top.Children.Add(At(title, 1));
        if (editable)
        {
            var pills = new WrapPanel { MaxWidth = 235, VerticalAlignment = VerticalAlignment.Center };
            pills.Children.Add(Cycle(name, "red", [("", UiLang.Pick("Red: la mejor", "Network: Auto")), (UiLang.Pick("velocidad", "speed"), UiLang.Pick("Red: velocidad", "Network: Speed")), ("wifi", UiLang.Pick("Red: solo Wi-Fi", "Wi-Fi only")), ("datos", UiLang.Pick("Red: solo datos", "Mobile data only")), ("vpn", UiLang.Pick("Red: VPN", "Network: VPN"))],
                UiLang.Pick("La mejor: NexS elige. Velocidad: usa Wi-Fi y datos a la vez (gasta datos). Solo Wi-Fi o solo datos: esa red. VPN: por tu VPN.", "Auto: NexS chooses. Speed: Wi-Fi and data together (uses data). Wi-Fi or data only. VPN: through your VPN.")));
            pills.Children.Add(Cycle(name, "block", [("", UiLang.Pick("Internet: sí", "Internet allowed")), ("true", UiLang.Pick("Internet: bloqueado", "Internet blocked"))], UiLang.Pick("Bloquea a esta app el internet que pasa por NexS.", "Block this app's traffic through NexS.")));
            top.Children.Add(At(pills, 2));
        }
        var size = Label("", 12, Muted);
        size.HorizontalAlignment = HorizontalAlignment.Right;
        size.VerticalAlignment = VerticalAlignment.Center;
        top.Children.Add(At(size, 3));
        panel.Children.Add(top);
        long lastBytes = -1;
        appSizes[name] = bytes => { if (bytes != lastBytes) { lastBytes = bytes; size.Text = Size(bytes); } };
        if (!editable) return panel;

        var controls = new Grid { Margin = new Thickness(36, 8, 0, 0) };
        foreach (var w in new double[] { 0, 165, 165 }) controls.ColumnDefinitions.Add(Col(w));

        // Priority as three plain choices; NexS's own pick (by category) shows until you choose.
        var stepper = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var autoNote = Label("", 11, Muted);
        autoNote.VerticalAlignment = VerticalAlignment.Center;
        autoNote.Margin = new Thickness(8, 0, 0, 0);
        var choices = new List<(Button Button, int Level)>();
        void PaintLevel()
        {
            int set = IntRule(name, "level");
            int shown = set > 0 ? set : autoLevel;
            int group = shown <= 2 ? 2 : shown >= 5 ? 6 : 4;
            foreach (var (button, lvl) in choices)
            {
                bool on = lvl == group;
                button.Background = new SolidColorBrush(on ? WColor.FromRgb(0x1F, 0x4D, 0x33) : Hover);
                ((TextBlock)button.Content).Foreground = new SolidColorBrush(on ? Text : Muted);
            }
            autoNote.Text = set > 0 ? "" : UiLang.Pick("elegida por NexS", "chosen by NexS");
        }
        foreach (var (lvl, text, tip) in new[] {
            (2, UiLang.Pick("Alta", "High"), UiLang.Pick("Nunca se frena: juegos y llamadas", "Never slowed: games and calls")),
            (4, "Normal", UiLang.Pick("Como el resto", "Like everything else")),
            (6, UiLang.Pick("Baja", "Low"), UiLang.Pick("Cede el paso mientras juegas o hablas: descargas y copias", "Waits while you play or talk: downloads and backups")) })
        {
            var b = Flat(Label(text, 12, Muted), () => { SetRule(name, "level", lvl == (autoLevel <= 2 ? 2 : autoLevel >= 5 ? 6 : 4) ? 0 : lvl); PaintLevel(); }, Hover, 6, new Thickness(10, 3, 10, 3));
            b.Margin = new Thickness(0, 0, 4, 0);
            b.ToolTip = tip;
            System.Windows.Automation.AutomationProperties.SetName(b, UiLang.Pick("Prioridad ", "Priority ") + text);
            choices.Add((b, lvl));
            stepper.Children.Add(b);
        }
        stepper.Children.Add(autoNote);
        PaintLevel();
        controls.Children.Add(At(stepper, 0));

        // Speed limits stay out of the way until someone wants them (or one is already set).
        bool limited = IntRule(name, "up") > 0 || IntRule(name, "down") > 0;
        var limitsLink = Flat(Label(UiLang.Pick("Limitar velocidad", "Limit speed"), 12, Green), () => { }, WColor.FromArgb(0, 0, 0, 0), 6, new Thickness(6, 3, 6, 3));
        limitsLink.HorizontalAlignment = HorizontalAlignment.Right;
        limitsLink.Visibility = limited ? Visibility.Collapsed : Visibility.Visible;
        controls.Children.Add(At(limitsLink, 2));
        int column = 1;
        foreach (var (key, glyph, tip) in new[] { ("up", "\uE898", UiLang.Pick("Límite de subida", "Upload limit")), ("down", "\uE896", UiLang.Pick("Límite de bajada", "Download limit")) })
        {
            var box = new DockPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
            var icon = Glyph(glyph, 12, Muted);
            icon.Margin = new Thickness(0, 0, 6, 0);
            DockPanel.SetDock(icon, Dock.Left);
            box.Children.Add(icon);
            var pct = Label("", 12, Text);
            pct.Width = 40;
            pct.TextAlignment = TextAlignment.Right;
            pct.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(pct, Dock.Right);
            box.Children.Add(pct);
            int saved = IntRule(name, key);
            var slider = new Slider { Minimum = 5, Maximum = 100, Value = saved > 0 ? saved : 100, VerticalAlignment = VerticalAlignment.Center, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true, TickFrequency = 5, ToolTip = tip };
            System.Windows.Automation.AutomationProperties.SetName(slider, tip);
            void PaintPct() => pct.Text = slider.Value >= 100 ? "100 %" : $"{slider.Value:F0} %";
            slider.ValueChanged += (_, _) => PaintPct();
            void Save() => SetRule(name, key, slider.Value >= 100 ? 0 : (int)slider.Value);
            slider.LostMouseCapture += (_, _) => Save();
            slider.KeyUp += (_, _) => Save();
            PaintPct();
            box.Children.Add(slider);
            controls.Children.Add(At(box, column++));
        }
        foreach (UIElement child in controls.Children)
            if (Grid.GetColumn(child) > 0 && child != limitsLink) child.Visibility = limited ? Visibility.Visible : Visibility.Collapsed;
        limitsLink.Click += (_, _) =>
        {
            foreach (UIElement child in controls.Children) child.Visibility = child == limitsLink ? Visibility.Collapsed : Visibility.Visible;
        };
        panel.Children.Add(controls);
        return panel;
    }

    private readonly Dictionary<string, Action<long>> appSizes = [];

    /// <summary>
    /// A small pill that opens a menu with every choice: one click to see them, one to pick (no cycling).
    /// Keyboard: Enter/Space opens it, arrows move, Enter picks, Esc closes.
    /// </summary>
    private static Button Cycle(string app, string key, (string Value, string Text)[] choices, string tip)
    {
        var text = Label("", 12, Text);
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(text);
        var chevron = Glyph("\uE70D", 8, Muted);
        chevron.Margin = new Thickness(6, 2, 0, 0);
        content.Children.Add(chevron);
        Button pill = null!;
        string Current() => key == "block" ? (RuleOf(app, key)?.ValueKind == JsonValueKind.True ? "true" : "") : TextRule(app, key);
        void Paint()
        {
            string current = Current();
            var choice = Array.Find(choices, c => c.Value == current);
            text.Text = choice.Text ?? choices[0].Text;
            bool set = current.Length > 0;
            pill.Background = new SolidColorBrush(key == "block" && set ? Red : set ? WColor.FromRgb(0x1F, 0x4D, 0x33) : Hover);
            System.Windows.Automation.AutomationProperties.SetName(pill, (UiLang.English ? $"{tip} Now: {text.Text}" : $"{tip} Ahora: {text.Text}"));
        }
        var list = new StackPanel { Margin = new Thickness(4) };
        var popup = new System.Windows.Controls.Primitives.Popup
        {
            StaysOpen = false, AllowsTransparency = true, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom, VerticalOffset = 4,
            Child = new Border { Background = new SolidColorBrush(WColor.FromRgb(0x2B, 0x2B, 0x2B)), BorderBrush = new SolidColorBrush(Line), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), Child = list, MinWidth = 180 },
        };
        pill = Flat(content, () =>
        {
            list.Children.Clear();
            string current = Current();
            foreach (var (value, label) in choices)
            {
                bool selected = value == current;
                var row = new StackPanel { Orientation = Orientation.Horizontal };
                var check = Glyph(selected ? "\uE73E" : "", 12, Green);
                check.Width = 22;
                row.Children.Add(check);
                row.Children.Add(Label(label, 13, Text));
                string pick = value;
                var item = Flat(row, () =>
                {
                    popup.IsOpen = false;
                    SetRule(app, key, key == "block" ? pick == "true" : pick);
                    Paint();
                    pill.Focus();
                }, WColor.FromArgb(0, 0, 0, 0), 6, new Thickness(8, 7, 16, 7));
                item.HorizontalContentAlignment = HorizontalAlignment.Left;
                System.Windows.Automation.AutomationProperties.SetName(item, label + (selected ? UiLang.Pick(", elegida", ", selected") : ""));
                list.Children.Add(item);
            }
            popup.PlacementTarget = pill;
            popup.IsOpen = true;
            ((Button)list.Children[Math.Max(0, Array.FindIndex(choices, c => c.Value == current))]).Focus();
        }, Hover, 12, new Thickness(10, 3, 10, 3));
        list.KeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) { popup.IsOpen = false; pill.Focus(); e.Handled = true; }
            else if (e.Key is System.Windows.Input.Key.Down or System.Windows.Input.Key.Up)
            {
                ((UIElement)System.Windows.Input.Keyboard.FocusedElement).MoveFocus(new System.Windows.Input.TraversalRequest(
                    e.Key == System.Windows.Input.Key.Down ? System.Windows.Input.FocusNavigationDirection.Next : System.Windows.Input.FocusNavigationDirection.Previous));
                e.Handled = true;
            }
        };
        pill.Margin = new Thickness(0, 0, 6, 4);
        pill.ToolTip = tip;
        Paint();
        return pill;
    }

    private static UIElement Guide(params (string Title, string Text)[] items)
    {
        var guide = new StackPanel();
        foreach (var (title, text) in items)
        {
            var item = Label("", 12, Muted);
            item.TextWrapping = TextWrapping.Wrap;
            item.Margin = new Thickness(0, 3, 0, 3);
            item.Inlines.Add(new System.Windows.Documents.Run(title + "  ") { Foreground = new SolidColorBrush(Text), FontWeight = FontWeights.SemiBold });
            item.Inlines.Add(new System.Windows.Documents.Run(text));
            guide.Children.Add(item);
        }
        return guide;
    }

    /// <summary>A "¿Cómo funciona?" link that shows or hides a short guide.</summary>
    private static TextBlock Empty(string text)
    {
        var label = Label(text, 13, Muted);
        label.Margin = new Thickness(14, 12, 14, 12);
        return label;
    }

    private static UIElement HelpToggle(UIElement guide)
    {
        var holder = new StackPanel();
        var card = CardOf(guide, new Thickness(16, 10, 16, 10));
        card.Margin = new Thickness(0, 0, 0, 14);
        card.Visibility = Visibility.Collapsed;
        var link = Flat(Label(UiLang.Pick("¿Cómo funciona?", "How it works?"), 12, Green), () => card.Visibility = card.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible,
            WColor.FromArgb(0, 0, 0, 0), 4, new Thickness(0, 2, 0, 8));
        link.HorizontalAlignment = HorizontalAlignment.Left;
        holder.Children.Add(link);
        holder.Children.Add(card);
        return holder;
    }

    // ── Datos ──

    private UIElement BuildData()
    {
        var root = new StackPanel();
        root.Children.Add(Heading(UiLang.Pick("Datos", "Data")));
        var month = Label("—", 28, Text, FontWeights.SemiBold);
        var of = Label("", 13, Muted);
        var bar = new System.Windows.Controls.ProgressBar { Height = 6, Maximum = 1, Margin = new Thickness(0, 10, 0, 0), Foreground = new SolidColorBrush(Green), Background = new SolidColorBrush(Hover), BorderThickness = new Thickness(0) };
        var monthStack = new StackPanel();
        monthStack.Children.Add(Label(UiLang.Pick("Datos del móvil usados este mes", "Mobile data used this month"), 12, Muted));
        monthStack.Children.Add(month);
        monthStack.Children.Add(of);
        monthStack.Children.Add(bar);
        root.Children.Add(CardOf(monthStack, new Thickness(20, 16, 20, 18)));

        root.Children.Add(Section(UiLang.Pick("Límite al mes", "Monthly limit")));
        var chips = new WrapPanel();
        void PaintChips()
        {
            foreach (Button chip in chips.Children)
            {
                bool on = (int)chip.Tag == Prefs.DataLimitGb;
                chip.Background = new SolidColorBrush(on ? Green : Card);
                ((TextBlock)chip.Content).Foreground = new SolidColorBrush(on ? WColor.FromRgb(0x10, 0x10, 0x10) : Text);
            }
        }
        foreach (int gb in new[] { 0, 5, 10, 20, 50, 100 })
        {
            var chip = Flat(Label(gb == 0 ? UiLang.Pick("Sin límite", "Unlimited") : $"{gb} GB", 13, Text), () => { Prefs.DataLimitGb = gb; PaintChips(); }, Card, 16, new Thickness(16, 7, 16, 7));
            chip.Tag = gb;
            chip.Margin = new Thickness(0, 0, 8, 8);
            chips.Children.Add(chip);
        }
        PaintChips();
        root.Children.Add(chips);
        root.Children.Add(Switch(UiLang.Pick("Desconectar al llegar al límite", "Disconnect at the limit"), UiLang.Pick("Si no, solo te avisa al 80 % y al 100 %", "Otherwise, get alerts at 80% and 100 %"), Prefs.CutAtLimit, on => Prefs.CutAtLimit = on));

        root.Children.Add(Section(UiLang.Pick("Qué apps gastan más", "Top data users")));
        var apps = new StackPanel();
        root.Children.Add(CardOf(apps, new Thickness(6)));
        string shown = "";
        refresh = () =>
        {
            using var doc = ReadStats();
            if (doc == null) return;
            var stats = doc.RootElement;
            long used = stats.TryGetProperty("month", out var m) ? m.GetInt64() : 0;
            month.Text = Size(used);
            int limit = Prefs.DataLimitGb;
            double share = limit == 0 ? 0 : used / (limit * (double)(1L << 30));
            of.Text = limit == 0 ? UiLang.Pick("Sin límite", "Unlimited") : $"de {limit} GB · {Math.Min(999, share * 100):F0} %";
            bar.Value = Math.Min(1, share);
            bar.Visibility = limit == 0 ? Visibility.Collapsed : Visibility.Visible;
            bar.Foreground = new SolidColorBrush(share >= 1 ? Red : share >= 0.8 ? Yellow : Green);
            if (!stats.TryGetProperty("apps", out var top) || top.ValueKind != JsonValueKind.Array || top.GetRawText() == shown) return;
            shown = top.GetRawText();
            apps.Children.Clear();
            long most = 1;
            foreach (var app in top.EnumerateArray()) most = Math.Max(most, app.GetProperty("bytes").GetInt64());
            foreach (var app in top.EnumerateArray())
            {
                long bytes = app.GetProperty("bytes").GetInt64();
                var row = new Grid { Margin = new Thickness(12, 7, 12, 7) };
                foreach (var w in new double[] { 36, 0, 80 }) row.ColumnDefinitions.Add(Col(w));
                row.Children.Add(At(IconBox(app.TryGetProperty("path", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null), 0));
                var name = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                name.Children.Add(Label(app.GetProperty("app").GetString() ?? "", 13, Text));
                name.Children.Add(new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(Green), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 5, 0, 0), Width = Math.Max(4, 380.0 * bytes / most) });
                row.Children.Add(At(name, 1));
                var amount = Label(Size(bytes), 13, Muted);
                amount.HorizontalAlignment = HorizontalAlignment.Right;
                amount.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(At(amount, 2));
                apps.Children.Add(row);
            }
            if (top.GetArrayLength() == 0) apps.Children.Add(Empty(UiLang.Pick("Todavía no hay datos este mes.", "No usage yet this month.")));
        };
        return root;
    }

    // ── Juegos ──

    private UIElement BuildGames()
    {
        var root = new StackPanel();
        root.Children.Add(Heading(UiLang.Pick("Juegos", "Games")));
        root.Children.Add(HelpToggle(Guide(
            (UiLang.Pick("Ping estimado", "Estimated ping"), UiLang.Pick("Suma el enlace USB o Wi-Fi y una prueba desde Android al servidor. El juego puede mostrar otra cifra.", "Includes the USB or Wi-Fi link and a test from your phone to the server.")),
            (UiLang.Pick("Variación", "Jitter"), UiLang.Pick("Promedio de los cambios entre respuestas consecutivas del móvil. Las barras muestran hasta 30 pruebas, aproximadamente un minuto.", "Average difference between consecutive ping measurements.")),
            (UiLang.Pick("Sin respuesta", "No response"), UiLang.Pick("Una marca gris indica una prueba sin respuesta. Algunos servidores no aceptan estas pruebas. No mide los paquetes perdidos de la partida.", "Gray marks indicate missing replies. Some servers ignore probes. This does not measure in-game packet loss.")))));
        var games = new StackPanel();
        root.Children.Add(CardOf(games, new Thickness(6)));
        refresh = () =>
        {
            using var doc = ReadStats();
            if (doc == null) return;
            games.Children.Clear();
            double link = host.LinkMs();
            if (doc.RootElement.TryGetProperty("games", out var list) && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
            {
                foreach (var game in list.EnumerateArray())
                {
                    int ms = game.GetProperty("ms").GetInt32();
                    double total = ms + link;
                    var row = new Grid { Margin = new Thickness(12, 9, 12, 9) };
                    foreach (var w in new double[] { 36, 0, 110 }) row.ColumnDefinitions.Add(Col(w));
                    var icon = Glyph("\uE7FC", 18, Green);
                    icon.HorizontalAlignment = HorizontalAlignment.Left;
                    row.Children.Add(At(icon, 0));
                    var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                    names.Children.Add(Label(game.GetProperty("app").GetString() ?? "", 14, Text, FontWeights.SemiBold));
                    bool vpn = game.TryGetProperty("vpn", out var via) && via.GetBoolean();
                    var samples = game.TryGetProperty("history", out var history) && history.ValueKind == JsonValueKind.Array
                        ? history.EnumerateArray().Select(x => x.GetInt32()).ToArray() : Array.Empty<int>();
                    var info = Label(vpn ? UiLang.Pick("WireGuard · Sin sondeo fuera de la VPN", "WireGuard · VPN only") :
                        (UiLang.English ? $"Server {game.GetProperty("server").GetString()} · " : $"Servidor {game.GetProperty("server").GetString()} · ") + (ms > 0 ? (UiLang.English ? $"phone {ms} ms + link {TrafficUnits.Latency(link)}" : $"móvil {ms} ms + enlace {TrafficUnits.Latency(link)}") :
                        samples.Length == 0 ? UiLang.Pick("midiendo…", "measuring…") : UiLang.Pick("sin respuesta", "no response")), 11, Muted);
                    info.TextWrapping = TextWrapping.Wrap;
                    names.Children.Add(info);
                    if (samples.Length > 0)
                    {
                        int misses = samples.Count(x => x == 0);
                        int peak = samples.Max();
                        string jitter = samples.Zip(samples.Skip(1)).Any(pair => pair.First > 0 && pair.Second > 0)
                            ? $"{game.GetProperty("jitter").GetInt32()} ms" : "—";
                        var summary = Label((UiLang.English ? $"Jitter {jitter}    Peak {(peak > 0 ? TrafficUnits.Latency(peak) : "—")}    No response {misses}/{samples.Length}" : $"Variación {jitter}    Pico {(peak > 0 ? TrafficUnits.Latency(peak) : "—")}    Sin respuesta {misses}/{samples.Length}"), 11, Muted);
                        summary.TextWrapping = TextWrapping.Wrap;
                        names.Children.Add(summary);
                        var chart = new System.Windows.Controls.Primitives.UniformGrid { Columns = 30, Rows = 1, Height = 34, Margin = new Thickness(0,6,0,0) };
                        foreach (int sample in samples)
                        {
                            var color = sample == 0 ? Muted : sample < 60 ? Green : sample < 120 ? Yellow : Red;
                            chart.Children.Add(new Border {
                                VerticalAlignment = VerticalAlignment.Bottom, Height = sample == 0 ? 2 : Math.Max(4, 34.0 * sample / Math.Max(120,peak)),
                                Margin = new Thickness(0,0,2,0), CornerRadius = new CornerRadius(2),
                                Background = new SolidColorBrush(color), ToolTip = sample == 0 ? UiLang.Pick("Sin respuesta", "No response") : (UiLang.English ? $"Phone · {sample} ms" : $"Móvil · {sample} ms")
                            });
                        }
                        names.Children.Add(chart);
                    }
                    row.Children.Add(At(names, 1));
                    var value = Label(ms == 0 ? "—" : $"≈ {TrafficUnits.Latency(total)}", 17, ms == 0 ? Muted : total < 60 ? Green : total < 120 ? Yellow : Red, FontWeights.SemiBold);
                    value.HorizontalAlignment = HorizontalAlignment.Right;
                    value.VerticalAlignment = VerticalAlignment.Center;
                    row.Children.Add(At(value, 2));
                    games.Children.Add(row);
                }
            }
            else games.Children.Add(Empty(UiLang.Pick("Abre un juego en línea: aquí verás tu ping y si va bien.", "Start an online game to see your ping here.")));
        };
        return root;
    }

    // ── Apps (prioridad) ──

    private UIElement BuildApps()
    {
        var root = new StackPanel();
        root.Children.Add(Heading(UiLang.Pick("Prioridad de apps", "App priority")));
        root.Children.Add(HelpToggle(Guide(
            (UiLang.Pick("Prioridad", "Priority"), UiLang.Pick("Alta: nunca se frena (juegos, llamadas). Normal: como el resto. Baja: cede el paso mientras juegas o hablas.", "High: never slowed (games, calls). Normal. Low: waits while you play or talk.")),
            (UiLang.Pick("Limitar velocidad", "Limit speed"), UiLang.Pick("Velocidad máxima de subida y bajada de la app. 100 % = sin límite.", "Set upload and download limits for each app.")),
            (UiLang.Pick("Red", "Network"), UiLang.Pick("La mejor, solo Wi-Fi, solo datos o VPN. Toca para cambiar.", "Choose Auto, Wi-Fi only, mobile data only or VPN.")),
            ("Internet", UiLang.Pick("Bloqueado: la app no tiene internet mientras NexS está conectado.", "Blocked apps cannot access the internet through NexS.")),
            (UiLang.Pick("Al momento", "When changes apply"), UiLang.Pick("La prioridad cambia en conexiones abiertas. La red seleccionada se aplica a las conexiones nuevas.", "Priority applies immediately. Network changes apply to new connections.")))));
        var apps = new StackPanel();
        root.Children.Add(CardOf(apps, new Thickness(0, 4, 0, 4)));
        string shownApps = "";
        refresh = () =>
        {
            using var doc = ReadStats();
            if (doc == null || !doc.RootElement.TryGetProperty("apps", out var top) || top.ValueKind != JsonValueKind.Array) return;
            // Rebuild only when the list of apps changes; sizes update in place (sliders keep working).
            string names = string.Join("|", top.EnumerateArray().Select(x => x.GetProperty("app").GetString()));
            if (names != shownApps)
            {
                shownApps = names;
                apps.Children.Clear();
                appSizes.Clear();
                foreach (var app in top.EnumerateArray())
                {
                    if (apps.Children.Count > 0) apps.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Line), Margin = new Thickness(14, 0, 14, 0) });
                    apps.Children.Add(AppRow(app));
                }
                if (top.GetArrayLength() == 0) apps.Children.Add(Empty(UiLang.Pick("Todavía no hay apps usando internet por NexS.", "No apps are using NexS yet.")));
            }
            foreach (var app in top.EnumerateArray())
                if (appSizes.TryGetValue(app.GetProperty("app").GetString() ?? "", out var set)) set(app.GetProperty("bytes").GetInt64());
        };
        return root;
    }

    // ── Protección ──

    private UIElement BuildProtection()
    {
        var root = new StackPanel();
        root.Children.Add(Heading(UiLang.Pick("Protección", "Protection")));
        var intro = Label(UiLang.Pick("Funciona siempre, con el móvil conectado o no: bloquea anuncios, webs falsas que roban contraseñas, robos de cuentas de Discord y documentos peligrosos.", "Always on, with or without your phone: blocks ads, fake sites that steal passwords, Discord account theft and dangerous documents."), 13, Muted);
        intro.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(intro);
        TextBlock Big(WColor color) => Label("—", 28, color, FontWeights.SemiBold);
        TextBlock ads = Big(Green), threats = Big(Red), instant = Big(Text);
        var grid = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(-4, 16, -4, 0) };
        foreach (var (caption, value) in new[] { (UiLang.Pick("Anuncios y rastreadores", "Ads and trackers"), ads), (UiLang.Pick("Webs falsas, estafas y robos", "Fake sites, scams and theft"), threats), (UiLang.Pick("Webs abiertas más rápido", "Sites opened faster"), instant) })
        {
            var stack = new StackPanel();
            stack.Children.Add(value);
            var hint = Label(caption, 12, Muted);
            hint.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(hint);
            var card = CardOf(stack, new Thickness(18, 14, 18, 14));
            card.Margin = new Thickness(4, 0, 4, 0);
            grid.Children.Add(card);
        }
        root.Children.Add(grid);
        // Check a link before opening it: shorteners, links from mails or chats.
        root.Children.Add(Section(UiLang.Pick("Revisar un enlace", "Check a link")));
        var checkCard = new StackPanel();
        var linkRow = new DockPanel();
        var linkBox = new TextBox { Background = new SolidColorBrush(Back), Foreground = new SolidColorBrush(Text), BorderBrush = new SolidColorBrush(Line), Padding = new Thickness(8, 6, 8, 6), CaretBrush = new SolidColorBrush(Text), VerticalContentAlignment = VerticalAlignment.Center };
        System.Windows.Automation.AutomationProperties.SetName(linkBox, UiLang.Pick("Enlace a revisar", "Link to check"));
        var linkResult = new StackPanel();
        async void CheckLink()
        {
            if (linkBox.Text.Trim().Length == 0) return;
            linkResult.Children.Clear();
            linkResult.Children.Add(Spaced(Label(UiLang.Pick("Revisando sin abrirlo…", "Checking without opening…"), 12, Muted), 10));
            LinkCheck.Result result;
            try { result = await LinkCheck.RunAsync(linkBox.Text); }
            catch (Exception error) when (error is System.Net.Http.HttpRequestException or TaskCanceledException or UriFormatException or IOException)
            {
                linkResult.Children.Clear();
                linkResult.Children.Add(Spaced(Label(UiLang.Pick("No se pudo abrir: la web no existe o no responde.", "Site unreachable or unavailable."), 12, Yellow), 10));
                return;
            }
            linkResult.Children.Clear();
            bool bad = result.Findings.Any(f => f.Bad);
            var verdict = Label(bad ? UiLang.Pick("Cuidado con este enlace", "Watch out for this link") : UiLang.Pick("Parece seguro", "No obvious threats"), 14, bad ? Red : Green, FontWeights.SemiBold);
            linkResult.Children.Add(Spaced(verdict, 12));
            if (result.Chain.Count > 0)
            {
                var final = Label(UiLang.Pick("Destino real: ", "Destination: ") + result.Chain[^1], 12, Text);
                final.TextWrapping = TextWrapping.Wrap;
                linkResult.Children.Add(Spaced(final, 4));
            }
            foreach (var (isBad, text) in result.Findings)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
                line.Children.Add(Glyph(isBad ? "\uE7BA" : "\uE73E", 12, isBad ? Red : Green));
                var t = Label(text, 12, Muted);
                t.TextWrapping = TextWrapping.Wrap;
                t.Margin = new Thickness(8, 0, 0, 0);
                t.MaxWidth = 560;
                line.Children.Add(t);
                linkResult.Children.Add(line);
            }
        }
        var checkButton = Flat(Label(UiLang.Pick("Revisar", "Check"), 13, WColor.FromRgb(0x10, 0x10, 0x10), FontWeights.SemiBold), CheckLink, Green, 6, new Thickness(16, 7, 16, 7));
        checkButton.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(checkButton, Dock.Right);
        linkRow.Children.Add(checkButton);
        linkRow.Children.Add(linkBox);
        linkBox.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) CheckLink(); };
        checkCard.Children.Add(linkRow);
        var linkHint = Label(UiLang.Pick("Pega un enlace acortado o de un correo: NexS sigue sus saltos y lee la página sin ejecutar nada.", "Paste a link to check where it leads."), 11, Muted);
        linkHint.TextWrapping = TextWrapping.Wrap;
        checkCard.Children.Add(Spaced(linkHint, 6));
        checkCard.Children.Add(linkResult);
        root.Children.Add(CardOf(checkCard, new Thickness(16, 12, 16, 12)));

        // Network security: what protects the Wi-Fi, what it can do, spoofing, public/private, exposed apps.
        // Which DNS NexS is using right now, and how fast each one answers (measured every minute).
        root.Children.Add(Section(UiLang.Pick("Quién busca las webs (DNS)", "Who looks up websites (DNS)")));
        var dnsCard = new StackPanel();
        using (var stats = ReadStats())
        {
            var names = new Dictionary<string, string> { ["1.1.1.1"] = "Cloudflare", ["1.0.0.1"] = "Cloudflare (2)", ["8.8.8.8"] = "Google", ["8.8.4.4"] = "Google (2)", ["9.9.9.9"] = "Quad9" };
            int i = 0;
            if (stats?.RootElement.TryGetProperty("dns", out var dnsList) == true && dnsList.ValueKind == JsonValueKind.Array)
                foreach (var r in dnsList.EnumerateArray())
                {
                    string ip = r.GetProperty("server").GetString() ?? "";
                    long ms = r.GetProperty("ms").GetInt64();
                    var row = new Grid { Margin = new Thickness(0, i == 0 ? 0 : 6, 0, 0) };
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var who = new StackPanel();
                    who.Children.Add(Label(i == 0 ? (UiLang.English ? $"{names.GetValueOrDefault(ip, ip)} · preferred" : $"{names.GetValueOrDefault(ip, ip)} · preferido") : names.GetValueOrDefault(ip, ip), 13, i == 0 ? Green : Text));
                    who.Children.Add(Label(ip, 11, Muted));
                    row.Children.Add(At(who, 0));
                    row.Children.Add(At(Label(ms == 0 ? UiLang.Pick("midiendo…", "measuring…") : $"{ms} ms", 13, i == 0 ? Green : Muted), 1));
                    dnsCard.Children.Add(row);
                    i++;
                }
            if (i == 0) dnsCard.Children.Add(Label(UiLang.Pick("NexS aún está midiendo cuál responde más rápido.", "NexS is still measuring which one answers fastest."), 12, Muted));
            else dnsCard.Children.Add(Spaced(Label(UiLang.Pick("NexS usa el que responde más rápido para cada web. Si uno falla, usa otro.", "NexS uses the fastest one for each site, and another if one fails."), 11, Muted), 10));
            if (stats?.RootElement.TryGetProperty("dnsShared", out var shared) == true &&
                stats.RootElement.TryGetProperty("dnsFallback", out var fallback))
                dnsCard.Children.Add(Spaced(Label((UiLang.English ? $"{shared.GetInt64():N0} Grouped queries · {fallback.GetInt64():N0} backup replies" : $"{shared.GetInt64():N0} consultas agrupadas · {fallback.GetInt64():N0} respuestas de respaldo"), 11, Muted), 4));
            if (stats?.RootElement.TryGetProperty("cdnLocal", out var local) == true && local.GetInt64() > 0)
                dnsCard.Children.Add(Spaced(Label((UiLang.English ? $"{local.GetInt64():N0} web library requests served locally." : $"{local.GetInt64():N0} solicitudes de librerías web respondidas desde tu PC."), 11, Muted), 4));
        }
        root.Children.Add(CardOf(dnsCard, new Thickness(16, 12, 16, 12)));

        root.Children.Add(Section(UiLang.Pick("Seguridad de tu red", "Network security")));
        var netCard = new StackPanel();
        var netResults = new StackPanel();
        async void ScanNet()
        {
            netResults.Children.Clear();
            netResults.Children.Add(Spaced(Label(UiLang.Pick("Revisando la red…", "Checking network…"), 12, Muted), 8));
            var checks = await Task.Run(NetScan.Run);
            netResults.Children.Clear();
            foreach (var c in checks)
            {
                var line = new Grid { Margin = new Thickness(0, 10, 0, 0) };
                line.ColumnDefinitions.Add(Col(28));
                line.ColumnDefinitions.Add(new ColumnDefinition());
                var mark = Glyph(c.Ok ? "\uE73E" : "\uE7BA", 14, c.Ok ? Green : Yellow);
                mark.VerticalAlignment = VerticalAlignment.Top;
                mark.Margin = new Thickness(0, 2, 0, 0);
                line.Children.Add(At(mark, 0));
                var texts = new StackPanel();
                texts.Children.Add(Label(c.Title, 13, Text));
                var d = Label(c.Detail, 11, Muted);
                d.TextWrapping = TextWrapping.Wrap;
                texts.Children.Add(d);
                line.Children.Add(At(texts, 1));
                netResults.Children.Add(line);
            }
        }
        var netHead = new DockPanel();
        var scan = Flat(Label(UiLang.Pick("Analizar", "Scan"), 13, WColor.FromRgb(0x10, 0x10, 0x10), FontWeights.SemiBold), ScanNet, Green, 6, new Thickness(16, 7, 16, 7));
        DockPanel.SetDock(scan, Dock.Right);
        netHead.Children.Add(scan);
        var netHint = Label(UiLang.Pick("Cifrado del Wi-Fi, qué tecnología tiene, si alguien se hace pasar por tu router y qué ve la red de tu PC.", "Check Wi-Fi security and devices on your network."), 12, Muted);
        netHint.TextWrapping = TextWrapping.Wrap;
        netHint.VerticalAlignment = VerticalAlignment.Center;
        netHint.Margin = new Thickness(0, 0, 12, 0);
        netHead.Children.Add(netHint);
        netCard.Children.Add(netHead);
        netCard.Children.Add(netResults);
        root.Children.Add(CardOf(netCard, new Thickness(16, 12, 16, 12)));

        var vtHead = new DockPanel();
        var all = Flat(Label(UiLang.Pick("Ver todo", "View all"), 12, Green), () => Show(Page.VirusTotal), WColor.FromArgb(0, 0, 0, 0), 4, new Thickness(4, 2, 4, 2));
        all.Margin = new Thickness(0, 18, 0, 8);
        DockPanel.SetDock(all, Dock.Right);
        vtHead.Children.Add(all);
        vtHead.Children.Add(Section(UiLang.Pick("Revisado por VirusTotal", "Checked by VirusTotal")));
        root.Children.Add(vtHead);
        var vtList = new StackPanel();
        List<VirusTotal.Entry> checkedItems;
        lock (VirusTotal.History) checkedItems = [.. VirusTotal.History.Where(e => e.Engines > 0)];
        foreach (var entry in Enumerable.Reverse(checkedItems).Take(5)) vtList.Children.Add(VtRow(entry, undo: false));
        if (checkedItems.Count == 0) vtList.Children.Add(Empty(VirusTotal.Key == null ? UiLang.Pick("Añade tu clave en VirusTotal para una segunda opinión.", "Add your VirusTotal API key for a second opinion.") : UiLang.Pick("Nada sospechoso que consultar todavía.", "Nothing suspicious to check yet.")));
        root.Children.Add(CardOf(vtList, new Thickness(6)));
        root.Children.Add(Section(UiLang.Pick("Últimos bloqueos", "Recently blocked")));
        var list = new StackPanel();
        root.Children.Add(CardOf(list, new Thickness(6)));
        int shown = -1;
        refresh = () =>
        {
            try
            {
                string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "stats.json");
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                var stats = doc.RootElement;
                long queries = stats.GetProperty("queries").GetInt64(), hits = stats.GetProperty("instant").GetInt64();
                ads.Text = stats.GetProperty("ads").GetInt64().ToString("N0");
                threats.Text = (stats.GetProperty("phishing").GetInt64() + (stats.TryGetProperty("webhooks", out var hooks) ? hooks.GetInt64() : 0)).ToString("N0");
                instant.Text = queries == 0 ? "—" : $"{hits * 100 / queries}%";
                var items = stats.GetProperty("recent");
                if (items.GetArrayLength() == shown) return;
                shown = items.GetArrayLength();
                list.Children.Clear();
                for (int i = shown - 1; i >= 0 && i >= shown - 30; i--)
                {
                    var item = items[i];
                    string reason = item.GetProperty("reason").GetString() ?? "";
                    bool ad = reason.StartsWith("anuncios");
                    if (UiLang.English && reason == "phishing o estafa") reason = "Phishing or scam";
                    var row = new Grid { Margin = new Thickness(12, 7, 12, 7) };
                    foreach (var w in new[] { 34.0, -1, 0 }) row.ColumnDefinitions.Add(w < 0 ? new ColumnDefinition() : w == 0 ? new ColumnDefinition { Width = GridLength.Auto } : Col(w));
                    var icon = Glyph(ad ? "\uE8F8" : "\uE7BA", 15, ad ? Muted : Red); // eye-off / warning
                    icon.VerticalAlignment = VerticalAlignment.Center;
                    row.Children.Add(At(icon, 0));
                    var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
                    string site = item.GetProperty("name").GetString() ?? "";
                    texts.Children.Add(Label(site, 13, Text));
                    texts.Children.Add(Label(DateTimeOffset.FromUnixTimeSeconds(item.GetProperty("time").GetInt64()).LocalDateTime.ToString("HH:mm") + (ad ? UiLang.Pick(" · no se cargó", " · Not loaded") : " · " + reason), 11, Muted));
                    texts.ToolTip = site;
                    row.Children.Add(At(texts, 1));
                    WColor color = ad ? Muted : Red;
                    var chip = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center,
                        Background = new SolidColorBrush(WColor.FromArgb(0x2E, color.R, color.G, color.B)), Child = Label(ad ? UiLang.Pick("Anuncio o rastreo", "Ad or tracker") : UiLang.Pick("Peligroso", "Dangerous"), 11, ad ? Text : Red) };
                    row.Children.Add(At(chip, 2));
                    list.Children.Add(row);
                }
                if (shown == 0) list.Children.Add(Spaced(Label(UiLang.Pick("Nada bloqueado todavía.", "Nothing blocked yet."), 13, Muted), 10));
            }
            catch (Exception error) when (error is IOException or JsonException or KeyNotFoundException or InvalidOperationException or UnauthorizedAccessException)
            {
                // the adapter rewrites the file every 2 s; the next tick reads it
            }
        };
        return root;
    }

    // ── Test de velocidad ──

    private static SpeedTest.Result? lastSpeed;
    private CancellationTokenSource? speedRun;

    private UIElement BuildSpeed()
    {
        var root = new StackPanel();
        root.Children.Add(Heading(UiLang.Pick("Test de velocidad", "Speed test")));
        var intro = Label(UiLang.Pick("Mide tu conexión real, por el mismo camino que usan tus apps: el móvil, sus redes y la VPN si la usas.", "Test the connection your apps use."), 13, Muted);
        intro.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(intro);

        // Gauge: a 270° arc that fills on a log scale (1 → 1000 Mbps), the number in the middle.
        const double size = 260, stroke = 14, radius = (size - stroke) / 2;
        System.Windows.Shapes.Path Arc(double fraction, WColor color)
        {
            fraction = Math.Clamp(fraction, 0.0001, 1);
            double start = 135, sweep = 270 * fraction;
            System.Windows.Point At(double degrees) => new(size / 2 + radius * Math.Cos(degrees * Math.PI / 180), size / 2 + radius * Math.Sin(degrees * Math.PI / 180));
            var figure = new PathFigure { StartPoint = At(start), IsClosed = false };
            figure.Segments.Add(new ArcSegment(At(start + sweep), new System.Windows.Size(radius, radius), 0, sweep > 180, SweepDirection.Clockwise, true));
            return new System.Windows.Shapes.Path { Data = new PathGeometry([figure]), Stroke = new SolidColorBrush(color), StrokeThickness = stroke, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
        }
        var gauge = new Grid { Width = size, Height = size, Margin = new Thickness(0, 18, 0, 0), HorizontalAlignment = HorizontalAlignment.Center };
        gauge.Children.Add(Arc(1, Card));
        var fill = Arc(0.0001, Green);
        gauge.Children.Add(fill);
        var center = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var number = Label("—", 48, Text, FontWeights.SemiBold);
        number.HorizontalAlignment = HorizontalAlignment.Center;
        var unit = Label("Mbps", 13, Muted);
        unit.HorizontalAlignment = HorizontalAlignment.Center;
        var phase = Label(UiLang.Pick("Listo para medir", "Ready to test"), 13, Muted);
        phase.HorizontalAlignment = HorizontalAlignment.Center;
        phase.Margin = new Thickness(0, 6, 0, 0);
        center.Children.Add(number);
        center.Children.Add(unit);
        center.Children.Add(phase);
        gauge.Children.Add(center);
        root.Children.Add(gauge);

        var start = Flat(Label(UiLang.Pick("Empezar", "Start"), 15, WColor.FromRgb(0x10, 0x10, 0x10), FontWeights.SemiBold), () => { }, Green, 22, new Thickness(44, 11, 44, 11));
        start.HorizontalAlignment = HorizontalAlignment.Center;
        start.Margin = new Thickness(0, 4, 0, 0);
        root.Children.Add(start);

        TextBlock Value() => Label("—", 22, Text, FontWeights.SemiBold);
        TextBlock down = Value(), up = Value(), ping = Value(), jitter = Value();
        var results = new Grid { Margin = new Thickness(-4, 22, -4, 0) };
        int column = 0;
        foreach (var (caption, value, accent) in new[] { (UiLang.Pick("↓ Bajada · Mbps", "↓ Download · Mbps"), down, Green), (UiLang.Pick("↑ Subida · Mbps", "↑ Upload · Mbps"), up, Yellow), ("Ping · ms", ping, Text), (UiLang.Pick("Variación · ms", "Jitter · ms"), jitter, Text) })
        {
            results.ColumnDefinitions.Add(new ColumnDefinition());
            var card = Speed(caption, value, accent, column++);
            card.Margin = new Thickness(4, 0, 4, 0);
            results.Children.Add(card);
        }
        root.Children.Add(results);
        var place = Label("", 12, Muted);
        place.Margin = new Thickness(2, 10, 0, 0);
        root.Children.Add(place);
        // Provider and IP. The IP is hidden by default so a screenshot never shows it; the eye shows it.
        var whoRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 4, 0, 0) };
        var who = Label("", 12, Muted);
        whoRow.Children.Add(who);
        bool showIp = false;
        Button? eye = null;
        eye = Flat(Glyph("\uE7B3", 12, Muted), () => { showIp = !showIp; ((TextBlock)eye!.Content).Text = showIp ? "\uED1A" : "\uE7B3"; if (lastSpeed != null) ShowResult(lastSpeed); },
            WColor.FromArgb(0, 0, 0, 0), 4, new Thickness(6, 0, 6, 0));
        eye.ToolTip = UiLang.Pick("Mostrar u ocultar la dirección", "Show or hide the address");
        System.Windows.Automation.AutomationProperties.SetName(eye, UiLang.Pick("Mostrar u ocultar la dirección", "Show or hide the address"));
        whoRow.Children.Add(eye);
        whoRow.Visibility = Visibility.Collapsed; // until a result has a provider to show
        root.Children.Add(whoRow);

        void ShowResult(SpeedTest.Result r)
        {
            down.Text = r.DownMbps.ToString("F1");
            up.Text = r.UpMbps.ToString("F1");
            ping.Text = r.PingMs.ToString("F0");
            jitter.Text = r.JitterMs.ToString("F0");
            place.Text = (UiLang.English ? $"Nearest Cloudflare server: {r.Place} · {DateTime.Now:HH:mm}" : $"Servidor de Cloudflare más cercano: {r.Place} · {DateTime.Now:HH:mm}");
            string ip = r.Ip.Length == 0 ? "" : showIp ? r.Ip : r.Ip.Contains(':') ? r.Ip.Split(':')[0] + ":••••" : string.Join('.', r.Ip.Split('.').Take(2)) + ".•••.•••";
            who.Text = r.Isp.Length == 0 && ip.Length == 0 ? "" : (UiLang.English ? $"Provider: {(r.Isp.Length > 0 ? r.Isp : "unknown")}" : $"Proveedor: {(r.Isp.Length > 0 ? r.Isp : "desconocido")}") + (ip.Length > 0 ? $" · IP {ip}" : "");
            whoRow.Visibility = who.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        if (lastSpeed != null) ShowResult(lastSpeed);

        void SetGauge(double mbps, WColor color)
        {
            number.Text = mbps < 10 ? mbps.ToString("F1") : mbps.ToString("F0");
            var next = Arc(Math.Log10(1 + mbps) / 3, color);
            fill.Data = next.Data;
            fill.Stroke = next.Stroke;
        }
        bool running = false;
        start.Click += async (_, _) =>
        {
            if (running) { speedRun?.Cancel(); return; }
            running = true;
            ((TextBlock)start.Content).Text = UiLang.Pick("Detener", "Stop");
            speedRun = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try
            {
                var result = await SpeedTest.RunAsync((stage, mbps) => Dispatcher.BeginInvoke(() =>
                {
                    phase.Text = stage switch { "ping" => UiLang.Pick("Midiendo ping…", "Measuring ping…"), "bajada" => UiLang.Pick("↓ Bajada", "↓ Download"), _ => UiLang.Pick("↑ Subida", "↑ Upload") };
                    if (stage != "ping") SetGauge(mbps, stage == "bajada" ? Green : Yellow);
                }), speedRun.Token);
                lastSpeed = result;
                ShowResult(result);
                SetGauge(result.DownMbps, Green);
                phase.Text = UiLang.Pick("Bajada · terminado", "Download complete");
            }
            catch (Exception error) when (error is OperationCanceledException or System.Net.Http.HttpRequestException or IOException)
            {
                phase.Text = error is OperationCanceledException ? UiLang.Pick("Detenido", "Stopped") : UiLang.Pick("Sin conexión con el servidor", "Can't connect to server");
            }
            running = false;
            ((TextBlock)start.Content).Text = UiLang.Pick("Empezar de nuevo", "Try again");
        };
        return root;
    }

    // ── Privacidad ──

    private UIElement BuildPrivacy()
    {
        var root = new StackPanel();
        root.Children.Add(Heading(UiLang.Pick("Privacidad y seguridad", "Privacy and security")));
        var intro = Label(UiLang.Pick("Funciona siempre, con el móvil conectado o no. Tus archivos nunca salen de tu PC; si activas VirusTotal, solo se consulta una huella del archivo, no el archivo.", "Always on. Your files never leave your PC; with VirusTotal on, only a fingerprint of the file is checked."), 13, Muted);
        intro.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(intro);

        root.Children.Add(Section(UiLang.Pick("Archivos y fotos", "Files and photos")));
        root.Children.Add(Switch(UiLang.Pick("Quitar datos ocultos de las fotos al compartir", "Remove hidden data from photos you share"), UiLang.Pick("Al arrastrar una foto a Discord u otra app, se envía una copia sin la ubicación ni el modelo del móvil. Tus fotos no cambian.", "Share temporary copies of JPG, PNG and WebP photos without location or camera details."), host.Clean(), host.SetClean));
        root.Children.Add(Switch(UiLang.Pick("Copias seguras de documentos", "Safe document copies"), UiLang.Pick("Cada PDF o Word descargado genera una copia sin código oculto", "Create a separate copy of downloaded PDF and Word files"), host.Docs(), host.SetDocs));
        root.Children.Add(Switch(UiLang.Pick("Analizar descargas y memorias USB", "Scan downloads and USB drives"), UiLang.Pick("Aparta programas que roban tokens o contraseñas y archivos de autoarranque de USB", "Quarantine programs that steal tokens or passwords"), Guard.On, on => Guard.On = on));
        root.Children.Add(Switch(UiLang.Pick("No ejecutar programas desde USB", "Block programs on USB drives"), UiLang.Pick("Los archivos de una memoria se abren, pero sus programas no arrancan", "Open files on USB drives while blocking executable programs"), Guard.UsbNoRun, on => Guard.UsbNoRun = on));

        root.Children.Add(Section("Windows"));
        foreach (var (name, title, text) in new[]
        {
            ("telemetry", UiLang.Pick("Menos telemetría", "Reduce telemetry"), UiLang.Pick("Windows envía a Microsoft solo lo imprescindible", "Limit diagnostic data sent to Microsoft")),
            ("activity", UiLang.Pick("Sin historial de actividad", "Disable activity history"), UiLang.Pick("No guarda ni sube lo que abres y cuándo", "Stop Windows from recording and syncing your activity")),
            ("delivery", UiLang.Pick("No compartir actualizaciones", "Disable update sharing"), UiLang.Pick("Tu PC no sube actualizaciones a otros equipos: ahorra datos del móvil", "Stop sending Windows updates to other PCs")),
            ("ads", UiLang.Pick("Sin apps sugeridas ni anuncios", "Disable suggested apps and ads"), UiLang.Pick("Windows deja de instalar y sugerir apps por su cuenta", "Stop Windows from installing or suggesting apps")),
            ("location", UiLang.Pick("Apps sin tu ubicación", "Disable location access"), UiLang.Pick("Ninguna app puede saber dónde estás, sin avisos de Windows", "Block app access to your location")),
            ("ransom", UiLang.Pick("Escudo contra ransomware", "Ransomware protection"), UiLang.Pick("Solo los programas de confianza pueden cambiar Documentos, Imágenes y Escritorio (Windows Defender). Si un juego no guarda, apágalo", "Only trusted programs can change files in protected folders")),
        })
            root.Children.Add(Switch(title, text, WindowsTweaks.Get(name), on => WindowsTweaks.Set(name, on)));
        var clean = Flat(Label(UiLang.Pick("Borrar archivos temporales", "Clear temporary files"), 13, Text), () => { }, Card, 8, new Thickness(16, 9, 16, 9));
        clean.HorizontalAlignment = HorizontalAlignment.Left;
        clean.Margin = new Thickness(0, 4, 0, 0);
        clean.Click += (_, _) => Confirm(UiLang.Pick("¿Borrar archivos temporales?", "Clear temporary files?"), UiLang.Pick("Se borran los archivos temporales de más de un día. Los que estén en uso se saltan. No se puede deshacer.", "Remove temporary files older than one day."), UiLang.Pick("Borrar", "Delete"),
            async () =>
            {
                // Off the UI thread: thousands of files take seconds and the window must keep answering.
                clean.IsEnabled = false;
                ((TextBlock)clean.Content).Text = UiLang.Pick("Borrando…", "Deleting…");
                long freed = await Task.Run(WindowsTweaks.CleanTemp);
                ((TextBlock)clean.Content).Text = freed < 1048576 ? UiLang.Pick("Ya estaba limpio", "Nothing to clean") : (UiLang.English ? $"Freed {Size(freed)}" : $"Liberados {Size(freed)}");
                clean.IsEnabled = true;
            });
        root.Children.Add(clean);

        root.Children.Add(Section(UiLang.Pick("Avisos", "Notifications")));
        root.Children.Add(Switch(UiLang.Pick("Enlaces revisados", "Link checks"), UiLang.Pick("A dónde lleva un acortador que copiaste o abriste", "Show where shortened links lead"), Prefs.Get("AvisoEnlaces", true), on => Prefs.Set("AvisoEnlaces", on)));
        root.Children.Add(Switch(UiLang.Pick("Archivos abiertos", "File checks"), UiLang.Pick("Muestra el resultado de la revisión o si ya habías autorizado el archivo", "Show scan results for files you open"), Prefs.Get("AvisoApertura", true), on => Prefs.Set("AvisoApertura", on)));
        root.Children.Add(Switch(UiLang.Pick("Copias seguras", "Safe copies"), UiLang.Pick("Cuando NexS prepara una copia para abrir un archivo", "Notify me when NexS prepares a copy"), Prefs.Get("AvisoArchivos", true), on => Prefs.Set("AvisoArchivos", on)));
        root.Children.Add(Switch(UiLang.Pick("Peligros", "Threats"), UiLang.Pick("Enlaces peligrosos, comandos que no debes pegar, programas que roban datos. Mejor dejarlo encendido", "Warnings about links and unsafe commands"), Prefs.Get("AvisoPeligro", true), on => Prefs.Set("AvisoPeligro", on)));
        root.Children.Add(Section(UiLang.Pick("Navegación", "Browsing")));
        root.Children.Add(Switch(UiLang.Pick("Acortadores en el navegador", "Short links in your browser"), UiLang.Pick("Al abrir un enlace acortado (bit.ly y similares) ves antes a dónde lleva, sin rastreadores, y entras solo en 4 s. Para eso NexS instala un certificado propio que solo sirve para esos enlaces.", "Preview the destination of shortened links"), ShortCa.On, on => ShortCa.On = on));
        var web = new StackPanel();
        foreach (var (title, text) in new[]
        {
            (UiLang.Pick("Dominios con letras falsas", "Lookalike domains"), UiLang.Pick("Se bloquean los que imitan a sitios conocidos con letras de otros alfabetos (pаypal.com con una «а» rusa).", "Block sites that impersonate familiar domains.")),
            (UiLang.Pick("Webs no seguras", "Unsafe sites"), UiLang.Pick("Si la VPN del móvil está activa, las webs no seguras (sin candado) van por ella: nadie en tu red puede leerlas.", "Route HTTP sites through your phone's active VPN.")),
            (UiLang.Pick("Webs falsas y estafas", "Fake sites and scams"), UiLang.Pick("Bloquea webs falsas que imitan bancos o tiendas para robar contraseñas, y programas que intentan robar tu cuenta de Discord.", "Blocks fake sites that copy banks or shops to steal passwords, and programs that try to steal your Discord account.")),
        })
        {
            var item = new StackPanel { Margin = new Thickness(0, 4, 0, 4) };
            item.Children.Add(Label(title, 13, Text));
            var hint = Label(text, 12, Muted);
            hint.TextWrapping = TextWrapping.Wrap;
            item.Children.Add(hint);
            web.Children.Add(item);
        }
        root.Children.Add(CardOf(web, new Thickness(16, 10, 16, 10)));

        root.Children.Add(Section("VirusTotal"));
        var vtLink = new DockPanel();
        var vtGo = Label(UiLang.Pick("Abrir  ›", "Open ›"), 13, Green);
        DockPanel.SetDock(vtGo, Dock.Right);
        vtLink.Children.Add(vtGo);
        var vtIcon = Brand.Icon(Brand.VirusTotal, 18, Text);
        vtIcon.Margin = new Thickness(0, 0, 10, 0);
        DockPanel.SetDock(vtIcon, Dock.Left);
        vtLink.Children.Add(vtIcon);
        var vtTexts = new StackPanel();
        vtTexts.Children.Add(Label(UiLang.Pick("Análisis con VirusTotal", "Analysis with VirusTotal"), 13, Text));
        vtTexts.Children.Add(Label(VirusTotal.State, 11, Muted));
        vtLink.Children.Add(vtTexts);
        var vtButton = Flat(vtLink, () => Show(Page.VirusTotal), Card, 10, new Thickness(16, 12, 16, 12));
        vtButton.HorizontalContentAlignment = HorizontalAlignment.Stretch;
        root.Children.Add(vtButton);
        return root;
    }

    // ── VirusTotal ──

    private UIElement BuildVirusTotal()
    {
        var root = new StackPanel();
        // Header: mark, name, live state.
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 14) };
        var mark = Brand.Icon(Brand.VirusTotal, 30, Text);
        mark.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(mark, Dock.Left);
        head.Children.Add(mark);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(Label("VirusTotal", 28, Text, FontWeights.SemiBold));
        var state = Label(VirusTotal.State, 12, VirusTotal.Key != null ? Green : Muted);
        state.TextWrapping = TextWrapping.Wrap;
        titles.Children.Add(state);
        head.Children.Add(titles);
        root.Children.Add(head);

        // Three tiles and the daily quota bar.
        TextBlock Big(WColor color) => Label("0", 26, color, FontWeights.SemiBold);
        TextBlock analyzed = Big(Text), blocked = Big(Red), left = Big(Green);
        var tiles = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(-4, 0, -4, 0) };
        foreach (var (caption, value) in new[] { (UiLang.Pick("Analizados", "Scanned"), analyzed), (UiLang.Pick("Bloqueados o apartados", "Blocked or quarantined"), blocked), (UiLang.Pick("Consultas libres hoy", "Queries left today"), left) })
        {
            var stack = new StackPanel();
            stack.Children.Add(value);
            stack.Children.Add(Label(caption, 12, Muted));
            var card = CardOf(stack, new Thickness(18, 14, 18, 14));
            card.Margin = new Thickness(4, 0, 4, 0);
            tiles.Children.Add(card);
        }
        root.Children.Add(tiles);
        var track = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(Card), Margin = new Thickness(0, 12, 0, 0) };
        var used = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(Green), HorizontalAlignment = HorizontalAlignment.Left };
        track.Child = used;
        root.Children.Add(track);

        // Key: a field only when there is none (or when changing it).
        root.Children.Add(Section(UiLang.Pick("Tu clave", "Your API key")));
        var keyCard = new StackPanel();
        root.Children.Add(CardOf(keyCard, new Thickness(16, 12, 16, 12)));
        void KeyView(bool editing)
        {
            keyCard.Children.Clear();
            if (VirusTotal.Key is { } saved && !editing)
            {
                var row = new DockPanel();
                var actions = new StackPanel { Orientation = Orientation.Horizontal };
                actions.Children.Add(Flat(Label(UiLang.Pick("Cambiar", "Change"), 12, Text), () => KeyView(true), Back, 6, new Thickness(12, 5, 12, 5)));
                var remove = Flat(Label(UiLang.Pick("Quitar", "Remove"), 12, Red), () => Confirm(UiLang.Pick("¿Quitar tu clave de VirusTotal?", "Remove VirusTotal key?"), UiLang.Pick("NexS dejará de consultar VirusTotal y seguirá solo con su propio análisis. Puedes volver a ponerla cuando quieras.", "Stop VirusTotal checks and remove your key."), UiLang.Pick("Quitar", "Remove"), () => { VirusTotal.Key = null; Show(Page.VirusTotal); }), Back, 6, new Thickness(12, 5, 12, 5));
                remove.Margin = new Thickness(8, 0, 0, 0);
                actions.Children.Add(remove);
                DockPanel.SetDock(actions, Dock.Right);
                row.Children.Add(actions);
                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(Label(UiLang.Pick("Clave guardada  ••••", "Saved key  ••••") + saved[^4..], 13, Text));
                info.Children.Add(Label(UiLang.Pick("Cifrada en esta PC, solo tu usuario de Windows puede leerla", "Encrypted on this PC for your Windows account"), 11, Muted));
                row.Children.Add(info);
                keyCard.Children.Add(row);
                return;
            }
            var keyRow = new DockPanel();
            var save = Flat(Label(UiLang.Pick("Guardar", "Save"), 13, WColor.FromRgb(0x10, 0x10, 0x10), FontWeights.SemiBold), () => { }, Green, 6, new Thickness(16, 8, 16, 8));
            save.Margin = new Thickness(8, 0, 0, 0);
            DockPanel.SetDock(save, Dock.Right);
            var key = new PasswordBox { Background = new SolidColorBrush(Back), Foreground = new SolidColorBrush(Text), BorderBrush = new SolidColorBrush(Muted), Padding = new Thickness(8, 6, 8, 6), CaretBrush = new SolidColorBrush(Text), VerticalContentAlignment = VerticalAlignment.Center };
            keyRow.Children.Add(save);
            if (editing)
            {
                var cancel = Flat(Label(UiLang.Pick("Cancelar", "Cancel"), 13, Text), () => KeyView(false), Back, 6, new Thickness(16, 8, 16, 8));
                cancel.Margin = new Thickness(8, 0, 0, 0);
                DockPanel.SetDock(cancel, Dock.Right);
                keyRow.Children.Add(cancel);
            }
            keyRow.Children.Add(key);
            keyCard.Children.Add(keyRow);
            key.Loaded += (_, _) => key.Focus();
            key.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Escape && editing) KeyView(false); };
            var problem = Label("", 12, Red);
            problem.Margin = new Thickness(0, 6, 0, 0);
            keyCard.Children.Add(problem);
            var get = Flat(Label(UiLang.Pick("Conseguir una clave gratis  ↗", "Get a free key"), 12, Green), () => host.Open("https://www.virustotal.com/gui/my-apikey"), WColor.FromArgb(0, 0, 0, 0), 4, new Thickness(0, 2, 0, 2));
            get.HorizontalAlignment = HorizontalAlignment.Left;
            keyCard.Children.Add(get);
            save.Click += async (_, _) =>
            {
                problem.Foreground = new SolidColorBrush(Muted);
                problem.Text = UiLang.Pick("Comprobando la clave…", "Checking key…");
                string? error = await VirusTotal.TestKeyAsync(key.Password);
                if (error == null) { VirusTotal.Key = key.Password; Show(Page.VirusTotal); return; }
                problem.Foreground = new SolidColorBrush(Red);
                problem.Text = error;
            };
        }
        KeyView(false);

        root.Children.Add(Spaced((FrameworkElement)HelpToggle(Guide([
            (UiLang.Pick("Qué se consulta", "What gets checked"), UiLang.Pick("Los programas que descargas o traes en una memoria USB sin firma válida (solo su huella, nunca el archivo) y las webs muy sospechosas: dominio barato + nombre de marca + palabras de cebo.", "NexS checks file hashes and suspicious sites without uploading files.")),
            (UiLang.Pick("Sin esperas", "Background checks"), UiLang.Pick("Nada espera la respuesta. Si una web resulta peligrosa, la siguiente visita muestra el aviso de NexS.", "Checks run in the background.")),
            (UiLang.Pick("Sin falsas alarmas", "Fewer false alarms"), (UiLang.English ? $"Requires {VirusTotal.Threshold} or more engines to agree. You can review the result." : $"Hace falta que {VirusTotal.Threshold} antivirus o más coincidan, y siempre puedes permitir la web o restaurar el archivo.")),
            (UiLang.Pick("Firmas falsas", "Invalid signatures"), UiLang.Pick("Un programa con firma alterada, falsa o con datos añadidos tras firmar (para cambiar su huella) se aparta sin preguntar a nadie.", "Programs with altered or forged signatures are flagged.")),
            (UiLang.Pick("Límite gratis", "Free tier limits"), (UiLang.English ? $"4 queries per minute and {VirusTotal.DailyLimit} NexS continues local checks when you reach the limit." : $"4 consultas por minuto y {VirusTotal.DailyLimit} al día. Si se acaban, NexS sigue con su propio análisis y vuelve a consultar al día siguiente.")),
        ])), 14));

        root.Children.Add(Section(UiLang.Pick("Historial", "History")));
        var list = new StackPanel();
        root.Children.Add(CardOf(list, new Thickness(6)));
        int shown = -1;
        refresh = () =>
        {
            state.Text = VirusTotal.State;
            List<VirusTotal.Entry> items;
            lock (VirusTotal.History) items = [.. VirusTotal.History];
            analyzed.Text = items.Count.ToString("N0");
            blocked.Text = items.Count(e => UiLang.Blocked(e.Action)).ToString("N0");
            int free = Math.Max(0, VirusTotal.DailyLimit - VirusTotal.UsedToday);
            left.Text = VirusTotal.Key == null ? "—" : free.ToString("N0");
            used.Width = Math.Max(0, track.ActualWidth * (VirusTotal.Key == null ? 0 : (double)VirusTotal.UsedToday / VirusTotal.DailyLimit));
            int version = items.Count * 31 + items.Count(e => UiLang.Undone(e.Action));
            if (version == shown) return;
            shown = version;
            list.Children.Clear();
            foreach (var entry in Enumerable.Reverse(items).Take(80)) list.Children.Add(VtRow(entry, undo: true));
            if (items.Count == 0) list.Children.Add(Empty(UiLang.Pick("Aún no hay nada analizado. Aparecerá aquí lo que descargues, las memorias USB y las webs sospechosas.", "Your scan results will appear here.")));
        };
        return root;
    }

    /// <summary>One analysis: time, kind, name, verdict and, when it was blocked, the way back.</summary>
    private UIElement VtRow(VirusTotal.Entry entry, bool undo)
    {
        bool bad = UiLang.Blocked(entry.Action);
        bool undone = UiLang.Undone(entry.Action);
        var row = new Grid { Margin = new Thickness(12, 8, 12, 8) };
        foreach (var width in new[] { 34.0, -1, 0, 0 }) row.ColumnDefinitions.Add(width < 0 ? new ColumnDefinition() : width == 0 ? new ColumnDefinition { Width = GridLength.Auto } : Col(width));
        var kind = Glyph(entry.Kind switch { "Web" => "\uE774", "USB" => "\uE88E", _ => "\uE8A5" }, 16, bad ? Red : Muted);
        kind.VerticalAlignment = VerticalAlignment.Center;
        kind.ToolTip = entry.Kind;
        row.Children.Add(At(kind, 0));
        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(Label(entry.Name, 13, Text));
        string detail = entry.Time.ToString("HH:mm") + " · " + (entry.Engines > 0 ? (UiLang.English ? $"{entry.Malicious} of {entry.Engines} engines" : $"{entry.Malicious} de {entry.Engines} antivirus") : entry.Kind == "Web" ? "web" : UiLang.Pick("análisis de NexS", "NexS scan"));
        if (bad && entry.Action.Contains(':')) detail += " · " + entry.Action[(entry.Action.IndexOf(':') + 1)..].Trim();
        texts.Children.Add(Label(detail, 11, Muted));
        row.Children.Add(At(texts, 1));
        WColor chipColor = undone ? Muted : bad ? Red : Green;
        string chipText = undone ? (entry.Kind == "Web" ? UiLang.Pick("Permitida", "Allowed") : UiLang.Pick("Restaurado", "Restored")) : bad ? (entry.Kind == "Web" ? UiLang.Pick("Bloqueada", "Blocked") : UiLang.Pick("Apartado", "Quarantined")) : (entry.Action.StartsWith("revisada") || entry.Action.StartsWith("checked")) ? UiLang.Pick("Revisada", "Checked") : UiLang.Pick("Limpio", "Clean");
        var chip = new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center,
            Background = new SolidColorBrush(WColor.FromArgb(0x33, chipColor.R, chipColor.G, chipColor.B)), Child = Label(chipText, 11, chipColor) };
        row.Children.Add(At(chip, 2));
        if (undo && bad && !undone && (entry.Kind == "Web" || entry.Path != null))
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            if (entry.Path != null && Sandbox.Available)
            {
                var test = Flat(Label(UiLang.Pick("Probar aislado", "Test in isolation"), 12, Text), () => Confirm(UiLang.Pick("¿Abrir en Windows Sandbox?", "Open in Windows Sandbox?"),
                    UiLang.Pick("Se abre un Windows aparte, sin internet ni acceso a tus archivos, con este archivo dentro. Al cerrarlo, todo lo que hizo desaparece.", "Run in an isolated Windows session without internet access."), UiLang.Pick("Abrir", "Open"), () => Sandbox.Open(entry.Path!, entry.Name), danger: false),
                    Back, 6, new Thickness(12, 5, 12, 5));
                test.ToolTip = UiLang.Pick("Ábrelo en un Windows desechable para ver qué hace", "Open in a temporary Windows environment");
                buttons.Children.Add(test);
            }
            var back = Flat(Label(entry.Kind == "Web" ? UiLang.Pick("Permitir", "Allow") : UiLang.Pick("Restaurar", "Restore"), 12, Text), () => Confirm(
                entry.Kind == "Web" ? (UiLang.English ? $"Allow {entry.Name}?" : $"¿Permitir {entry.Name}?") : (UiLang.English ? $"Restore {entry.Name}?" : $"¿Restaurar {entry.Name}?"),
                entry.Kind == "Web" ? UiLang.Pick("Se podrá abrir de nuevo. Hazlo solo si confías en este sitio.", "Allow this site only if you trust it.") : UiLang.Pick("Vuelve a Descargas tal cual. Si es malware, podrá ejecutarse: hazlo solo si estás seguro de que es un error.", "Restore the file to Downloads. Only proceed if you are sure the warning was a mistake."),
                entry.Kind == "Web" ? UiLang.Pick("Permitir", "Allow") : UiLang.Pick("Restaurar", "Restore"), () =>
            {
                try { VirusTotal.Undo(entry); }
                catch (IOException) { host.Open(Guard.Quarantine); } // a file with that name is already there
                Show(current);
            }), Back, 6, new Thickness(12, 5, 12, 5));
            back.Margin = new Thickness(6, 0, 0, 0);
            buttons.Children.Add(back);
            row.Children.Add(At(buttons, 3));
        }
        return row;
    }

    // ── Puertos ──

    private UIElement BuildPorts()
    {
        var root = new StackPanel();
        root.Children.Add(Heading(UiLang.Pick("Puertos", "Ports")));
        var intro = Label(UiLang.Pick("Qué programa escucha en cada puerto de tu PC. Útil para liberar un puerto ocupado o cerrar algo que no reconoces.", "See which programs are listening on your PC's ports."), 13, Muted);
        intro.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(intro);
        var search = new TextBox { Background = new SolidColorBrush(Card), Foreground = new SolidColorBrush(Text), BorderBrush = new SolidColorBrush(Card), Padding = new Thickness(10, 7, 10, 7), CaretBrush = new SolidColorBrush(Text), Margin = new Thickness(0, 16, 0, 0), FontSize = 13 };
        var hint = Label(UiLang.Pick("Busca por puerto o programa…", "Search by port or program…"), 13, Muted);
        hint.IsHitTestVisible = false;
        hint.Margin = new Thickness(12, 23, 0, 0);
        var box = new Grid();
        box.Children.Add(search);
        box.Children.Add(hint);
        root.Children.Add(box);
        bool mine = true;
        var filters = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        root.Children.Add(filters);
        var message = Label("", 12, Green);
        message.Margin = new Thickness(2, 4, 0, 0);
        root.Children.Add(message);
        var list = new StackPanel();
        root.Children.Add(Spaced(CardOf(list, new Thickness(6)), 8));
        string shown = "";
        void Fill(bool force)
        {
            var all = Ports.Listening();
            string query = search.Text.Trim().ToLowerInvariant();
            var items = all.Where(l => (!mine || (l.Protocol == "TCP" && l.Path != null && !l.Path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase)))
                && (query.Length == 0 || l.Port.ToString().StartsWith(query) || l.Process.ToLowerInvariant().Contains(query))).ToList();
            string key = string.Join(",", items.Select(l => $"{l.Protocol}{l.Port}{l.Pid}"));
            if (!force && key == shown) return;
            shown = key;
            list.Children.Clear();
            foreach (var l in items.Take(150))
            {
                var row = new Grid { Margin = new Thickness(10, 6, 10, 6) };
                foreach (var w in new[] { 70.0, 46, 34, -1, 0 }) row.ColumnDefinitions.Add(w < 0 ? new ColumnDefinition() : w == 0 ? new ColumnDefinition { Width = GridLength.Auto } : Col(w));
                var port = Label(l.Port.ToString(), 16, Text, FontWeights.SemiBold);
                port.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(At(port, 0));
                var proto = Label(l.Protocol, 11, Muted);
                proto.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(At(proto, 1));
                row.Children.Add(At(IconBox(l.Path), 2));
                var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                texts.Children.Add(Label(l.Process, 13, Text));
                bool local = l.Address is "127.0.0.1" or "::1";
                bool open = l.Address is "0.0.0.0" or "::";
                texts.Children.Add(Label((local ? UiLang.Pick("Solo este equipo", "This PC only") : open ? UiLang.Pick("Abierto a la red", "Open to network") : l.Address) + $" · PID {l.Pid}", 11, open && l.Protocol == "TCP" ? Yellow : Muted));
                row.Children.Add(At(texts, 3));
                var close = Flat(Label(UiLang.Pick("Cerrar", "Close"), 12, Text), () => Confirm((UiLang.English ? $"Close {l.Process}?" : $"¿Cerrar {l.Process}?"), (UiLang.English ? $"This will close the program using the port {l.Port}. Unsaved work may be lost." : $"Se cierra el programa que usa el puerto {l.Port}. Si tenía algo sin guardar, se perderá."), UiLang.Pick("Cerrar programa", "Close program"), () =>
                {
                    message.Text = Ports.Close(l);
                    Fill(true);
                }), Card, 6, new Thickness(12, 5, 12, 5));
                close.VerticalAlignment = VerticalAlignment.Center;
                close.Background = new SolidColorBrush(Back);
                row.Children.Add(At(close, 4));
                list.Children.Add(row);
            }
            if (items.Count == 0) list.Children.Add(Empty(mine ? UiLang.Pick("Ninguna de tus apps está escuchando en un puerto.", "None of your apps are listening on a port.") : UiLang.Pick("Nada coincide.", "No matches.")));
        }
        foreach (var (text, value) in new[] { (UiLang.Pick("Tus apps", "Your apps"), true), (UiLang.Pick("Todo, también Windows", "Include Windows"), false) })
        {
            var chip = Flat(Label(text, 12, Text), () => { }, Card, 14, new Thickness(14, 6, 14, 6));
            chip.Margin = new Thickness(0, 0, 8, 0);
            chip.Click += (_, _) =>
            {
                mine = value;
                foreach (Button other in filters.Children) other.Background = new SolidColorBrush(Card);
                chip.Background = new SolidColorBrush(WColor.FromRgb(0x1F, 0x5E, 0x3A));
                Fill(true);
            };
            if (value) chip.Background = new SolidColorBrush(WColor.FromRgb(0x1F, 0x5E, 0x3A));
            filters.Children.Add(chip);
        }
        search.TextChanged += (_, _) => { hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed; Fill(true); };
        int tick = 0;
        refresh = () => { if (tick++ % 3 == 0) Fill(false); };
        return root;
    }

    // ── Ajustes ──

    private UIElement BuildSettings()
    {
        var root = new StackPanel();
        root.Children.Add(Heading(UiLang.Pick("Ajustes", "Settings")));
        root.Children.Add(Section(UiLang.Pick("Conexión", "Connection")));
        root.Children.Add(Switch(UiLang.Pick("Proteger todas las apps", "Protect all apps"), UiLang.Pick("Juegos, llamadas y programas, no solo el navegador. Recomendado", "Include games, calls and desktop apps"), host.SystemWide(), host.SetSystemWide));
        root.Children.Add(Switch(UiLang.Pick("Iniciar con Windows", "Start with Windows"), UiLang.Pick("NexS arranca en la bandeja y se recupera solo si falla", "Start in the system tray and restart after errors"), Prefs.StartWithWindows, on => Prefs.StartWithWindows = on));
        root.Children.Add(Switch(UiLang.Pick("Avisos", "Notifications"), UiLang.Pick("Conexión perdida o recuperada, latencia alta y consumo de datos", "Connection changes and high latency"), Prefs.Notifications, on => Prefs.Notifications = on));
        root.Children.Add(Section(UiLang.Pick("Herramientas", "Tools")));
        var tools = new WrapPanel();
        foreach (var (text, action) in new (string, Action)[]
        {
            (UiLang.Pick("Medir velocidad con el móvil", "Test speed via phone"), host.Measure),
            (UiLang.Pick("Wi-Fi de Windows", "Windows Wi-Fi settings"), () => host.Open("ms-settings:network-wifi")),
            (UiLang.Pick("Registro de errores", "Error log"), () => host.Open(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS"))),
            (UiLang.Pick("Primeros pasos", "Getting started"), () => Show(Page.Bienvenida)),
        })
        {
            var button = Flat(Label(text, 13, Text), action, Card, 6, new Thickness(16, 9, 16, 9));
            button.Margin = new Thickness(0, 0, 8, 8);
            tools.Children.Add(button);
        }
        root.Children.Add(tools);
        root.Children.Add(Section(UiLang.Pick("Acerca de", "About")));
        var about = Label(UiLang.Pick("NexS conecta tu PC a Internet por el móvil con cable, Wi-Fi Direct o la misma Wi-Fi, y protege tu equipo aunque no esté conectado. Todo funciona en local, sin servidores.", "Connect Windows to the internet through your Android phone."), 13, Muted);
        about.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(about);
        var credits = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        credits.Children.Add(Label(UiLang.Pick("Creado por fl2on  ·  ", "Created by fl2on  ·  "), 13, Text));
        foreach (var (icon, text, url) in new[] { (Brand.GitHub, "github.com/fl2on", "https://github.com/fl2on"), (Brand.Web, "fl2on.dev", "https://fl2on.dev/") })
        {
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(Brand.Icon(icon, 15, Green));
            content.Children.Add(Spaced(Label(text, 13, Green), 0));
            ((FrameworkElement)content.Children[1]).Margin = new Thickness(6, 0, 0, 0);
            var link = Flat(content, () => host.Open(url), WColor.FromArgb(0, 0, 0, 0), 4, new Thickness(2, 0, 10, 0));
            link.ToolTip = url;
            credits.Children.Add(link);
        }
        root.Children.Add(credits);
        var quit = Flat(Label(UiLang.Pick("Salir de NexS", "Quit NexS"), 13, Red), () => Confirm(UiLang.Pick("¿Salir de NexS?", "Quit NexS?"), UiLang.Pick("La PC deja de usar el móvil y la protección se apaga hasta que vuelvas a abrir NexS.", "Your PC will stop using your phone and NexS protection will stop."), UiLang.Pick("Salir", "Quit"), host.Quit), WColor.FromArgb(0, 0, 0, 0), 6, new Thickness(0, 9, 16, 9));
        quit.HorizontalAlignment = HorizontalAlignment.Left;
        quit.Margin = new Thickness(0, 12, 0, 0);
        root.Children.Add(quit);
        return root;
    }

    // ── VPN ──

    private string vpnMessage = "";

    private static string? ConfFile(System.Windows.DragEventArgs e) =>
        e.Data.GetData(System.Windows.DataFormats.FileDrop) is string[] { Length: 1 } files && files[0].EndsWith(".conf", StringComparison.OrdinalIgnoreCase) ? files[0] : null;

    private async void ImportVpn(string file)
    {
        try
        {
            if (new FileInfo(file).Length > 4096) throw new FormatException(UiLang.Pick("El archivo es demasiado grande para ser una configuración de WireGuard.", "The file is too big to be a WireGuard configuration."));
            string server = WireGuard.Import(File.ReadAllText(file));
            vpnMessage = (UiLang.English ? $"«{server}» imported and encrypted. Sending to phone…" : $"«{server}» importada y guardada cifrada. Enviando al móvil…");
            if (current == Page.Vpn) Show(Page.Vpn);
            var (_, message) = await WireGuard.SendAsync(host.SocksPort());
            vpnMessage = $"«{server}»: {message}";
        }
        catch (Exception error) when (error is FormatException or IOException or UnauthorizedAccessException)
        {
            vpnMessage = UiLang.Pick("No se importó: ", "Import failed: ") + error.Message;
        }
        if (current == Page.Vpn) Show(Page.Vpn);
    }

    private UIElement BuildVpnPage()
    {
        var root = new StackPanel();
        // Header: mark, title, what the phone is using now.
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var mark = Brand.Icon(Brand.WireGuard, 30, Text);
        mark.Margin = new Thickness(0, 0, 14, 0);
        DockPanel.SetDock(mark, Dock.Left);
        head.Children.Add(mark);
        var titles = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titles.Children.Add(Label("VPN", 28, Text, FontWeights.SemiBold));
        string? onPhone = WireGuard.OnPhone;
        titles.Children.Add(Label(WireGuard.Pending ? UiLang.Pick("Configuración pendiente: se envía al móvil en cuanto conecte", "Pending. Connect your phone to send the configuration")
            : onPhone != null && WireGuard.PhoneState is { } st && !st.StartsWith(UiLang.Pick("Conectada", "Connected")) ? (UiLang.English ? $"On your phone: {onPhone} · {st}" : $"En el móvil: {onPhone} · {st}")
            : onPhone != null ? (UiLang.English ? $"On your phone: {onPhone} · Choose which traffic uses the VPN" : $"En el móvil: {onPhone} · solo va por la VPN lo que elijas")
            : WireGuard.Saved().Any() ? UiLang.Pick("Elige qué servidor usa el móvil con «Usar en el móvil»", "Select a VPN server for your phone") : UiLang.Pick("Añade una configuración para empezar", "Add a configuration to get started"), 12, onPhone != null && !WireGuard.Pending ? Green : Muted));
        head.Children.Add(titles);
        root.Children.Add(head);
        if (vpnMessage.Length > 0)
        {
            var message = Label(vpnMessage, 12, vpnMessage.StartsWith("No ") ? Red : Green);
            message.TextWrapping = TextWrapping.Wrap;
            root.Children.Add(Spaced(message, 6));
        }

        // Servers: one card each, the one on the phone marked.
        root.Children.Add(Section(UiLang.Pick("Servidores", "Servers")));
        var servers = new StackPanel();
        foreach (string name in WireGuard.Saved())
        {
            bool active = name == onPhone;
            var row = new Grid { Margin = new Thickness(14, 10, 10, 10) };
            foreach (var w in new[] { 40.0, -1, 0, 0 }) row.ColumnDefinitions.Add(w < 0 ? new ColumnDefinition() : w == 0 ? new ColumnDefinition { Width = GridLength.Auto } : Col(w));
            var badge = new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(active ? WColor.FromRgb(0x1F, 0x5E, 0x3A) : Hover),
                Child = Brand.Icon(Brand.WireGuard, 16, active ? Green : Muted), HorizontalAlignment = HorizontalAlignment.Left };
            ((FrameworkElement)badge.Child).HorizontalAlignment = HorizontalAlignment.Center;
            row.Children.Add(At(badge, 0));
            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            texts.Children.Add(Label(name switch { "Otros" => UiLang.Pick("Otros", "Other"), "Sistema" => UiLang.Pick("Sistema", "System"), _ => name }, 14, Text, FontWeights.SemiBold));
            texts.Children.Add(Label(active ? UiLang.Pick("En uso en el móvil", "Active on phone") : UiLang.Pick("Guardado cifrado en esta PC", "Stored securely on this PC"), 11, active ? Green : Muted));
            row.Children.Add(At(texts, 1));
            if (!active)
            {
                var use = Flat(Label(UiLang.Pick("Usar en el móvil", "Use on phone"), 12, WColor.FromRgb(0x10, 0x10, 0x10), FontWeights.SemiBold), async () =>
                {
                    WireGuard.Choose(name);
                    vpnMessage = (UiLang.English ? $"«{name}»: sending…" : $"«{name}»: enviando…");
                    Show(Page.Vpn);
                    vpnMessage = $"«{name}»: {(await WireGuard.SendAsync(host.SocksPort())).Message}";
                    if (current == Page.Vpn) Show(Page.Vpn);
                }, Green, 6, new Thickness(12, 6, 12, 6));
                use.VerticalAlignment = VerticalAlignment.Center;
                row.Children.Add(At(use, 2));
            }
            var delete = Flat(Glyph("\uE74D", 14, Muted), () => Confirm((UiLang.English ? $"Delete «{name}»?" : $"¿Borrar «{name}»?"), UiLang.Pick("Se borra esta configuración de la PC. La que ya está en el móvil sigue allí hasta que envíes otra.", "Remove this configuration from the PC. The phone keeps its copy."), UiLang.Pick("Borrar", "Delete"), () => { WireGuard.Delete(name); Show(Page.Vpn); }),
                WColor.FromArgb(0, 0, 0, 0), 6, new Thickness(10, 6, 10, 6));
            delete.ToolTip = UiLang.Pick("Borrar de esta PC", "Delete from PC");
            delete.Margin = new Thickness(6, 0, 0, 0);
            delete.VerticalAlignment = VerticalAlignment.Center;
            System.Windows.Automation.AutomationProperties.SetName(delete, (UiLang.English ? $"Delete {name}" : $"Borrar {name}"));
            row.Children.Add(At(delete, 3));
            servers.Children.Add(row);
        }
        // Add: a dashed drop zone, also a button.
        var dash = new System.Windows.Shapes.Rectangle { Stroke = new SolidColorBrush(Line), StrokeThickness = 1.5, StrokeDashArray = [5, 4], RadiusX = 8, RadiusY = 8 };
        var addText = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        addText.Children.Add(Glyph("\uE710", 14, Green));
        var addLabel = Label(UiLang.Pick("Añadir tu VPN: arrastra aquí el archivo de tu proveedor o haz clic", "Add your VPN: drop your provider's file here or click"), 13, Text);
        addLabel.Margin = new Thickness(10, 0, 0, 0);
        addText.Children.Add(addLabel);
        var add = new Grid { Height = 52, Margin = new Thickness(10, servers.Children.Count > 0 ? 4 : 10, 10, 10), Cursor = Cursors.Hand, Background = Brushes.Transparent };
        add.Children.Add(dash);
        add.Children.Add(addText);
        add.MouseLeftButtonUp += (_, _) =>
        {
            var pick = new Microsoft.Win32.OpenFileDialog { Filter = "WireGuard (*.conf)|*.conf", Title = UiLang.Pick("Configuración de WireGuard", "WireGuard configuration") };
            if (pick.ShowDialog(this) == true) ImportVpn(pick.FileName);
        };
        System.Windows.Automation.AutomationProperties.SetName(add, UiLang.Pick("Añadir configuración de WireGuard", "Add WireGuard configuration"));
        servers.Children.Add(add);
        root.Children.Add(CardOf(servers, new Thickness(0)));

        // Renewing: an illustrated walk-through, open by itself when the VPN stopped answering.
        bool stale = WireGuard.PhoneState?.StartsWith(UiLang.Pick("Sin respuesta", "No response")) == true || WireGuard.PhoneState?.StartsWith("Error") == true;
        var renewHead = new DockPanel { Margin = new Thickness(2, 18, 0, 8) };
        var renewToggle = Flat(Label(stale ? UiLang.Pick("Ocultar", "Hide") : UiLang.Pick("Ver pasos", "Show steps"), 12, Green), () => { }, WColor.FromArgb(0, 0, 0, 0), 4, new Thickness(4, 0, 4, 0));
        DockPanel.SetDock(renewToggle, Dock.Right);
        renewHead.Children.Add(renewToggle);
        renewHead.Children.Add(Label(UiLang.Pick("RENOVAR LA CONFIGURACIÓN", "RENEW CONFIGURATION") + (stale ? UiLang.Pick(" · TU VPN NO RESPONDE", " · VPN NOT RESPONDING") : ""), 11, stale ? Red : Muted, FontWeights.SemiBold));
        root.Children.Add(renewHead);
        var steps = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, Margin = new Thickness(-4, 0, -4, 0), Visibility = stale ? Visibility.Visible : Visibility.Collapsed };
        int n = 0;
        foreach (var (glyph, title, text) in new[]
        {
            ("\uE774", UiLang.Pick("Entra a tu cuenta", "Sign in"), UiLang.Pick("Inicia sesión en la web de tu proveedor de VPN.", "Sign in to your VPN provider's website.")),
            ("\uE896", UiLang.Pick("Descargas › WireGuard", "Downloads › WireGuard"), UiLang.Pick("Elige plataforma «Android», un servidor (o el más rápido) y pulsa «Crear».", "Choose Android and select a server.")),
            ("\uE8E5", UiLang.Pick("Descarga el .conf", "Download the.conf file"), UiLang.Pick("Guárdalo en Descargas. Ahí se ve su fecha de caducidad.", "Save it to Downloads.")),
            ("\uE8B5", UiLang.Pick("Arrástralo aquí", "Drag it here"), UiLang.Pick("Suéltalo en «Añadir servidor» y pulsa «Usar en el móvil». Listo.", "Drop it on Add server and select Use on phone.")),
        })
        {
            n++;
            var card = new StackPanel();
            var top = new DockPanel();
            var number = new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = new SolidColorBrush(WColor.FromRgb(0x1F, 0x5E, 0x3A)),
                Child = new TextBlock { Text = n.ToString(), Foreground = new SolidColorBrush(Green), FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } };
            DockPanel.SetDock(number, Dock.Left);
            top.Children.Add(number);
            var icon = Glyph(glyph, 22, Text);
            icon.HorizontalAlignment = HorizontalAlignment.Right;
            top.Children.Add(icon);
            card.Children.Add(top);
            card.Children.Add(Spaced(Label(title, 13, Text, FontWeights.SemiBold), 12));
            var hint = Label(text, 11, Muted);
            hint.TextWrapping = TextWrapping.Wrap;
            card.Children.Add(Spaced(hint, 4));
            var box = CardOf(card, new Thickness(14, 14, 14, 14));
            box.Margin = new Thickness(4, 0, 4, 0);
            steps.Children.Add(box);
        }
        renewToggle.Click += (_, _) =>
        {
            steps.Visibility = steps.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            ((TextBlock)renewToggle.Content).Text = steps.Visibility == Visibility.Visible ? UiLang.Pick("Ocultar", "Hide") : UiLang.Pick("Ver pasos", "Show steps");
        };
        root.Children.Add(steps);

        // What goes through the VPN.
        root.Children.Add(Section(UiLang.Pick("Qué va por la VPN", "What uses the VPN")));
        int vpnApps = LoadRules().Count(r => r.Value.TryGetValue("red", out var red) && red.ValueKind == JsonValueKind.String && red.GetString() == "vpn");
        var routes = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(-4, 0, -4, 0) };
        UIElement Tile(string glyph, string title, string text, string? button, Action? click)
        {
            var stack = new StackPanel();
            stack.Children.Add(Glyph(glyph, 18, Green));
            stack.Children.Add(Spaced(Label(title, 13, Text, FontWeights.SemiBold), 8));
            var hint = Label(text, 11, Muted);
            hint.TextWrapping = TextWrapping.Wrap;
            stack.Children.Add(Spaced(hint, 2));
            if (button != null && click != null)
            {
                var go = Flat(Label(button, 12, Green), click, WColor.FromArgb(0, 0, 0, 0), 4, new Thickness(0, 2, 0, 2));
                go.HorizontalAlignment = HorizontalAlignment.Left;
                stack.Children.Add(Spaced(go, 6));
            }
            var card = CardOf(stack, new Thickness(16, 14, 16, 14));
            card.Margin = new Thickness(4, 0, 4, 0);
            return card;
        }
        routes.Children.Add(Tile("\uE71D", vpnApps == 0 ? UiLang.Pick("Ninguna app", "No apps") : vpnApps == 1 ? "1 app" : $"{vpnApps} apps", UiLang.Pick("Las que tengan «Red: VPN» en Prioridad de apps.", "Apps set to VPN in App priority."), UiLang.Pick("Elegir apps  ›", "Choose apps ›"), () => Show(Page.Apps)));
        routes.Children.Add(Tile("\uE785", UiLang.Pick("Webs no seguras", "Unsafe sites"), UiLang.Pick("Siempre que la VPN esté activa, sin que hagas nada.", "While the VPN is active."), null, null));
        routes.Children.Add(Tile("\uE704", UiLang.Pick("Lo que compartes", "Shared traffic"), UiLang.Pick("Desde el móvil, en VPN › «Lo compartido por la Wi-Fi del móvil».", "On your phone, go to VPN › Route hotspot traffic through VPN."), null, null));
        root.Children.Add(routes);

        // What NexS actually sent through the VPN, and why: your list, IP loggers, odd-looking sites.
        root.Children.Add(Section(UiLang.Pick("Lo que pasó por la VPN", "VPN activity")));
        var sent = new StackPanel();
        using (var stats = ReadStats())
        {
            var r = stats?.RootElement;
            long vpn = r?.TryGetProperty("vpnConns", out var v) == true ? v.GetInt64() : 0, direct = r?.TryGetProperty("directConns", out var d) == true ? d.GetInt64() : 0;
            sent.Children.Add(Spaced(Label(UiLang.English ? $"Through the VPN: {vpn:N0} · Without VPN: {direct:N0}" : $"Por la VPN: {vpn:N0} · Sin VPN: {direct:N0}", 12, Muted), 0));
            if (r?.TryGetProperty("vpnRoutes", out var list) == true && list.ValueKind == JsonValueKind.Array && list.GetArrayLength() > 0)
                for (int i = list.GetArrayLength() - 1; i >= 0 && i >= list.GetArrayLength() - 15; i--)
                {
                    var item = list[i];
                    string why = item.GetProperty("why").GetString() ?? "", name = item.GetProperty("name").GetString() ?? "";
                    var row = new Grid { Margin = new Thickness(0, 8, 0, 0) };
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var texts = new StackPanel { Margin = new Thickness(0, 0, 10, 0), ToolTip = name };
                    texts.Children.Add(new TextBlock { Text = name, FontSize = 13, Foreground = new SolidColorBrush(Text), TextWrapping = TextWrapping.Wrap });
                    texts.Children.Add(Label(DateTimeOffset.FromUnixTimeSeconds(item.GetProperty("at").GetInt64()).LocalDateTime.ToString("HH:mm"), 11, Muted));
                    row.Children.Add(At(texts, 0));
                    WColor tone = why == UiLang.Pick("elegido por ti", "selected by you") ? Green : WColor.FromRgb(0xF5, 0xA6, 0x23);
                    row.Children.Add(At(new Border { CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 3, 10, 3), VerticalAlignment = VerticalAlignment.Center,
                        Background = new SolidColorBrush(WColor.FromArgb(0x2E, tone.R, tone.G, tone.B)), Child = Label(why, 11, Text) }, 1));
                    sent.Children.Add(row);
                }
            else sent.Children.Add(Spaced(Label(UiLang.Pick("Aún nada. Los enlaces que espían tu ubicación y los sitios sospechosos van solos por la VPN; también lo que añadas abajo.", "No activity yet."), 12, Muted), 8));
        }
        root.Children.Add(CardOf(sent, new Thickness(16, 14, 16, 14)));

        // Sites as chips: add with Enter, remove with ×. Nothing to «save» or undo by accident.
        root.Children.Add(Section(UiLang.Pick("Sitios que van por la VPN", "Sites using the VPN")));
        var sitesCard = new StackPanel();
        var chips = new WrapPanel();
        List<string> Sites() => File.Exists(WireGuard.SitesFile) ? File.ReadAllLines(WireGuard.SitesFile).Select(l => l.Trim().ToLowerInvariant()).Where(l => l.Length > 0).Distinct().ToList() : [];
        void SaveSites(List<string> list)
        {
            try { File.WriteAllLines(WireGuard.SitesFile, list); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
        void FillChips()
        {
            chips.Children.Clear();
            foreach (var site in Sites())
            {
                var chip = new StackPanel { Orientation = Orientation.Horizontal };
                chip.Children.Add(Label(site, 12, Text));
                var x = Flat(Glyph("\uE711", 9, Muted), () => { SaveSites(Sites().Where(s => s != site).ToList()); FillChips(); }, WColor.FromArgb(0, 0, 0, 0), 8, new Thickness(6, 2, 2, 2));
                x.ToolTip = UiLang.Pick("Quitar", "Remove");
                System.Windows.Automation.AutomationProperties.SetName(x, (UiLang.English ? $"Remove {site}" : $"Quitar {site}"));
                chip.Children.Add(x);
                chips.Children.Add(new Border { Background = new SolidColorBrush(Hover), CornerRadius = new CornerRadius(12), Padding = new Thickness(12, 4, 6, 4), Margin = new Thickness(0, 0, 6, 6), Child = chip });
            }
            if (chips.Children.Count == 0) chips.Children.Add(Spaced(Label(UiLang.Pick("Ningún sitio todavía. Incluye sus subdominios: «netflix.com» cubre «www.netflix.com».", "No sites yet. Subdomains are included."), 12, Muted), 0));
        }
        FillChips();
        sitesCard.Children.Add(chips);
        var addRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var input = new TextBox { Background = new SolidColorBrush(Back), Foreground = new SolidColorBrush(Text), BorderBrush = new SolidColorBrush(Line), Padding = new Thickness(8, 6, 8, 6), CaretBrush = new SolidColorBrush(Text), VerticalContentAlignment = VerticalAlignment.Center };
        var error = Label("", 11, Red);
        void AddSite()
        {
            string site = input.Text.Trim().ToLowerInvariant().Replace("https://", "").Replace("http://", "").TrimEnd('/');
            if (!System.Text.RegularExpressions.Regex.IsMatch(site, @"^([a-z0-9-]+\.)+[a-z]{2,}$")) { error.Text = UiLang.Pick("Escribe solo el dominio, por ejemplo netflix.com", "Enter a domain name only"); return; }
            error.Text = "";
            SaveSites([.. Sites(), site]);
            input.Text = "";
            FillChips();
        }
        var addButton = Flat(Label(UiLang.Pick("Añadir", "Add"), 13, Text), AddSite, Hover, 6, new Thickness(16, 7, 16, 7));
        addButton.Margin = new Thickness(8, 0, 0, 0);
        DockPanel.SetDock(addButton, Dock.Right);
        addRow.Children.Add(addButton);
        addRow.Children.Add(input);
        input.KeyDown += (_, e) => { if (e.Key == System.Windows.Input.Key.Enter) AddSite(); else if (e.Key == System.Windows.Input.Key.Escape) { input.Text = ""; error.Text = ""; } };
        System.Windows.Automation.AutomationProperties.SetName(input, UiLang.Pick("Nuevo sitio para la VPN", "New VPN site"));
        sitesCard.Children.Add(addRow);
        sitesCard.Children.Add(Spaced(error, 4));
        root.Children.Add(CardOf(sitesCard, new Thickness(16, 14, 16, 10)));

        root.Children.Add(Spaced((FrameworkElement)HelpToggle(Guide(
            (UiLang.Pick("Conseguir el .conf", "Get a .conf file"), UiLang.Pick("Descarga una configuración de WireGuard de tu proveedor de VPN. Cuando caduque, arrastra la nueva y listo.", "Download a WireGuard configuration from your provider. Replace it when it expires.")),
            (UiLang.Pick("Seguridad", "Security"), UiLang.Pick("NexS revisa cada archivo y rechaza opciones peligrosas (PostUp y similares). Se guarda cifrado con tu cuenta de Windows y viaja cifrado al móvil.", "NexS checks files and rejects unsafe settings.")),
            (UiLang.Pick("Si cae la VPN", "If the VPN drops"), UiLang.Pick("El móvil la reinicia sola. Mientras, lo elegido para la VPN se corta para que nunca se vea tu IP; el resto sigue normal (en el móvil puedes elegir seguir sin ella).", "Your phone reconnects automatically. Selected traffic pauses unless you allow a direct connection.")),
            (UiLang.Pick("Si cae el Wi-Fi o los datos", "If a network fails"), UiLang.Pick("NexS saca esa red al instante y sigue por la otra; las conexiones se reabren solas. Si caen las dos, se reconecta cuando vuelva internet.", "NexS switches to the available network.")),
            (UiLang.Pick("Servidor sin respuesta", "Server not responding"), UiLang.Pick("Si no contesta en 3 minutos, el móvil muestra «Sin respuesta del servidor»: usa otro servidor de la lista.", "If the server hasn't replied after three minutes, choose another server.")))), 14));
        return root;
    }

    // ── Bienvenida (first run) ──

    private UIElement BuildWelcome()
    {
        var root = new StackPanel { MaxWidth = 640, HorizontalAlignment = HorizontalAlignment.Left };
        root.Children.Add(new Image { Source = LogoImage(), Width = 64, Height = 64, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 16) });
        root.Children.Add(Heading(UiLang.Pick("Bienvenido a NexS", "Welcome to NexS")));
        var intro = Label(UiLang.Pick("Internet del móvil en tu PC con la latencia más baja, y protección contra anuncios, estafas y robo de datos. Así de fácil:", "Use your phone's internet on your PC:"), 14, Muted);
        intro.TextWrapping = TextWrapping.Wrap;
        root.Children.Add(intro);
        int n = 1;
        foreach (string step in new[]
        {
            UiLang.Pick("Instala NexS en tu móvil Android.", "Install NexS on your Android phone."),
            UiLang.Pick("Conecta el cable USB y toca «Permitir» en el móvil. O, sin cable, abre NexS en el móvil y toca esta PC.", "Connect the USB cable and tap Allow on your phone."),
            UiLang.Pick("Listo: NexS conecta solo cada vez, y se reconecta solo si algo falla.", "NexS will reconnect automatically."),
        })
        {
            var row = new DockPanel { Margin = new Thickness(0, 14, 0, 0) };
            var number = new Border { Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = new SolidColorBrush(Green), Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top, Child = new TextBlock { Text = (n++).ToString(), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold } };
            DockPanel.SetDock(number, Dock.Left);
            row.Children.Add(number);
            var text = Label(step, 14, Text);
            text.TextWrapping = TextWrapping.Wrap;
            text.VerticalAlignment = VerticalAlignment.Center;
            row.Children.Add(text);
            root.Children.Add(row);
        }
        root.Children.Add(Section(UiLang.Pick("Tus preferencias", "Your preferences")));
        bool system = host.SystemWide(), start = Prefs.Get("AutoStart", true), notify = Prefs.Notifications;
        root.Children.Add(Switch(UiLang.Pick("Todo el sistema por el teléfono", "Use phone for all apps"), UiLang.Pick("Recomendado. Windows pedirá permiso de administrador una vez.", "Recommended. Windows will request administrator access once."), system, on => system = on));
        root.Children.Add(Switch(UiLang.Pick("Iniciar con Windows", "Start with Windows"), UiLang.Pick("En la bandeja, y se recupera solo si falla", "Start in the tray and recover automatically"), start, on => start = on));
        root.Children.Add(Switch(UiLang.Pick("Avisos", "Notifications"), UiLang.Pick("Solo lo importante: conexión perdida, recuperada o lenta", "Connection changes and slowdowns"), notify, on => notify = on));
        var go = Flat(Label(UiLang.Pick("Empezar", "Start"), 14, WColor.FromRgb(0x10, 0x10, 0x10), FontWeights.SemiBold), () =>
        {
            Prefs.StartWithWindows = start;
            Prefs.Notifications = notify;
            Prefs.WizardDone = true;
            host.SetSystemWide(system);
            Show(Page.Inicio);
        }, Green, 8, new Thickness(32, 11, 32, 11));
        go.HorizontalAlignment = HorizontalAlignment.Left;
        go.Margin = new Thickness(0, 18, 0, 0);
        root.Children.Add(go);
        return root;
    }

    // ── helpers ──

    /// <summary>A thin dark scroll bar that widens a little under the mouse, like Windows 11.</summary>
    /// <summary>A thin Windows 11-style slider: green filled part, grey rest, round thumb.</summary>
    private static Style SliderStyle() => (Style)System.Windows.Markup.XamlReader.Parse("""
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="Slider">
          <Setter Property="Focusable" Value="True"/>
          <Setter Property="Height" Value="20"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="Slider">
                <Grid Background="Transparent">
                  <Track x:Name="PART_Track">
                    <Track.DecreaseRepeatButton>
                      <RepeatButton Command="Slider.DecreaseLarge" Focusable="False">
                        <RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Border Background="Transparent"><Border Height="4" CornerRadius="2" Background="#2ECC71"/></Border></ControlTemplate></RepeatButton.Template>
                      </RepeatButton>
                    </Track.DecreaseRepeatButton>
                    <Track.IncreaseRepeatButton>
                      <RepeatButton Command="Slider.IncreaseLarge" Focusable="False">
                        <RepeatButton.Template><ControlTemplate TargetType="RepeatButton"><Border Background="Transparent"><Border Height="4" CornerRadius="2" Background="#454545"/></Border></ControlTemplate></RepeatButton.Template>
                      </RepeatButton>
                    </Track.IncreaseRepeatButton>
                    <Track.Thumb>
                      <Thumb Width="16" Height="16">
                        <Thumb.Template><ControlTemplate TargetType="Thumb"><Grid><Ellipse Fill="#454545"/><Ellipse Margin="4" Fill="#2ECC71"/></Grid></ControlTemplate></Thumb.Template>
                      </Thumb>
                    </Track.Thumb>
                  </Track>
                </Grid>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """);

    private static Style ScrollBarStyle() => (Style)System.Windows.Markup.XamlReader.Parse("""
        <Style xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
               xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" TargetType="ScrollBar">
          <Setter Property="Width" Value="10"/>
          <Setter Property="Template">
            <Setter.Value>
              <ControlTemplate TargetType="ScrollBar">
                <Grid Background="Transparent">
                  <Track x:Name="PART_Track" IsDirectionReversed="True">
                    <Track.Thumb>
                      <Thumb>
                        <Thumb.Template>
                          <ControlTemplate TargetType="Thumb">
                            <Border x:Name="t" CornerRadius="3" Background="#66FFFFFF" Width="4" Margin="0,2"/>
                            <ControlTemplate.Triggers>
                              <Trigger Property="IsMouseOver" Value="True">
                                <Setter TargetName="t" Property="Width" Value="7"/>
                                <Setter TargetName="t" Property="Background" Value="#AAFFFFFF"/>
                              </Trigger>
                              <Trigger Property="IsDragging" Value="True">
                                <Setter TargetName="t" Property="Background" Value="#2ECC71"/>
                              </Trigger>
                            </ControlTemplate.Triggers>
                          </ControlTemplate>
                        </Thumb.Template>
                      </Thumb>
                    </Track.Thumb>
                  </Track>
                </Grid>
              </ControlTemplate>
            </Setter.Value>
          </Setter>
        </Style>
        """);

    private static TextBlock Heading(string text)
    {
        var heading = Label(text, 28, Text, FontWeights.SemiBold);
        heading.Margin = new Thickness(0, 0, 0, 14);
        return heading;
    }

    private static T Spaced<T>(T element, double top) where T : FrameworkElement
    {
        element.Margin = new Thickness(0, top, 0, 0);
        return element;
    }

    private static Border CardOf(UIElement child, Thickness padding) =>
        new() { Background = new SolidColorBrush(Card), CornerRadius = new CornerRadius(10), Padding = padding, Child = child };

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private void DarkTitleBar()
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        int on = 1, mica = 2;
        DwmSetWindowAttribute(handle, 20, ref on, sizeof(int)); // immersive dark mode
        DwmSetWindowAttribute(handle, 38, ref mica, sizeof(int)); // Mica backdrop where available
    }
}
