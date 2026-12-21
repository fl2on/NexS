namespace NexS;

internal sealed class MetadataCleaner : IDisposable
{
    private readonly ClipboardWatch clipboard = new();
    private readonly ShareMonitor monitor = new();
    internal bool Enabled
    {
        get => Prefs.AutoClean;
        set => Prefs.AutoClean = value;
    }

    private sealed class ClipboardWatch : NativeWindow
    {


        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool AddClipboardFormatListener(IntPtr hwnd);

        internal ClipboardWatch()
        {

            CreateHandle(new CreateParams { Parent = new IntPtr(-3) }); // message-only window
            AddClipboardFormatListener(Handle);
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x031D && Guard.On) // WM_CLIPBOARDUPDATE: a copied link that hides where it goes
            {
                try
                {
                    if (Clipboard.ContainsText())
                    {
                        string copied = Clipboard.GetText();
                        if (Guard.PasteTrap(copied) is { } why) Overlay.Show((UiLang.English ? $"Don't paste this into Windows · {why}" : $"No pegues eso en Windows · {why}"));
                        else LinkCheck.Copied(copied);
                    }
                }
                catch (System.Runtime.InteropServices.ExternalException) { }
            }
            base.WndProc(ref m);
        }
    }

    internal static void Run(string[] files)
    {
        try
        {
            var copies = ShareCopies.Prepare(files);
            ShareMonitor.CopyFiles(copies);
            Overlay.Show((UiLang.English ? $"Photos ready to paste · {copies.Length} copy/copies without camera details" : $"Fotos listas para pegar · {copies.Length} copia(s) sin datos de cámara"), wait:true);
        }
        catch (Exception e) { Overlay.Show((UiLang.English ? $"Couldn't prepare photos · {e.Message}" : $"No se pudieron preparar las fotos · {e.Message}"),wait:true); }
    }

    internal static void InstallSendTo()
    {
        try
        {
            string link = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "NexS · quitar metadatos.lnk");
            if (File.Exists(link)) return;
            var shell = Type.GetTypeFromProgID("WScript.Shell");
            if (shell == null) return;
            dynamic wsh = Activator.CreateInstance(shell)!;
            dynamic shortcut = wsh.CreateShortcut(link);
            shortcut.TargetPath = Application.ExecutablePath;
            shortcut.Arguments = "--clean";
            shortcut.Save();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { }
    }

    /// <summary>JPEG, lossless: drops EXIF, XMP, IPTC and comments, keeps the pixels untouched, the color
    /// profile and the orientation (rewritten as a tiny EXIF with only that tag).</summary>
    internal static byte[] CleanJpeg(byte[] jpg)
    {
        using var output = new MemoryStream();
        output.Write(jpg, 0, 2);
        int position = 2, orientation = 1;
        bool scanned = false;
        var kept = new List<(int Start, int Length)>();
        while (position + 4 <= jpg.Length && jpg[position] == 0xFF)
        {
            byte marker = jpg[position + 1];
            if (marker == 0xD9) break;
            if (marker == 0xFF) { position++; continue; }
            int length = (jpg[position + 2] << 8) | jpg[position + 3];
            if (length < 2 || position + 2 + length > jpg.Length) throw new ArgumentException("broken JPEG");
            int body = position + 4, size = length - 2;
            bool exif = marker == 0xE1 && size > 6 && jpg[body] == 'E' && jpg[body + 1] == 'x' && jpg[body + 2] == 'i' && jpg[body + 3] == 'f';
            if (exif) orientation = ReadOrientation(jpg, body + 6, size - 6);
            bool icc = marker == 0xE2 && size > 11 && System.Text.Encoding.ASCII.GetString(jpg, body, 11) == "ICC_PROFILE";
            bool drop = marker is >= 0xE1 and <= 0xEF && !icc || marker == 0xFE; // APP1..APP15 (not ICC, not Adobe), COM
            if (marker == 0xEE) drop = false; // Adobe color transform
            if (!drop) kept.Add((position, length + 2));
            position += length + 2;
            if (marker != 0xDA) continue;
            scanned = true;
            int scan = position;
            while (position + 1 < jpg.Length)
            {
                if (jpg[position] != 0xFF) { position++; continue; }
                if (jpg[position+1] is 0 or >= 0xD0 and <= 0xD7) { position += 2; continue; }
                break;
            }
            kept.Add((scan, position-scan));
        }
        if (!scanned || position+1 >= jpg.Length || jpg[position] != 255 || jpg[position+1] != 217)
            throw new InvalidDataException(UiLang.Pick("JPEG incompleto", "Incomplete JPEG"));
        if (orientation is > 1 and <= 8)
        {
            byte[] tiff = [(byte)'I', (byte)'I', 42, 0, 8, 0, 0, 0, 1, 0, 0x12, 0x01, 3, 0, 1, 0, 0, 0, (byte)orientation, 0, 0, 0, 0, 0, 0, 0];
            int length = 2 + 6 + tiff.Length;
            output.Write([0xFF, 0xE1, (byte)(length >> 8), (byte)length, (byte)'E', (byte)'x', (byte)'i', (byte)'f', 0, 0]);
            output.Write(tiff);
        }
        foreach (var (start, length) in kept) output.Write(jpg, start, length);
        output.Write(jpg, position, 2);
        return output.ToArray();
    }

    private static int ReadOrientation(byte[] b, int tiff, int size)
    {
        if (size < 8) return 1;
        bool little = b[tiff] == 'I';
        int U16(int at) => little ? b[at] | b[at + 1] << 8 : b[at] << 8 | b[at + 1];
        int ifd = little ? b[tiff + 4] | b[tiff + 5] << 8 | b[tiff + 6] << 16 | b[tiff + 7] << 24 : b[tiff + 4] << 24 | b[tiff + 5] << 16 | b[tiff + 6] << 8 | b[tiff + 7];
        if (ifd < 8 || ifd > size - 2) return 1;
        int count = U16(tiff + ifd);
        for (int i = 0; i < count && ifd + 2 + i * 12 + 12 <= size; i++)
        {
            int entry = tiff + ifd + 2 + i * 12;
            if (U16(entry) == 0x0112) return U16(entry + 8);
        }
        return 1;
    }

    /// <summary>PNG, lossless: keeps only the chunks that draw the image.</summary>
    internal static byte[] CleanPng(byte[] png)
    {
        var keep = new HashSet<string> { "IHDR", "PLTE", "IDAT", "IEND", "tRNS", "gAMA", "cHRM", "sRGB", "iCCP", "sBIT", "bKGD", "pHYs", "acTL", "fcTL", "fdAT" };
        using var output = new MemoryStream();
        output.Write(png, 0, 8);
        int position = 8;
        while (position + 12 <= png.Length)
        {
            int length = (png[position] << 24) | (png[position + 1] << 16) | (png[position + 2] << 8) | png[position + 3];
            string type = System.Text.Encoding.ASCII.GetString(png, position + 4, 4);
            int total = 12 + length;
            if (length < 0 || length > png.Length - position - 12) throw new ArgumentException("broken PNG");
            if (keep.Contains(type)) output.Write(png, position, total);
            position += total;
            if (type == "IEND" && length == 0) return output.ToArray();
        }
        throw new ArgumentException(UiLang.Pick("PNG incompleto", "Incomplete PNG"));
    }

    public void Dispose()
    {
        clipboard.DestroyHandle();
        monitor.Dispose();
    }
}

