using System.Security.Cryptography;
using System.Text.Json;

namespace NexS;

/// <summary>
/// «Open it or not?» for a dangerous or doubtful file, in NexS's own look: why, what VirusTotal's
/// antivirus call it, signature, where it came from. «No abrirlo» is the default (Enter or Esc, or the X).
/// Your «abrir» is remembered by the file's SHA-256: the same file never asks again (an altered copy does).
/// </summary>
internal sealed class Decision : Form
{
    private static readonly string File_ = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS", "decisiones.json");

    internal static string Hash(string path)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var stream = File.OpenRead(path);
                return Convert.ToHexStringLower(SHA256.HashData(stream));
            }
            catch (IOException e) when (attempt < 5 && (e.HResult & 0xffff) is 32 or 33)
            {
                Thread.Sleep(100 << attempt);
            }
        }
    }

    /// <summary>When you said «abrir» to this exact file before, or null.</summary>
    internal static DateTime? Allowed(string hash)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(File_))?.GetValueOrDefault(hash) is { Ticks: > 0 } at ? at : null; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    private static readonly string Never_ = Path.Combine(Path.GetDirectoryName(File_)!, "decisiones-no.json");

    /// <summary>When you said «no abrir, no volver a preguntar» to this exact file, or null.</summary>
    internal static DateTime? Refused(string hash) => Read(Never_).GetValueOrDefault(hash) is { Ticks: > 0 } at ? at : null;

    private static Dictionary<string, DateTime> Read(string file)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(file)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    private static void Remember(string file, string hash)
    {
        var all = Read(file);
        all[hash] = DateTime.Now;
        try { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, JsonSerializer.Serialize(all)); }
        catch (IOException) { }
    }

    private static void Allow(string hash) => Remember(File_, hash);

    /// <summary>True to open. Remembers it when you open.</summary>
    internal static bool Ask(string path, string hash, string why, bool bad, (int Malicious, int Engines)? remote)
    {
        using var form = new Decision(path, hash, why, bad, remote);
        form.ShowDialog();
        if (form.open) Allow(hash);
        else if (form.quiet) Remember(Never_, hash);
        return form.open;
    }

    private bool open, quiet;

    private Decision(string path, string hash, string why, bool bad, (int Malicious, int Engines)? remote)
    {
        string name = Path.GetFileName(path);
        float k;
        using (var screen = Graphics.FromHwnd(IntPtr.Zero)) k = screen.DpiX / 96f;
        int S(double v) => (int)Math.Round(v * k);
        Color accent = bad ? Color.FromArgb(255, 99, 82) : Color.FromArgb(255, 185, 70);

        // The details: everything NexS knows, one line each.
        var lines = new List<(string Label, string Value)> { (UiLang.Pick("Por qué", "Why"), char.ToUpper(why[0]) + why[1..]) };
        if (remote is { } r && !why.StartsWith($"{r.Malicious} " + UiLang.Pick("de", "of"))) lines.Add(("VirusTotal", (UiLang.English ? $"{r.Malicious} of {r.Engines} security engines flagged it" : $"{r.Malicious} de {r.Engines} antivirus lo marcan")));
        if (VirusTotal.Names("files/" + hash) is { Length: > 0 } names)
            for (int n = 0; n < Math.Min(4, names.Length); n++) lines.Add((n == 0 ? UiLang.Pick("Lo llaman", "Detected as") : "", names[n]));
        if (Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".dll" or ".msi" or ".scr")
            lines.Add((UiLang.Pick("Firma", "Signature"), Guard.Signature(path) switch { Guard.Signed.Valid => UiLang.Pick("válida", "valid"), Guard.Signed.Broken => UiLang.Pick("falsa o alterada", "invalid or altered"), _ => UiLang.Pick("ninguna (no se sabe quién lo hizo)", "none (unknown publisher)") }));
        if (Guard.Packed(path) is { } packed && packed != why) lines.Add((UiLang.Pick("Código", "Code"), packed));
        try
        {
            // Where the browser downloaded it from (Windows keeps it next to the file).
            string zone = File.ReadAllText(path + ":Zone.Identifier");
            if (System.Text.RegularExpressions.Regex.Match(zone, @"HostUrl=(\S+)") is { Success: true } url && Uri.TryCreate(url.Groups[1].Value, UriKind.Absolute, out var from) && from.Scheme is "http" or "https")
                lines.Add((UiLang.Pick("Bajado de", "Downloaded from"), from.Host));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
        lines.Add((UiLang.Pick("Tamaño", "Size"), new FileInfo(path).Length switch { < 1 << 20 and var b => $"{b >> 10} KB", var b => $"{b / 1048576.0:0.#} MB" }));

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        ShowInTaskbar = true;
        Text = "NexS · " + name;
        BackColor = Color.FromArgb(32, 32, 32);
        KeyPreview = true;
        int width = S(460), row = S(22), top = S(76);
        Size = new Size(width, top + lines.Count * row + S(108));

        var badge = new Label
        {
            Text = bad ? "\uE7BA" : "\uE946", Font = new Font("Segoe Fluent Icons", 15f), ForeColor = accent, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.FromArgb(accent.R / 5 + 26, accent.G / 5 + 26, accent.B / 5 + 26), Bounds = new Rectangle(S(18), S(18), S(42), S(42)),
        };
        badge.Region = Region.FromHrgn(Round(S(43), S(43), S(14)));
        Controls.Add(badge);
        Controls.Add(new Label
        {
            Text = bad ? UiLang.Pick("Este archivo es peligroso", "This file is dangerous") : UiLang.Pick("Piénsalo antes de abrirlo", "Think about it before you open it."), ForeColor = Color.FromArgb(243, 243, 243), Font = new Font("Segoe UI Semibold", 12f),
            Bounds = new Rectangle(S(74), S(16), width - S(120), S(26)),
        });
        Controls.Add(new Label
        {
            Text = name, AutoEllipsis = true, ForeColor = Color.FromArgb(170, 170, 170), Font = new Font("Segoe UI", 9.5f),
            Bounds = new Rectangle(S(74), S(42), width - S(120), S(20)),
        });
        var close = new Label
        {
            Text = "\uE711", Font = new Font("Segoe Fluent Icons", 8f), ForeColor = Color.FromArgb(160, 160, 160), TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Hand, Bounds = new Rectangle(width - S(38), S(10), S(26), S(26)), AccessibleName = UiLang.Pick("Cerrar (no abrirlo)", "Close (keep file closed)"), AccessibleRole = AccessibleRole.PushButton,
        };
        close.MouseEnter += (_, _) => close.ForeColor = Color.White;
        close.MouseLeave += (_, _) => close.ForeColor = Color.FromArgb(160, 160, 160);
        close.Click += (_, _) => Close();
        Controls.Add(close);

        for (int i = 0; i < lines.Count; i++)
        {
            Controls.Add(new Label { Text = lines[i].Label, ForeColor = Color.FromArgb(140, 140, 140), Font = new Font("Segoe UI", 9f), Bounds = new Rectangle(S(20), top + i * row, S(80), row) });
            Controls.Add(new Label { Text = lines[i].Value, AutoEllipsis = true, ForeColor = Color.FromArgb(225, 225, 225), Font = new Font("Segoe UI", 9f), Bounds = new Rectangle(S(104), top + i * row, width - S(124), row) });
        }

        Label Button(string text, bool main, int x, int w)
        {
            var b = new Label
            {
                Text = text, TextAlign = ContentAlignment.MiddleCenter, Cursor = Cursors.Hand, Font = new Font("Segoe UI Semibold", 9.5f),
                ForeColor = main ? Color.FromArgb(16, 16, 16) : Color.FromArgb(225, 225, 225), BackColor = main ? accent : Color.FromArgb(52, 52, 52),
                Bounds = new Rectangle(x, Height - S(54), w, S(34)), AccessibleName = text, AccessibleRole = AccessibleRole.PushButton,
            };
            b.Region = Region.FromHrgn(Round(w + 1, S(35), S(10)));
            Controls.Add(b);
            return b;
        }
        Button(UiLang.Pick("No abrirlo", "Keep closed"), true, width - S(140), S(120)).Click += (_, _) => Close();
        Button(UiLang.Pick("Abrirlo de todos modos", "Open anyway"), false, width - S(330), S(180)).Click += (_, _) => { open = true; Close(); };
        // «No volver a mostrar»: a «no» is remembered too, and that file is kept closed without asking.
        var never = new CheckBox
        {
            Text = UiLang.Pick("No volver a preguntar por este archivo", "Remember my choice for this file"), ForeColor = Color.FromArgb(170, 170, 170), Font = new Font("Segoe UI", 8.5f),
            Bounds = new Rectangle(S(20), Height - S(86), S(260), S(24)), FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
        };
        never.CheckedChanged += (_, _) => quiet = never.Checked;
        Controls.Add(never);
        var report = new Label
        {
            Text = UiLang.Pick("Ver informe en VirusTotal ›", "View report on VirusTotal ›"), ForeColor = Color.FromArgb(96, 165, 250), Font = new Font("Segoe UI", 8.5f), Cursor = Cursors.Hand,
            TextAlign = ContentAlignment.MiddleRight, Bounds = new Rectangle(width - S(190), Height - S(86), S(170), S(24)),
            AccessibleName = UiLang.Pick("Ver en VirusTotal", "View on VirusTotal"), AccessibleRole = AccessibleRole.Link,
        };
        report.Click += (_, _) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo($"https://www.virustotal.com/gui/file/{hash}") { UseShellExecute = true });
        Controls.Add(report);
        KeyDown += (_, e) => { if (e.KeyCode is Keys.Escape or Keys.Enter) Close(); };
        // Drag it anywhere by its background or texts (buttons and the X keep their click).
        void Drag(object? _, MouseEventArgs e) { if (e.Button == MouseButtons.Left) { ReleaseCapture(); SendMessage(Handle, 0xA1 /* WM_NCLBUTTONDOWN */, 2 /* HTCAPTION */, 0); } }
        MouseDown += Drag;
        foreach (Control c in Controls) if (c.Cursor != Cursors.Hand) c.MouseDown += Drag;
        HandleCreated += (_, _) =>
        {
            int round = 2, border = ColorTranslator.ToWin32(accent);
            DwmSetWindowAttribute(Handle, 33, ref round, 4);
            DwmSetWindowAttribute(Handle, 34, ref border, 4);
        };
        // A short fade in, like the other notices.
        Opacity = 0;
        var fade = new System.Windows.Forms.Timer { Interval = 16 };
        fade.Tick += (_, _) => { Opacity = Math.Min(1, Opacity + 0.12); if (Opacity >= 1) fade.Dispose(); };
        Shown += (_, _) => { fade.Start(); Activate(); };
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hwnd, int msg, int wParam, int lParam);

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    private static IntPtr Round(int w, int h, int r) => CreateRoundRectRgn(0, 0, w, h, r, r);
}