/// <summary>
/// A small notice in the bottom-right corner: rounded card, colored icon, a title and a detail line.
/// Slides in, stays ~4 s (longer for warnings), fades away; hovering keeps it. Never takes focus.
/// «Title · detail» or «Title: detail» are split in two lines; long names end in «…».
/// </summary>
internal sealed class Overlay : Form
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private readonly string text;

    private Overlay(string text, string button, Action? action)
    {
        this.text = text;
        bool approval = text.StartsWith(UiLang.Pick("Abierto con tu permiso", "Opened with your permission"));
        bool warning = !approval && !text.StartsWith(UiLang.Pick("Abierto sin alertas", "Opened without alerts")) && !text.StartsWith(UiLang.Pick("Copia segura abierta", "Safe copy opened")) && (text.Contains(UiLang.Pick("apartó", "quarantined")) || text.Contains(UiLang.Pick("bloque", "block")) || (text.StartsWith("No ") || text.StartsWith("Couldn't")) || text.Contains(UiLang.Pick("peligro", "danger")) || text.StartsWith(UiLang.Pick("Cuidado", "Warning")) || text.StartsWith(UiLang.Pick("Posible", "Possible")) || text.StartsWith(UiLang.Pick("Tu VPN no", "Your VPN isn't")) || text.Contains(UiLang.Pick("no puede", "cannot")));
        int cut = text.IndexOf(" · ") is >= 0 and var dot ? dot : text.IndexOf(": ");
        string title = cut > 0 ? text[..cut] : text, detail = cut > 0 ? text[(cut + (text[cut] == ':' ? 2 : 3))..] : "";
        Color accent = approval ? Color.FromArgb(100, 180, 255) : warning ? Color.FromArgb(255, 99, 82) : Color.FromArgb(46, 204, 113);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.FromArgb(32, 32, 32);
        // Pixels scaled to the screen (150 % on a laptop): fonts in points grow by themselves, the boxes must too.
        float k;
        using (var screen = Graphics.FromHwnd(IntPtr.Zero)) k = screen.DpiX / 96f;
        int S(double v) => (int)Math.Round(v * k);
        int right = button.Length > 0 ? S(116) : S(44);
        bool multiline = detail.Contains('\n');
        int width = multiline ? Math.Min(S(500), Screen.PrimaryScreen!.WorkingArea.Width - S(32)) : S(420);
        int textWidth = width - S(62) - right;
        int detailHeight = S(22);
        if (multiline)
        {
            using var font = new Font("Segoe UI", 9.5f);
            var measured = TextRenderer.MeasureText(detail, font, new Size(textWidth - S(6), int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.TextBoxControl);
            detailHeight = Math.Clamp(measured.Height + S(6), S(22), S(240));
        }
        Size = new Size(width, detail.Length > 0 ? S(58) + detailHeight : S(60));
        var close = new Label
        {
            Text = "\uE711", Font = new Font("Segoe Fluent Icons", 8f), ForeColor = Color.FromArgb(160, 160, 160), TextAlign = ContentAlignment.MiddleCenter,
            Cursor = Cursors.Hand, Bounds = new Rectangle(Width - S(34), S(8), S(24), S(24)), AccessibleName = UiLang.Pick("Cerrar aviso", "Dismiss"), AccessibleRole = AccessibleRole.PushButton,
        };
        close.MouseEnter += (_, _) => close.ForeColor = Color.White;
        close.MouseLeave += (_, _) => close.ForeColor = Color.FromArgb(160, 160, 160);
        close.Click += (_, _) => Close();
        Controls.Add(close);
        Opacity = 0;
        var badge = new Label
        {
            Text = approval ? "\uE946" : warning ? "\uE7BA" : "\uE73E", Font = new Font("Segoe Fluent Icons", 13f), ForeColor = accent, TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.FromArgb(accent.R / 5 + 26, accent.G / 5 + 26, accent.B / 5 + 26), Bounds = new Rectangle(S(14), (Height - S(36)) / 2, S(36), S(36)),
        };
        badge.Region = Region.FromHrgn(CreateRoundRectRgn(0, 0, S(37), S(37), S(12), S(12)));
        Controls.Add(badge);
        Controls.Add(new Label
        {
            Text = title, AutoEllipsis = true, ForeColor = Color.FromArgb(243, 243, 243), Font = new Font("Segoe UI Semibold", 10.5f),
            Bounds = new Rectangle(S(62), S(detail.Length > 0 ? 13 : 17), Width - S(62) - right, S(24)),
        });
        if (detail.Length > 0)
            Controls.Add(new Label
            {
                Text = detail, UseMnemonic = false, AutoEllipsis = true, ForeColor = Color.FromArgb(170, 170, 170), Font = new Font("Segoe UI", 9.5f),
                Bounds = new Rectangle(S(62), S(39), textWidth, detailHeight),
            });
        if (button.Length > 0 && action != null)
        {
            var go = new Label
            {
                Text = button, TextAlign = ContentAlignment.MiddleCenter, ForeColor = Color.FromArgb(16, 16, 16), BackColor = accent, Cursor = Cursors.Hand,
                Font = new Font("Segoe UI Semibold", 9.5f), Bounds = new Rectangle(Width - S(106), (Height - S(30)) / 2, S(62), S(30)), AccessibleName = button,
                AccessibleRole = AccessibleRole.PushButton,
            };
            go.Region = Region.FromHrgn(CreateRoundRectRgn(0, 0, S(63), S(31), S(10), S(10)));
            go.Click += (_, _) => { action(); Close(); };
            Controls.Add(go);
        }
        // Time left: a thin line in the accent color that shrinks until the notice goes away.
        var timeLeft = new Panel { BackColor = accent, Bounds = new Rectangle(0, Height - S(3), Width, S(3)) };
        Controls.Add(timeLeft);
        foreach (Control c in Controls) c.Click += (_, _) => { if (c is not Label { Cursor: var k } || k != Cursors.Hand) Close(); }; // a click anywhere else dismisses it
        var area = Screen.PrimaryScreen!.WorkingArea;
        int x = area.Right - Width - S(16), y = area.Bottom - Height - S(16) - open.Sum(o => o.Height + S(8)); // stacked, never on top of each other
        open.Add(this);
        FormClosed += (_, _) => open.Remove(this);
        int slide = S(12);
        Location = new Point(x, y + slide);
        HandleCreated += (_, _) =>
        {
            int round = 2, border = ColorTranslator.ToWin32(Color.FromArgb(58, 58, 58));
            DwmSetWindowAttribute(Handle, 33, ref round, 4);  // Windows 11 rounded corners
            DwmSetWindowAttribute(Handle, 34, ref border, 4); // thin border
        };
        var life = new System.Windows.Forms.Timer { Interval = 16 };
        int ticks = 0, stay = multiline && warning ? 750 : warning || text.StartsWith(UiLang.Pick("Enlace", "Link")) || text.StartsWith(UiLang.Pick("Cuidado", "Warning")) ? 420 : 250; // ~7 s / ~4 s
        life.Tick += (_, _) =>
        {
            bool hover = Bounds.Contains(Cursor.Position);
            ticks++;
            if (ticks <= 12) { Opacity = 1 - Math.Pow(1 - ticks / 12.0, 3); Top = y + slide - (int)(slide * (1 - Math.Pow(1 - ticks / 12.0, 3))); } // ease-out slide in
            if (hover) ticks = Math.Min(ticks, stay); // reading it: it waits
            else if (ticks > stay) Opacity -= 0.06;   // then fades out
            timeLeft.Width = Math.Max(0, (int)(Width * (1 - (double)Math.Min(ticks, stay) / stay)));
            if (ticks > stay && Opacity <= 0.05) { life.Dispose(); Close(); }
        };
        Shown += (_, _) => life.Start();
    }

    private static readonly List<Overlay> open = [];

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int width, int height);

    protected override bool ShowWithoutActivation => true; // never steals focus from what you're doing

    protected override CreateParams CreateParams
    {
        get
        {
            var p = base.CreateParams;
            p.ExStyle |= 0x08000000 | 0x80; // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
            return p;
        }
    }

    // Which notices you want (Privacidad › Avisos). Errors about something you asked for always show.
    // grouped by how the text starts; a kind parameter on Show if the texts ever drift.
    internal static bool Wanted(string text) =>
        text.StartsWith(UiLang.Pick("No se pudo", "Couldn't")) || text.StartsWith(UiLang.Pick("NexS no lo abrió", "NexS didn't open it")) ? true
        : text.StartsWith(UiLang.Pick("Abierto sin alertas", "Opened without alerts")) || text.StartsWith(UiLang.Pick("Abierto con tu permiso", "Opened with your permission")) || text.StartsWith(UiLang.Pick("Copia segura abierta", "Safe copy opened"))
            ? Prefs.Get("AvisoApertura", true)
        : text.StartsWith(UiLang.Pick("Este enlace", "This link")) || text.StartsWith(UiLang.Pick("Enlace real", "Destination link")) || text.StartsWith(UiLang.Pick("Acortador", "Shortener")) ? Prefs.Get("AvisoEnlaces", true)
        : text.StartsWith(UiLang.Pick("Fotos listas", "Photos ready")) || text.StartsWith(UiLang.Pick("Metadatos", "Metadata")) || text.StartsWith(UiLang.Pick("Esas fotos", "These photos")) || text.StartsWith(UiLang.Pick("Documento seguro", "Safe document"))
          || text.StartsWith(UiLang.Pick("Abierto de forma segura", "Opened safely")) || text.StartsWith(UiLang.Pick("Preparando", "Preparing")) ? Prefs.Get("AvisoArchivos", true)
        : Prefs.Get("AvisoPeligro", true); // dangerous links, paste traps, stealers, VPN down

    internal static void Show(string text, bool wait = false, string button = "", Action? action = null)
    {
        if (!Wanted(text)) return;
        // The same notice twice shows once; never more than three at a time (the oldest leaves).
        if (open.Any(o => o.text == text)) return;
        if (open.Count >= 3) open[0].Close();
        var overlay = new Overlay(text, button, action);
        if (wait) Application.Run(overlay);
        else overlay.Show();
    }
}
