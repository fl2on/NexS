using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;

namespace NexS;

internal sealed class UsbLinkForm : Form
{
    private static readonly Color Accent = Color.FromArgb(0, 255, 136), Warn = Color.FromArgb(255, 208, 0), Bad = Color.FromArgb(255, 59, 59);
    private readonly TextBox code = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true, AccessibleName = UiLang.Pick("Código de enlace", "Pairing code"), PlaceholderText = UiLang.Pick("Pega aquí el código de Android", "Enter the Android code here") };
    private readonly Label status = new() { AutoSize = true, ForeColor = Color.FromArgb(47, 71, 85), Text = UiLang.Pick("Esperando el código del teléfono.", "Waiting for phone code.") };
    private readonly Button toggle = new() { Text = UiLang.Pick("Conectar", "Connect"), AutoSize = true, BackColor = Accent, ForeColor = Color.Black, FlatStyle = FlatStyle.Flat };
    private readonly Button verify = new() { Text = UiLang.Pick("Medir enlace", "Measuring link"), AutoSize = true, Enabled = false };
    private readonly Button copy = new() { Text = UiLang.Pick("Copiar proxy", "Copy proxy"), AutoSize = true, Enabled = false };
    private readonly ToolStripMenuItem trayAction = new(UiLang.Pick("Conectar Android", "Connect Android"));
    private readonly ToolStripMenuItem trayStatus = new("NexS") { Enabled = false };
    private readonly NotifyIcon tray;
    private readonly System.Windows.Forms.Timer monitor = new() { Interval = 15000 };
    private Link? link;
    private bool busy;
    private bool checking;
    private int failures;
    private readonly System.Windows.Forms.Timer ticker = new() { Interval = 1000 };
    private readonly TableLayoutPanel metrics = new() { AutoSize = true, ColumnCount = 2, Dock = DockStyle.Fill };
    private readonly Label[] readings = new Label[4];
    private long lastReceived, lastSent, lastTick;
    private readonly SystemMode systemMode = new();
    private readonly System.Windows.Forms.Timer usbWatch = new() { Interval = 2000 };
    private bool usbBusy, usbBlockedShown;
    private DateTime? busySince;
    private DateTime phoneVersionSeen;
    private System.Security.Cryptography.RSA? adbKey;

    // USB: the cable is enough. Our ADB client opens NexS on the phone in USB mode,
    // reads the link code from its loopback and connects, with no tethering settings and no taps.
    private async Task WatchUsbAsync()
    {
        // Already linked by cable and a newer phone app was built: install it now over the same link
        // (the phone app restarts and the link comes back by itself), not only on the next plug-in.
        if (link?.Usb is { } linked && !usbBusy)
        {
            string versionFile = Path.Combine(AppContext.BaseDirectory, "NexS-Android.version");
            var stamp = File.Exists(versionFile) ? File.GetLastWriteTimeUtc(versionFile) : default;
            if (stamp != phoneVersionSeen)
            {
                phoneVersionSeen = stamp;
                usbBusy = true;
                try
                {
                    if (!await UpdatePhoneAppAsync(linked)) return;
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await linked.ShellAsync($"am start -n com.nexs.link/.MainActivity --ez usb true", timeout.Token);
                }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
                finally { usbBusy = false; }
            }
        }
        // Linked another way (Wi-Fi Direct…) with the cable plugged in only to charge: once per plug-in,
        // read the phone's radio state and errors, and install a newer phone app (it reopens by itself).
        if (link is { Usb: null } && !usbBusy && !busy)
        {
            var side = AdbDevice.Paths();
            var built = File.GetLastWriteTimeUtc(Path.Combine(AppContext.BaseDirectory, "NexS-Android.version"));
            if (side.Count == 0) sideChecked = false;
            else if (!sideChecked || built != sideBuilt) // plugged in, or a newer phone app was built since
            {
                sideChecked = true;
                sideBuilt = built;
                usbBusy = true;
                try
                {
                    using var phone = AdbDevice.OpenDevice(side[0]);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
                    adbKey ??= AdbDevice.LoadKey();
                    await phone.ConnectAsync(adbKey, () => { }, timeout.Token);
                    await SavePhoneDiagnosticsAsync(phone, timeout.Token);
                    await phone.ShellAsync($"echo {PairingId} > {PhoneFolder}/pc.txt", timeout.Token);
                    if (await UpdatePhoneAppAsync(phone))
                        await phone.ShellAsync($"am start -n com.nexs.link/.MainActivity", timeout.Token);
                }
                catch (Exception) { } // only extras: the link in use is never touched
                finally { usbBusy = false; }
            }
        }
        if (link == null && DateTime.Now < joinUntil && DateTime.Now >= nextJoin)
        {
            nextJoin = DateTime.Now.AddSeconds(3);
            _ = Task.Run(DirectWifi.Join); // ignored when the Wi-Fi is already connected
        }
        if (usbBusy || busy || link != null) return;
        var paths = AdbDevice.Paths();
        if (paths.Count == 0) { usbBlockedShown = false; usbParked = pcParked = false; return; } // unplugged: next plug connects
        if (pcParked) return; // you disconnected here: nothing reconnects until you press Conectar or replug
        // Turned off on the phone: don't reopen NexS there. Only look, every 10 s, whether the phone
        // is waiting again (you tapped «Cable USB» there).
        if (usbParked && DateTime.Now < nextParkedLook) return;
        nextParkedLook = DateTime.Now.AddSeconds(10);
        usbBusy = true;
        AdbDevice? device = null;
        try
        {
            try { device = AdbDevice.OpenDevice(paths[0]); busySince = null; }
            catch (IOException error)
            {
                // Once, then silent retries: right after NexS restarts, the old copy can hold the USB for a few
                // seconds, so wait 20 s before saying anything, and never more than once every 30 min.
                status.Text = UiLang.Pick("El USB del móvil está ocupado. Reintentando…", "Phone USB connection busy…");
                busySince ??= DateTime.Now;
                string mark = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS", "usb-ocupado");
                if (!usbBlockedShown && DateTime.Now - busySince > TimeSpan.FromSeconds(20) && (!File.Exists(mark) || File.GetLastWriteTime(mark) < DateTime.Now.AddMinutes(-30)))
                {
                    Notify(UiLang.Pick("NexS · El USB del móvil está ocupado", "NexS · USB connection busy"), error.Message + UiLang.Pick(" Ciérrala para usar el cable con NexS. NexS reintenta solo.", " Close the other app. NexS will try again."), ToolTipIcon.Warning);
                    try { File.WriteAllText(mark, ""); } catch (IOException) { }
                    usbBlockedShown = true;
                }
                return;
            }
            adbKey ??= AdbDevice.LoadKey();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            if (!usbParked) status.Text = UiLang.Pick("Móvil detectado por USB…", "Phone detected via USB…"); // parked: the cable only charges, keep saying so
            await device.ConnectAsync(adbKey, () => BeginInvoke(() =>
            {
                status.Text = UiLang.Pick("Toca «Permitir» en el aviso del móvil…", "Tap Allow on your phone…");
                Notify(UiLang.Pick("NexS · Permite la conexión USB en tu móvil", "NexS · Allow USB access"), UiLang.Pick("Toca «Permitir» en el aviso de depuración USB y marca «Permitir siempre desde este ordenador».", "Tap Allow in the USB debugging prompt on your phone."));
            }), timeout.Token);
            if ((await device.ShellAsync("pm path com.nexs.link", timeout.Token)).Trim().Length == 0)
            {
                status.Text = UiLang.Pick("Instala NexS en el móvil para usar el cable.", "Install NexS on your phone to connect via USB.");
                Notify(UiLang.Pick("NexS · Falta la app en el móvil", "NexS · Android app missing"), UiLang.Pick("Instala NexS-Android.apk en el móvil y vuelve a conectar el cable.", "Install NexS-Android.apk and reconnect the cable."), ToolTipIcon.Warning);
                return;
            }
            if (await UpdatePhoneAppAsync(device)) // the update closed the app: reopen it so its network comes back
                await device.ShellAsync("am start -n com.nexs.link/.MainActivity", timeout.Token);
            await SavePhoneDiagnosticsAsync(device, timeout.Token);
            // Another way chosen on the phone (Wi-Fi Direct…): the cable only charges. Say so at once instead
            // of trying USB for 12 s, and leave the phone alone.
            string chosen = (await device.ShellAsync($"cat {PhoneFolder}/mode.txt 2>/dev/null", timeout.Token)).Trim();
            if (chosen.Length > 0 && chosen != "usb")
            {
                status.Text = chosen == "direct" ? UiLang.Pick("Cable solo cargando · conectando por Wi-Fi Direct…", "Charging only · Connecting via Wi-Fi…") : UiLang.Pick("Cable solo cargando · el móvil usa otra forma de conectar.", "Charging only · Another connection is active.");
                if (chosen == "direct" && !usbParked) joinUntil = DateTime.Now.AddSeconds(90);
                usbParked = true;
                return;
            }
            if (!usbParked) await device.ShellAsync($"am start -n com.nexs.link/.MainActivity --ez usb true", timeout.Token);
            string? text = null;
            for (int attempt = 0; attempt < (usbParked ? 1 : 24) && text == null; attempt++)
            {
                try
                {
                    // The phone puts the link code in its app folder: the shell over the cable can read it, other
                    // apps on the phone can't. Our key goes next to it, so the phone knows this PC by itself.
                    await device.ShellAsync($"echo {PairingId} > {PhoneFolder}/pc.txt", timeout.Token);
                    string found = (await device.ShellAsync($"cat {PhoneFolder}/link.txt 2>/dev/null", timeout.Token)).Trim();
                    if (found.Contains('/')) text = found;
                    else await Task.Delay(500, timeout.Token);
                }
                catch (IOException) { await Task.Delay(500, timeout.Token); }
            }
            if (text == null || Link.FromUsb(device, text) is not { } candidate)
            {
                if (!usbParked) status.Text = UiLang.Pick("Cable conectado, en pausa. Toca «Cable USB» en el móvil o «Conectar» aquí.", "USB paused. Tap USB cable on your phone to resume.");
                usbParked = true; // the phone said no (turned off there): wait for you, don't insist
                return;
            }
            await ToggleAsync(prepared: candidate);
            if (link != candidate) // a code left from an earlier run: drop it so the next try waits for a fresh one
                try { await device.ShellAsync($"rm -f {PhoneFolder}/link.txt", timeout.Token); } catch (Exception) { }
            if (link == candidate)
            {
                device = null; // the link owns it now
                using var preferences = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\NexS");
                preferences.SetValue("PhoneFingerprint", text.Trim().Split('/')[1]); // the cable is the trust
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or System.Security.Cryptography.CryptographicException) { }
        finally
        {
            device?.Dispose();
            usbBusy = false;
            UpdateControls();
        }
    }
    private readonly CheckBox systemWide = new() { Text = UiLang.Pick("Todas las apps, juegos y llamadas por el teléfono", "All apps, games and calls via phone"), AutoSize = true, Checked = Prefs.SystemWide };
    private string transport = UiLang.Pick("red local", "Local network");
    private long nextMilestone = 1L << 30;
    private int slowChecks;
    private bool lostNotified;

    // Windows 10/11 render these as modern toasts in the notification center.
    private Icon? trafficIcon;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    private MetadataCleaner? cleaner;
    private List<FileSystemWatcher> safeDocs = [], guards = [];

    private MainWindow? window;

    private void OpenDashboard() => OpenMain(MainWindow.Page.Proteccion);

    /// <summary>Opens (or brings forward) the WPF window on a page.</summary>
    private void OpenMain(MainWindow.Page page)
    {
        if (window is { IsLoaded: true })
        {
            window.Show(page);
            if (window.WindowState == System.Windows.WindowState.Minimized) window.WindowState = System.Windows.WindowState.Normal;
            window.Activate();
            return;
        }
        window = new MainWindow(new MainWindow.Host(
            Status: () =>
            {
                double ms = link?.RttMs ?? 0;
                var state = link == null ? TrayFlyout.Gray : ms < 60 ? TrayFlyout.Green : ms < 150 ? TrayFlyout.Yellow : TrayFlyout.Red;
                string title = busy ? UiLang.Pick("Conectando…", "Connecting…") : link != null ? (UiLang.English ? $"Connected via {transport}" : $"Conectado por {transport}") : UiLang.Pick("Buscando tu móvil", "Looking for your phone");
                string detail = status.Text;
                if (link == null && PcInternet() is { } own) // the PC's own internet keeps everything working meanwhile
                {
                    (title, detail, state) = (UiLang.English ? $"Connected via {own}" : $"Conectado por {own}",
                        busy ? UiLang.Pick("Protegido por NexS. Conectando también el móvil para ir más rápido…", "Protected by NexS. Also connecting your phone for extra speed…")
                             : UiLang.Pick("Protegido por NexS. Si quieres más velocidad, conecta también el móvil.", "Protected by NexS. Connect your phone too for extra speed."), TrayFlyout.Green);
                    return (false, busy, title, detail, pairing.Text, pcDown, pcUp, "—", "—", state);
                }
                return (link != null, busy, title, detail, pairing.Text, link == null ? "—" : readings[0].Text, link == null ? "—" : readings[1].Text,
                    link == null ? "—" : readings[2].Text, link == null ? "—" : readings[3].Text, state);
            },
            Toggle: async manual =>
            {
                if (manual != null) code.Text = manual;
                await ConnectAsync();
            },
            Measure: async () => await MeasureAsync(),
            CopyProxy: () => copy.PerformClick(),
            Open: OpenPage,
            Quit: Close,
            LinkMs: () => link?.RttMs ?? 0,
            SocksPort: () => link?.Port ?? 0,
            SystemWide: () => systemWide.Checked,
            SetSystemWide: on => systemWide.Checked = on,
            Clean: () => cleaner!.Enabled,
            SetClean: on => cleaner!.Enabled = on,
            Docs: () => Prefs.SafeDocs,
            SetDocs: on => { Prefs.SafeDocs = on; foreach (var w in safeDocs) w.EnableRaisingEvents = on; }), page);
        window.Show();
        window.Activate();
    }

    private double smoothDown, smoothUp;
    private bool pcOnline; // phone not linked, but the PC's own internet works: a normal way to use NexS
    private string pcDown = "—", pcUp = "—";
    private long pcRx, pcTx;
    private DateTime pcAt;
    private (Color, bool, bool) lastLook;

    /// <summary>
    /// The tray mascot: a little NexS face. Its color and mouth follow the link latency (green and
    /// smiling = fast), its eyes look down while downloading and up while uploading, and arrows in
    /// the corners light up with traffic. Speeds are smoothed so nothing blinks.
    /// </summary>
    private void TrayTraffic(double down, double up)
    {
        smoothDown = smoothDown * 0.6 + down * 0.4;
        smoothUp = smoothUp * 0.6 + up * 0.4;
        double ms = link?.RttMs ?? 0;
        Color body = ms <= 0 ? (pcOnline ? Accent : Color.Gray) : ms < 60 ? Accent : ms < 150 ? Warn : Bad;
        bool downloading = smoothDown > 25_000, uploading = smoothUp > 25_000; // ~0.2 Mb/s
        var face = (body, downloading, uploading);
        if (face == lastLook && trafficIcon != null) return; // same face: no redraw, no new icon handle
        lastLook = face;
        var size = SystemInformation.SmallIconSize;
        using var bitmap = new Bitmap(size.Width, size.Height);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float w = size.Width, h = size.Height, r = w * 0.40f, cx = w * 0.5f, cy = h * 0.5f;
            using (var fill = new SolidBrush(body)) g.FillEllipse(fill, cx - r, cy - r, r * 2, r * 2);
            // eyes
            float eye = r * 0.32f, look = downloading ? eye * 0.35f : uploading ? -eye * 0.35f : 0;
            foreach (float ex in new[] { cx - r * 0.38f, cx + r * 0.38f })
            {
                g.FillEllipse(Brushes.White, ex - eye, cy - r * 0.25f - eye, eye * 2, eye * 2);
                g.FillEllipse(Brushes.Black, ex - eye * 0.5f, cy - r * 0.25f - eye * 0.5f + look, eye, eye);
            }
            // mouth: smile when fast, flat when so-so, frown when slow
            using var pen = new Pen(Color.Black, Math.Max(1f, w / 14f));
            float mw = r * 0.9f, my = cy + r * 0.38f;
            if (body == Accent) g.DrawArc(pen, cx - mw / 2, my - mw / 3, mw, mw / 1.6f, 20, 140);
            else if (body == Bad) g.DrawArc(pen, cx - mw / 2, my, mw, mw / 1.6f, 200, 140);
            else g.DrawLine(pen, cx - mw / 2.5f, my + 1, cx + mw / 2.5f, my + 1);
            // traffic arrows in the corners
            float a = w * 0.30f;
            if (downloading)
            {
                using var green = new SolidBrush(Accent);
                g.FillPolygon(green, new PointF[] { new(0, h - a), new(a, h - a), new(a / 2, h) });
            }
            if (uploading)
            {
                using var yellow = new SolidBrush(Warn);
                g.FillPolygon(yellow, new PointF[] { new(w - a, a), new(w, a), new(w - a / 2, 0) });
            }
        }
        IntPtr handle = bitmap.GetHicon();
        var previous = trafficIcon;
        trafficIcon = Icon.FromHandle(handle);
        tray.Icon = trafficIcon;
        if (previous != null)
        {
            DestroyIcon(previous.Handle);
            previous.Dispose();
        }
    }

    private void Notify(string title, string text, ToolTipIcon icon = ToolTipIcon.Info)
    {
        if (Prefs.Notifications) tray.ShowBalloonTip(4000, title, text, icon);
    }

    private void StartSystemMode()
    {
        if (link == null || !systemWide.Checked) return;
        bool was = systemMode.Running;
        if (systemMode.Start(link.Port) is { } problem)
        {
            status.Text = problem;
            StartWeb(fallback: true); // at least the browsers go through the phone
            Notify(UiLang.Pick("NexS · Modo sistema no activo", "NexS · System mode off"), problem, ToolTipIcon.Warning);
        }
        else if (!was) Notify(UiLang.Pick("NexS · Todo el sistema por el teléfono", "NexS · All apps via phone"), UiLang.Pick("Adaptador NexS activo: apps, juegos y llamadas usan el móvil. DNS optimizado automáticamente.", "The NexS adapter is active for apps, games and calls."));
    }

    private void UpdateMetrics()
    {
        if (link == null) return;
        long now = Stopwatch.GetTimestamp();
        double seconds = Stopwatch.GetElapsedTime(lastTick, now).TotalSeconds;
        long received = Interlocked.Read(ref link.Received);
        long sent = Interlocked.Read(ref link.Sent);
        double down = (received - lastReceived) / seconds, up = (sent - lastSent) / seconds;
        readings[0].Text = TrafficUnits.Rate(down);
        readings[1].Text = TrafficUnits.Rate(up);
        readings[2].Text = TrafficUnits.Size((double)received + sent);
        TrayTraffic(down, up);
        string tip = $"NexS · {transport} · {TrafficUnits.Latency(link.RttMs)}\n↓ {readings[0].Text}   ↑ {readings[1].Text}";
        tray.Text = tip.Length > 63 ? tip[..63] : tip;
        if (received + sent >= nextMilestone)
        {
            Notify(UiLang.Pick("NexS · Consumo de datos", "NexS · Data usage"), (UiLang.English ? $"Used {readings[2].Text} of mobile data this session." : $"Llevas {readings[2].Text} en esta sesión por los datos del móvil."));
            nextMilestone += 1L << 30;
        }
        lastTick = now;
        lastReceived = received;
        lastSent = sent;
    }
    private EventWaitHandle? webStop;
    private Process? webProcess;

    /// <summary>
    /// Windows' web proxy, only when the NexS adapter is off: with the adapter everything already goes
    /// through the phone, and a proxy setting that outlives NexS would cut the browser's internet.
    /// </summary>
    /// <summary>While the phone isn't linked, the tray says whether the PC still has internet of its own.</summary>
    private void ShowPcInternet()
    {
        if (link != null) { pcOnline = false; return; }
        string? own = PcInternet();
        if (own == null && !pcOnline) return;
        pcOnline = own != null;
        string tip = own == null ? UiLang.Pick("NexS · Desconectado", "NexS · Disconnected")
            : UiLang.English ? $"NexS · Connected via {own}" : $"NexS · Conectado por {own}";
        tray.Text = tip.Length > 63 ? tip[..63] : tip;
        if (!pcOnline) { tray.Icon = Icon; lastLook = default; pcDown = pcUp = "—"; return; }
        // Real speed of the PC's own links, from Windows' counters (every 2 s, like the phone's).
        long rx = 0, tx = 0;
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            if (own.Contains(nic.Name) && nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            {
                var io = nic.GetIPStatistics();
                rx += io.BytesReceived;
                tx += io.BytesSent;
            }
        double seconds = Math.Max(0.5, (DateTime.UtcNow - pcAt).TotalSeconds);
        double down = pcRx == 0 ? 0 : (rx - pcRx) / seconds, up = pcTx == 0 ? 0 : (tx - pcTx) / seconds;
        (pcRx, pcTx, pcAt) = (rx, tx, DateTime.UtcNow);
        pcDown = TrafficUnits.Rate(Math.Max(0, down));
        pcUp = TrafficUnits.Rate(Math.Max(0, up));
        TrayTraffic(Math.Max(0, down), Math.Max(0, up));
    }

    /// <summary>The PC's own links that carry traffic now ("Ethernet", "Ethernet y Wi-Fi"), or null.
    /// Read from what the service measures, so it is only shown when it really works.</summary>
    internal static string? PcInternet()
    {
        try
        {
            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS");
            if (File.Exists(Path.Combine(data, "sumar-desactivado"))) return null;
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "stats.json")));
            if (!doc.RootElement.TryGetProperty("merge", out var list)) return null;
            var names = list.EnumerateArray().Select(l => l.GetProperty("name").GetString() ?? "").Where(n => n is not ("" or "Móvil")).ToList();
            return names.Count == 0 ? null : string.Join(UiLang.Pick(" y ", " and "), names);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    private string ConnectedText() => systemWide.Checked && SystemMode.Available
        ? UiLang.Pick("Tu PC tiene internet y está protegida.", "Your PC is online and protected.")
        : UiLang.Pick("Los navegadores ya usan el internet del móvil.", "Browsers are using your phone's connection.");

    private void StartWeb(bool fallback = false)
    {
        if (!fallback && systemWide.Checked && SystemMode.Available) { StopWeb(); return; }
        if (link == null || webProcess is { HasExited: false }) return;
        StopWeb();
        string signal = @"Local\NexS.Stop." + Guid.NewGuid().ToString("N");
        webStop = new EventWaitHandle(false, EventResetMode.ManualReset, signal);
        var start = new ProcessStartInfo(Application.ExecutablePath) { UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("--web");
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        start.ArgumentList.Add(link.Port.ToString());
        start.ArgumentList.Add(signal);
        try
        {
            webProcess = Process.Start(start);
            if (webProcess == null) throw new System.ComponentModel.Win32Exception();
            status.Text = UiLang.Pick("Conectado. Preparándolo todo…", "Connected. Setting up…");
            _ = CheckWebAsync(webProcess);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            status.Text = UiLang.Pick("Conectado, pero Windows no dejó activar internet. Desconecta y vuelve a conectar.", "Connected, but Windows couldn't enable internet sharing.");
        }
    }

    private async Task CheckWebAsync(Process process)
    {
        await Task.Delay(1200);
        if (IsDisposed || webProcess != process) return;
        status.Text = process.HasExited
            ? UiLang.Pick("Conectado, pero Windows no dejó activar internet. Desconecta y vuelve a conectar.", "Connected, but Windows couldn't enable internet sharing.")
            : UiLang.Pick("Los navegadores ya usan el internet del móvil.", "Browsers are using your phone's connection.");
    }

    private void StopWeb()
    {
        webStop?.Set();
        webProcess?.Dispose();
        webStop?.Dispose();
        webStop = null;
        webProcess = null;
    }
    private readonly CancellationTokenSource discovery = new();
    private readonly Label pairing = new() { AutoSize = true, Text = UiLang.Pick("Preparando la conexión…", "Connecting…") };
    private readonly Label guide = new() { AutoSize = true, Text = UiLang.Pick("Abre NexS en Android y toca esta PC si coincide la clave.", "Open NexS on your phone and tap this PC.") };
    private readonly LinkLabel manual = new() { Text = UiLang.Pick("Conectar con código manual", "Enter pairing code"), AutoSize = true };

    public UsbLinkForm(bool firstRun, bool open)
    {
        if (firstRun || open) Shown += (_, _) => BeginInvoke(() => OpenMain(firstRun ? MainWindow.Page.Bienvenida : MainWindow.Page.Inicio));
        Text = "NexS";
        Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
        ShowInTaskbar = false;
        Opacity = 0;
        FormBorderStyle = FormBorderStyle.None;
        Shown += (_, _) => Hide(); // the visible UI is the WPF window and the tray flyout
        AutoScaleMode = AutoScaleMode.Dpi;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        BackColor = Color.Black;
        ForeColor = Color.WhiteSmoke;
        ClientSize = new Size(730, 535);
        manual.LinkColor = manual.ActiveLinkColor = Accent;
        status.ForeColor = Color.Gainsboro;
        pairing.ForeColor = Accent;
        string[] names = [UiLang.Pick("Descarga", "Download"), UiLang.Pick("Subida", "Upload"), UiLang.Pick("Tráfico de la sesión", "Session traffic"), UiLang.Pick("Latencia del enlace", "Link latency")];
        for (int i = 0; i < 4; i++)
        {
            if (i < 2) metrics.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
            var cell = new TableLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Padding = new Padding(10), BackColor = Color.FromArgb(13, 13, 13) };
            cell.Controls.Add(new Label { Text = names[i], AutoSize = true, ForeColor = Color.LightGray });
            readings[i] = new Label { Text = "—", AutoSize = true, ForeColor = Accent, Font = new Font("Segoe UI", 14, FontStyle.Bold) };
            cell.Controls.Add(readings[i]);
            metrics.Controls.Add(cell, i % 2, i / 2);
        }
        ticker.Tick += (_, _) => UpdateMetrics();
        usbWatch.Tick += async (_, _) => { ShowPcInternet(); await WatchUsbAsync(); await RetryLostAsync(); };
        usbWatch.Start();
        systemWide.ForeColor = Color.Gainsboro;
        systemWide.Enabled = SystemMode.Available;
        systemWide.CheckedChanged += (_, _) =>
        {
            Prefs.SystemWide = systemWide.Checked;
            if (systemWide.Checked) { StopWeb(); StartSystemMode(); }
            else { systemMode.Stop(); StartWeb(fallback: true); }
        };
        MinimumSize = new Size(465, 370);
        var scroll = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        var layout = new TableLayoutPanel { Dock = DockStyle.Top, AutoSize = true, ColumnCount = 1, Padding = new Padding(22) };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        var title = new Label { AutoSize = true, Text = "NexS", Font = new Font("Segoe UI", 20, FontStyle.Bold) };
        pairing.Font = new Font(Font, FontStyle.Bold);
        code.Visible = toggle.Visible = false;
        manual.LinkClicked += (_, _) =>
        {
            code.Visible = !code.Visible;
            toggle.Visible = code.Visible || link != null;
            manual.Text = code.Visible ? UiLang.Pick("Ocultar código manual", "Hide pairing code") : UiLang.Pick("Conectar con código manual", "Enter pairing code");
        };
        var settings = new Button { Text = UiLang.Pick("Ajustes de Wi-Fi", "Wi-Fi settings"), AutoSize = true };
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        foreach (var button in new[] { toggle, verify, copy, settings })
        {
            button.Padding = new Padding(8, 4, 8, 4);
            button.FlatStyle = FlatStyle.Flat;
            button.FlatAppearance.BorderSize = 0;
            if (button != toggle) button.BackColor = Color.FromArgb(26, 26, 26);
            button.Cursor = Cursors.Hand;
            actions.Controls.Add(button);
        }
        var addresses = new Label { AutoSize = true, ForeColor = Color.FromArgb(67, 89, 103) };
        var refresh = new LinkLabel { Text = UiLang.Pick("Actualizar direcciones", "Refresh addresses"), AutoSize = true };
        refresh.LinkColor = Accent;
        addresses.ForeColor = Color.LightGray;
        foreach (Control control in new Control[] { title, guide, pairing, status, metrics, systemWide, manual, code, actions, addresses, refresh })
        {
            control.Margin = new Padding(3, 7, 3, 7);
            layout.Controls.Add(control);
        }
        layout.SizeChanged += (_, _) =>
        {
            int width = Math.Max(200, layout.ClientSize.Width - layout.Padding.Horizontal - 12);
            foreach (var label in new[] { guide, pairing, status, addresses })
                label.MaximumSize = new Size(width, 0);
        };
        scroll.Controls.Add(layout);
        Controls.Add(scroll);
        void RefreshAddresses()
        {
            try
            {
                var ips = Dns.GetHostAddresses(Dns.GetHostName(), AddressFamily.InterNetwork)
                    .Where(ip => !IPAddress.IsLoopback(ip) && !ip.ToString().StartsWith("169.254."));
                addresses.Text = UiLang.Pick("IPv4 de esta PC    ", "PC IPv4 address    ") + string.Join("   ·   ", ips);
            }
            catch (SocketException) { addresses.Text = UiLang.Pick("Windows no pudo consultar las direcciones locales.", "Couldn't read local addresses."); }
        }
        refresh.LinkClicked += (_, _) => RefreshAddresses();
        addresses.Visible = refresh.Visible = false;
        manual.LinkClicked += (_, _) =>
        {
            addresses.Visible = refresh.Visible = code.Visible;
            if (code.Visible) RefreshAddresses();
        };
        Shown += async (_, _) => await DiscoverAsync(discovery.Token);
        AcceptButton = toggle;
        toggle.Click += async (_, _) => await ToggleAsync();
        verify.Click += async (_, _) => await MeasureAsync();
        copy.Click += (_, _) =>
        {
            if (link == null) return;
            try { Clipboard.SetText($"127.0.0.1:{link.Port}"); }
            catch (System.Runtime.InteropServices.ExternalException) { status.Text = UiLang.Pick("El portapapeles está ocupado. Inténtalo de nuevo.", "Clipboard busy."); }
        };
        settings.Click += (_, _) => OpenPage("ms-settings:network-wifi");
        cleaner = new MetadataCleaner();
        safeDocs = SafeDoc.Watch();
        Guard.Alert = text => { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => Overlay.Show(text)); };
        Guard.Choice = (text, button, action) => { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => Overlay.Show(text, button: button, action: action)); };
        LinkCheck.Notice = (text, button, action) => { if (IsHandleCreated && !IsDisposed) BeginInvoke(() => Overlay.Show(text, button: button, action: action)); };
        LinkCheck.SetClipboard = text => { if (IsHandleCreated && !IsDisposed) BeginInvoke(() =>
        {
            try { Clipboard.SetText(text); }
            catch (System.Runtime.InteropServices.ExternalException) { } // another app holds the clipboard: keep theirs
        }); };
        guards = Guard.Watch();
        _ = Task.Run(async () => { await Task.Delay(5000); ShortCa.Sync(); await ShellMenu.InstallAsync(); }); // after the service wrote its certificate
        VirusTotal.Watch(); Sweeps.Watch(); WireGuard.Watch(() => link?.Port ?? 0);
        var flyoutActions = new TrayFlyout.Actions(
            Status: () =>
            {
                double ms = link?.RttMs ?? 0;
                var state = link == null ? TrayFlyout.Gray : ms < 60 ? TrayFlyout.Green : ms < 150 ? TrayFlyout.Yellow : TrayFlyout.Red;
                string detail = busy ? UiLang.Pick("Conectando…", "Connecting…") : link == null ? UiLang.Pick("Desconectado · el móvil no está enlazado", "Disconnected · No phone paired") : (UiLang.English ? $"Connected via {transport} · {ms:F0} ms" : $"Conectado por {transport} · {ms:F0} ms");
                if (link == null && PcInternet() is { } own)
                    return ("NexS", UiLang.English ? $"Connected via {own}" : $"Conectado por {own}", pcDown, pcUp, TrayFlyout.Green, false, busy);
                return ("NexS", detail, link == null ? "—" : readings[0].Text, link == null ? "—" : readings[1].Text, state, link != null, busy);
            },
            Toggle: async () =>
            {
                await ConnectAsync();
            },
            Window: RestoreWindow,
            Dashboard: OpenDashboard,
            Wizard: RunWizard,
            Network: () => OpenPage("ms-settings:network"),
            Quit: Close,
            Clean: () => cleaner.Enabled,
            SetClean: on => cleaner.Enabled = on,
            Docs: () => Prefs.SafeDocs,
            SetDocs: on => { Prefs.SafeDocs = on; foreach (var w in safeDocs) w.EnableRaisingEvents = on; });
        TrayFlyout? flyout = null;
        tray = new NotifyIcon { Icon = Icon, Text = UiLang.Pick("NexS · Desconectado", "NexS · Disconnected"), Visible = true };
        UpdateControls();
        tray.DoubleClick += (_, _) => RestoreWindow();
        // Everything from the tray icon: either click opens the flyout above the taskbar.
        tray.MouseUp += (_, e) =>
        {
            if (e.Button is not (MouseButtons.Left or MouseButtons.Right)) return;
            if (flyout is { IsVisible: true }) { flyout.Close(); return; }
            flyout = new TrayFlyout(flyoutActions);
            flyout.ShowAt(Cursor.Position);
        };
        var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\NexS.Show");
        new Thread(() => { while (show.WaitOne()) BeginInvoke(RestoreWindow); }) { IsBackground = true }.Start();
        Resize += (_, _) => { if (WindowState == FormWindowState.Minimized) Hide(); };
        monitor.Tick += async (_, _) => await CheckLinkAsync();
        FormClosing += (_, args) =>
        {
            args.Cancel = busy;
            if (!busy) Disconnect();
        };
        FormClosed += (_, _) =>
        {
            systemMode.Dispose();
            usbWatch.Dispose();
            cleaner?.Dispose();
            discovery.Cancel();
            monitor.Dispose();
            ticker.Dispose();
            tray.Dispose();
            flyout?.Close();
            window?.Close();
        };
    }

    /// <summary>This PC's pairing key: kept in Windows' key store (the private half never leaves it), so
    /// the phone can recognise this PC on its own networks and never hand the link to another device.</summary>
    private static RSA PairingKey()
    {
        const string name = "NexS-Pairing";
        var stored = CngKey.Exists(name) ? CngKey.Open(name) : CngKey.Create(CngAlgorithm.Rsa, name, new CngKeyCreationParameters
        {
            Parameters = { new CngProperty("Length", BitConverter.GetBytes(3072), CngPropertyOptions.None) },
        });
        return new RSACng(stored);
    }

    private static readonly Lazy<string> pairingId = new(() => { using var key = PairingKey(); return Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())); });
    private const string PhoneFolder = "/sdcard/Android/data/com.nexs.link/files";

    /// <summary>Told to the phone over the cable: the PC it may connect to by itself.</summary>
    private static string PairingId => pairingId.Value;

    private async Task DiscoverAsync(CancellationToken token)
    {
        try
        {
            using var key = await Task.Run(PairingKey, token);
            var publicKey = key.ExportSubjectPublicKeyInfo();
            if (token.IsCancellationRequested) return;
            string id = Convert.ToHexString(SHA256.HashData(publicKey))[..10];
            pairing.Text = UiLang.English ? $"On your phone, tap «{Environment.MachineName}» (code {id})" : $"En el móvil, toca «{Environment.MachineName}» (código {id})";
            status.Text = UiLang.Pick("Acepta en el móvil…", "Accept on your phone…");
            byte[] beacon = System.Text.Encoding.ASCII.GetBytes($"NEXS1 {Environment.MachineName} {Convert.ToBase64String(publicKey)}");
            using var udp = new UdpClient(0) { EnableBroadcast = true };
            while (!token.IsCancellationRequested)
            {
                if (busy || link != null || code.Visible)
                {
                    await Task.Delay(800, token);
                    continue;
                }
                foreach (var target in BroadcastTargets())
                {
                    try { await udp.SendAsync(beacon, new IPEndPoint(target, 43871), token); }
                    catch (SocketException) { }
                }
                using var interval = CancellationTokenSource.CreateLinkedTokenSource(token);
                interval.CancelAfter(2000);
                try
                {
                    var packet = await udp.ReceiveAsync(interval.Token);
                    if (packet.Buffer.Length != 384 || busy || link != null || code.Visible) continue;
                    var message = key.Decrypt(packet.Buffer, RSAEncryptionPadding.OaepSHA256);
                    var value = System.Text.Encoding.ASCII.GetString(message);
                    if (!value.StartsWith(packet.RemoteEndPoint.Address + ":", StringComparison.Ordinal)) continue;
                    var parts = value.Split('/');
                    if (parts.Length != 3 || parts[1].Length != 64 || !parts[1].All(Uri.IsHexDigit)) continue;
                    using var preferences = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\NexS");
                    if (preferences.GetValue("PhoneFingerprint") as string != parts[1])
                    {
                        string pin = parts[1][..10].ToUpperInvariant();
                        RestoreWindow();
                        if (MessageBox.Show(this, (UiLang.English ? $"Check that Android shows {pin}. Trust this phone?" : $"Comprueba que Android muestra {pin}. ¿Confiar en este teléfono?"),
                            UiLang.Pick("Vincular teléfono", "Pair phone"), MessageBoxButtons.YesNo, MessageBoxIcon.Question,
                            MessageBoxDefaultButton.Button2) != DialogResult.Yes) continue;
                    }
                    await ToggleAsync(value);
                    if (link != null) preferences.SetValue("PhoneFingerprint", parts[1]);
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
                catch (CryptographicException) { }
                catch (SocketException) { await Task.Delay(500, token); }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is SocketException or CryptographicException or System.Net.NetworkInformation.NetworkInformationException)
        {
            if (!IsDisposed) status.Text = UiLang.Pick("No se encontró el móvil solo. Escribe abajo el código que muestra el móvil.", "Phone not detected. Enter the code from your phone.");
        }
    }

    private static HashSet<IPAddress> BroadcastTargets()
    {
        var targets = new HashSet<IPAddress>();
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            try
            {
                foreach (var item in nic.GetIPProperties().UnicastAddresses)
                {
                    if (item.Address.AddressFamily != AddressFamily.InterNetwork || item.PrefixLength is < 8 or > 30) continue;
                    var ip = item.Address.GetAddressBytes();
                    if (!(ip[0] == 10 || ip[0] == 192 && ip[1] == 168 || ip[0] == 172 && ip[1] is >= 16 and <= 31)) continue;
                    var mask = item.IPv4Mask.GetAddressBytes();
                    for (int i = 0; i < 4; i++) ip[i] |= (byte)~mask[i];
                    targets.Add(new IPAddress(ip));
                }
            }
            catch (System.Net.NetworkInformation.NetworkInformationException) { }
        }
        return targets;
    }

    private void RunWizard() => OpenMain(MainWindow.Page.Bienvenida);

    private void RestoreWindow() => OpenMain(MainWindow.Page.Inicio);

    private void OpenPage(string page)
    {
        try { Process.Start(new ProcessStartInfo(page) { UseShellExecute = true })?.Dispose(); }
        catch (System.ComponentModel.Win32Exception) { RestoreWindow(); status.Text = UiLang.Pick("Windows no pudo abrir los ajustes.", "Windows couldn't open Settings."); }
    }

    private async Task CheckLinkAsync()
    {
        var current = link;
        if (current == null || busy || checking) return;
        checking = true;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await current.ProbeAsync(false, timeout.Token);
            if (current != link) return;
            failures = 0;
            monitor.Interval = 10000;
            CheckDataLimit();
            if (WireGuard.Pending && link != null) _ = WireGuard.SendAsync(link.Port); // a config imported while offline
            readings[3].Text = TrafficUnits.Latency(current.RttMs);
            readings[3].ForeColor = current.RttMs < 40 ? Accent : current.RttMs < 120 ? Warn : Bad;
            slowChecks = current.RttMs >= 120 ? slowChecks + 1 : 0;
            if (slowChecks == 3)
                Notify(UiLang.Pick("NexS · Latencia alta", "NexS · High latency"), (UiLang.English ? $"{current.RttMs:F0} ms to phone. Use USB or move your phone closer." : $"{current.RttMs:F0} ms hasta el móvil. Con cable USB o acercando el móvil bajará."), ToolTipIcon.Warning);
            if (link == current && !busy && webProcess is { HasExited: true })
                status.Text = UiLang.Pick("Internet se detuvo. Desconecta y vuelve a conectar.", "Internet unavailable. Disconnect and reconnect.");
            if (link == current && !busy && status.Text.StartsWith(UiLang.Pick("Sin respuesta", "No response"))) status.Text = ConnectedText();
            if (link == current && !busy && tray.Text.Contains(UiLang.Pick("Sin respuesta", "No response")))
            {
                tray.Text = UiLang.Pick("NexS · Conectado", "NexS · Connected");
                StartWeb();
                Notify(UiLang.Pick("NexS · Conexión recuperada", "NexS · Connection restored"), (UiLang.English ? $"Phone responding again via {transport}." : $"El móvil vuelve a responder por {transport}."));
            }
        }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException)
        {
            if (link == current && !busy)
            {
                if (current.Usb?.Closed == true) failures = 3; // cable unplugged: no point retrying
                if (failures == 0)
                {
                    failures = 1; // one missed probe (a busy moment): check again quickly, quietly
                    monitor.Interval = 1500;
                    return;
                }
                tray.Text = UiLang.Pick("NexS · Sin respuesta", "NexS · No response");
                if (failures == 1) Notify(UiLang.Pick("NexS · El móvil no responde", "NexS · Phone not responding"), UiLang.Pick("Reintentando. Si apagaste la pantalla, NexS sigue activo en el móvil.", "Keep NexS running on your phone with the screen off."), ToolTipIcon.Warning);
                StopWeb();
                readings[3].Text = UiLang.Pick("Sin respuesta", "No response");
                readings[3].ForeColor = Bad;
                failures++;
                if (failures >= 4)
                {
                    lastCode = current.Usb == null ? pendingCode : null; // USB comes back by itself
                    Disconnect();
                    UpdateControls();
                    Notify(UiLang.Pick("NexS · Se perdió la conexión con el móvil", "NexS · Lost connection to phone"), UiLang.Pick("Windows vuelve a su conexión normal. NexS se reconectará solo cuando el móvil aparezca.", "Windows is using its regular connection again."), ToolTipIcon.Warning);
                    lostNotified = true;
                    status.Text = UiLang.Pick("Buscando tu móvil otra vez. Abre NexS en el móvil.", "Looking for your phone. Open NexS on Android.");
                    return;
                }
                monitor.Interval = 1000 * (1 << failures);
                status.Text = (UiLang.English ? $"No response from phone. Retrying in {monitor.Interval / 1000} s." : $"Sin respuesta del teléfono. Nuevo intento en {monitor.Interval / 1000} s.");
            }
        }
        finally { checking = false; }
    }

    private static string Explain(Exception error) => error switch
    {
        AuthenticationException => UiLang.Pick("No pudimos confirmar que es tu móvil. En el móvil, abre NexS y toca esta PC otra vez.", "Unable to verify your phone."),
        OperationCanceledException => UiLang.Pick("El móvil no respondió. Comprueba que los dos estén en la misma Wi-Fi o conecta el cable.", "Phone not responding. Check your connection."),
        SocketException => UiLang.Pick("No se pudo llegar al móvil. Abre NexS en el móvil y vuelve a intentarlo.", "Couldn't reach your phone."),
        _ => UiLang.Pick("Se cortó la conexión con el móvil. Abre NexS en el móvil y toca esta PC para reintentar.", "Connection lost. Open NexS on your phone.")
    };
    private string? lastCode, pendingCode;
    private bool usbParked, pcParked, sideChecked;
    private DateTime sideBuilt;
    private DateTime nextParkedLook;
    private DateTime nextRetry;

    /// <summary>Recovery: a Wi-Fi link that was lost (not closed by you) is retried every 10 s.</summary>
    /// <summary>The Conectar/Desconectar button: a code if you typed one, else the cable, else a hint.</summary>
    private async Task ConnectAsync()
    {
        if (link != null || Link.TryParse(code.Text.Trim(), out _)) { await ToggleAsync(); return; }
        pcParked = usbParked = false;
        nextParkedLook = DateTime.MinValue;
        if (AdbDevice.Paths().Count > 0) await WatchUsbAsync();
        else status.Text = UiLang.Pick("Conecta el cable USB, o abre NexS en el móvil y toca esta PC.", "Connect via USB or open NexS on your phone.");
    }

    /// <summary>
    /// Keeps the phone's NexS up to date: if the APK next to NexS.exe is newer than the installed one,
    /// it is installed over the cable (the same ADB link, no extra tools). Once per version.
    /// </summary>
    /// <summary>The phone app's crashes (Android's crash buffer) and its Wi-Fi channels, next to the PC's
    /// error log: over the cable is the only way to read them without developer tools.</summary>
    private static async Task SavePhoneDiagnosticsAsync(AdbDevice device, CancellationToken token)
    {
        string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS");
        try
        {
            string crashes = await device.ShellAsync("logcat -d -b crash -v time", token);
            // Only NexS's own crashes: the buffer also holds other apps', which are none of our business.
            var pids = System.Text.RegularExpressions.Regex.Matches(crashes, @"Process: com\.nexs\.link, PID: (\d+)").Select(m => $"({m.Groups[1].Value})").ToHashSet();
            string ours = string.Join("\n", crashes.Split('\n').Where(line => pids.Any(line.Contains)));
            if (ours.Length > 0) File.WriteAllText(Path.Combine(folder, "movil-errores.log"), ours);
            // Wi-Fi details name nearby networks and devices: saved only when someone turns on support diagnostics.
            if (!File.Exists(Path.Combine(folder, "diagnostico"))) { File.Delete(Path.Combine(folder, "movil-wifi.txt")); return; }
            string radio = await device.ShellAsync("cmd wifi status; dumpsys wifip2p | grep -iE 'freq|groupOwner|mGroup|interface|CURRENTLY'; " +
                "logcat -d -t 600 -v time | grep -iE 'p2p|WifiP2p|nexs|hostapd|AP-STA|wpa_supplicant' | tail -n 300", token);
            File.WriteAllText(Path.Combine(folder, "movil-wifi.txt"), DateTime.Now + "\n" + radio);
        }
        catch (Exception) { } // diagnostics only: never in the way of the link
    }

    private async Task<bool> UpdatePhoneAppAsync(AdbDevice device)
    {
        string apk = Path.Combine(AppContext.BaseDirectory, "NexS-Android.apk");
        string version = Path.ChangeExtension(apk, ".version");
        if (!File.Exists(apk) || !File.Exists(version) || !int.TryParse(File.ReadAllText(version).Trim(), out int bundled)) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var dump = await device.ShellAsync("dumpsys package com.nexs.link | grep versionCode", timeout.Token);
            var match = System.Text.RegularExpressions.Regex.Match(dump, @"versionCode=(\d+)");
            if (!match.Success) return false;
            using var versions = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\NexS");
            versions.SetValue("AndroidVersionCode", int.Parse(match.Groups[1].Value));
            if (int.Parse(match.Groups[1].Value) >= bundled) return false;
            status.Text = UiLang.Pick("Actualizando NexS en el móvil…", "Updating NexS on your phone…");
            byte[] bytes = await File.ReadAllBytesAsync(apk, timeout.Token);
            string result;
            await using (var install = await device.OpenAsync($"exec:cmd package install -r -S {bytes.Length}", timeout.Token))
            {
                await install.WriteAsync(bytes, timeout.Token);
                using var reader = new StreamReader(install);
                result = await reader.ReadToEndAsync(timeout.Token);
            }
            bool ok = result.Contains("Success");
            status.Text = ok ? UiLang.Pick("NexS del móvil actualizado.", "Android app updated.") : UiLang.Pick("No se pudo actualizar NexS en el móvil.", "Couldn't update the Android app.");
            if (ok)
            {
                try
                {
                    var check = await device.ShellAsync("dumpsys package com.nexs.link | grep versionCode", timeout.Token);
                    var actual = System.Text.RegularExpressions.Regex.Match(check, @"versionCode=(\d+)");
                    if (actual.Success) versions.SetValue("AndroidVersionCode", int.Parse(actual.Groups[1].Value));
                }
                catch (Exception e) when (e is IOException or OperationCanceledException) { /* App restart can close ADB. */ }
            }
            if (ok) Notify(UiLang.Pick("NexS · App del móvil actualizada", "NexS · Android app updated"), UiLang.Pick("Se instaló la versión nueva por el cable. Si usabas Wi-Fi Direct, abre NexS en el móvil para que vuelva la red.", "Update installed over USB."));
            return ok;
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or FormatException) { return false; }
    }

    private int limitWarned; // 0, 80 or 100: what was already said this run

    /// <summary>Monthly data limit: a notice at 80 % and 100 %, and a disconnect at 100 % if you asked for it.</summary>
    private void CheckDataLimit()
    {
        int limit = Prefs.DataLimitGb;
        if (limit == 0) { limitWarned = 0; return; }
        long used;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "stats.json")));
            used = doc.RootElement.TryGetProperty("month", out var m) ? m.GetInt64() : 0;
        }
        catch (Exception error) when (error is IOException or System.Text.Json.JsonException or UnauthorizedAccessException) { return; }
        double share = used / (limit * (double)(1L << 30));
        if (share >= 1 && limitWarned < 100)
        {
            limitWarned = 100;
            if (Prefs.CutAtLimit)
            {
                lastCode = null;
                pcParked = true;
                Disconnect();
                UpdateControls();
                status.Text = (UiLang.English ? $"Limit of {limit} GB reached. NexS disconnected. Select Connect to resume." : $"Límite de {limit} GB alcanzado: NexS se desconectó. Pulsa «Conectar» para seguir.");
            }
            Notify(UiLang.Pick("NexS · Límite de datos alcanzado", "NexS · Data limit reached"), Prefs.CutAtLimit
                ? (UiLang.English ? $"Used {limit} GB this month. Disconnected to prevent extra charges." : $"Usaste {limit} GB este mes. NexS se desconectó para no gastar más.")
                : (UiLang.English ? $"Used {limit} GB of mobile data this month." : $"Usaste {limit} GB de datos del móvil este mes."), ToolTipIcon.Warning);
        }
        else if (share >= 0.8 && limitWarned < 80)
        {
            limitWarned = 80;
            Notify(UiLang.Pick("NexS · 80 % del límite de datos", "NexS · 80% of data limit"), (UiLang.English ? $"Used {used / (double)(1L << 30):F1} of {limit} GB this month." : $"Llevas {used / (double)(1L << 30):F1} de {limit} GB este mes."));
        }
    }

    private async Task RetryLostAsync()
    {
        if (lastCode == null || link != null || busy || usbBusy || DateTime.Now < nextRetry) return;
        nextRetry = DateTime.Now.AddSeconds(10);
        await ToggleAsync(lastCode);
    }

    private async Task ToggleAsync(string? automaticCode = null, Link? prepared = null)
    {
        pendingCode = prepared == null ? automaticCode ?? code.Text.Trim() : null;
        if (link != null)
        {
            lastCode = null; // you disconnected: no automatic retries
            pcParked = true; // nor does the cable reconnect by itself
            Disconnect();
            status.Text = UiLang.Pick("Desconectado.", "Disconnected.");
            UpdateControls();
            return;
        }
        var candidate = prepared;
        if (candidate == null && (!Link.TryParse(automaticCode ?? code.Text.Trim(), out candidate) || candidate == null))
        {
            status.Text = UiLang.Pick("Ese código no vale. Cópialo completo desde NexS en el móvil.", "Invalid code. Copy the full code from NexS on your phone.");
            return;
        }

        busy = true;
        UpdateControls();
        status.Text = UiLang.Pick("Comprobando que es tu móvil…", "Verifying phone…");
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    await candidate.ProbeAsync(false, timeout.Token);
                    break;
                }
                catch (Exception error) when (attempt < 3 && error is IOException or SocketException)
                {
                    status.Text = UiLang.Pick("Reconectando con el móvil…", "Reconnecting to phone…");
                    await Task.Delay(attempt * 500, timeout.Token);
                }
            }
            candidate.Start();
            if (candidate.Usb != null) _ = candidate.PrepareDirectAsync();
            link = candidate;
            lastReceived = lastSent = failures = 0;
            lastTick = Stopwatch.GetTimestamp();
            foreach (var reading in readings) reading.Text = "—";
            ticker.Start();
            monitor.Interval = 2000;
            monitor.Start();
            tray.Text = UiLang.Pick("NexS · Conectado", "NexS · Connected");
            code.Clear();
            transport = candidate.Usb != null ? "USB" : SystemMode.Transport(candidate.Address);
            status.Text = ConnectedText();
            StartWeb();
            transport = candidate.Usb != null ? "USB" : SystemMode.Transport(candidate.Address);
            nextMilestone = 1L << 30;
            slowChecks = 0;
            Notify(lostNotified ? UiLang.Pick("NexS · Reconectado", "NexS · Reconnected") : UiLang.Pick("NexS · Conectado", "NexS · Connected"), (UiLang.English ? $"Phone internet via {transport}. Minimize to tray." : $"Internet del móvil por {transport}. Minimiza: NexS sigue en la bandeja."));
            lostNotified = false;
            StartSystemMode();
        }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException)
        {
            candidate.Dispose();
            status.Text = Explain(error);
        }
        finally
        {
            busy = false;
            UpdateControls();
        }
    }

    private async Task MeasureAsync()
    {
        if (link == null) return;
        busy = true;
        UpdateControls();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var clock = Stopwatch.StartNew();
            await link.ProbeAsync(true, timeout.Token);
            double mbps = 1048576 * 8 / clock.Elapsed.TotalSeconds / 1_000_000;
            status.Text = (UiLang.English ? $"Speed between PC and phone: {mbps:F0} Mb/s" : $"Velocidad entre la PC y el móvil: {mbps:F0} Mb/s");
        }
        catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException)
        {
            status.Text = Explain(error);
        }
        finally
        {
            busy = false;
            UpdateControls();
        }
    }

    private void Disconnect()
    {
        StopWeb();
        monitor.Stop();
        ticker.Stop();
        tray.Text = UiLang.Pick("NexS · Desconectado", "NexS · Disconnected");
        tray.Icon = Icon;
        lastLook = default; // the face is drawn again on the next link
        if (link != null) joinUntil = DateTime.Now.AddSeconds(90); // the phone may be moving to Wi-Fi Direct: be there fast
        link?.Usb?.Dispose();
        link?.Dispose();
        link = null;
    }

    private DateTime joinUntil, nextJoin;

    private void UpdateControls()
    {
        trayAction.Enabled = !busy;
        manual.Visible = guide.Visible = pairing.Visible = link == null;
        metrics.Visible = link != null;
        manual.Enabled = !busy;
        trayAction.Text = link == null ? UiLang.Pick("Conectar Android", "Connect Android") : UiLang.Pick("Desconectar Android", "Disconnect Android");
        copy.Enabled = !busy && link != null;
        toggle.Enabled = !busy;
        toggle.Visible = code.Visible || link != null;
        code.Enabled = !busy && link == null;
        verify.Enabled = !busy && link != null;
        verify.Visible = copy.Visible = link != null;
        toggle.Text = link == null ? UiLang.Pick("Conectar", "Connect") : UiLang.Pick("Desconectar", "Disconnect");
    }

    private sealed class Link(IPEndPoint endpoint, byte[] fingerprint, byte[] secret, AdbDevice? usb = null) : IDisposable
    {
        public long Received;
        public long Sent;
        // The same port across reconnects, so the system-mode adapter keeps working without a new prompt.
        private static int preferredPort = 10880;
        private TcpListener listener = new(IPAddress.Loopback, preferredPort);
        public IPAddress Address => endpoint.Address;
        public AdbDevice? Usb => usb;
        internal const int UsbPort = 43873; // the phone's TLS listener on its loopback, reached over ADB

        public static Link? FromUsb(AdbDevice device, string text)
        {
            var parts = text.Trim().Split('/');
            if (parts.Length != 3 || parts[1].Length != 64 || parts[2].Length != 64) return null;
            try { return new Link(new IPEndPoint(IPAddress.Loopback, UsbPort), Convert.FromHexString(parts[1]), Convert.FromHexString(parts[2]), device); }
            catch (FormatException) { return null; }
        }
        private readonly CancellationTokenSource lifetime = new();
        private int sessions;
        private const int MaxSessions = 256;
        // fixed pool of pre-authenticated tunnels; refilled only on use so an idle link stays quiet.
        private const int Spares = 8; // a page opens many connections at once: they find a ready tunnel
        private readonly System.Collections.Concurrent.ConcurrentQueue<(SslStream Tls, long Born)> spare = new();
        private int warming;
        public double RttMs;
        public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

        public static bool TryParse(string text, out Link? value)
        {
            value = null;
            var parts = text.Split('/');
            if (parts.Length != 3 || parts[1].Length != 64 || parts[2].Length != 64 ||
                !IPEndPoint.TryParse(parts[0], out var address) || address.Port == 0 ||
                address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(address.Address))
                return false;

            try
            {
                value = new Link(address, Convert.FromHexString(parts[1]), Convert.FromHexString(parts[2]));
                return true;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        public void Start()
        {
            try { listener.Start(); }
            catch (SocketException error) when (error.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                listener.Stop();
                listener = new TcpListener(IPAddress.Loopback, 0);
                listener.Start();
            }
            preferredPort = Port;
            _ = AcceptAsync(lifetime.Token);
            Refill();
        }

        private void Refill()
        {
            while (!lifetime.IsCancellationRequested && spare.Count + Volatile.Read(ref warming) < Spares)
            {
                Interlocked.Increment(ref warming);
                _ = WarmAsync();
            }
        }

        private async Task WarmAsync()
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var tls = await OpenAsync(0, timeout.Token).ConfigureAwait(false);
                spare.Enqueue((tls, Environment.TickCount64));
                if (lifetime.IsCancellationRequested) DropSpares();
            }
            catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException or ObjectDisposedException) { }
            finally { Interlocked.Decrement(ref warming); }
        }

        private void DropSpares()
        {
            while (spare.TryDequeue(out var item)) item.Tls.Dispose();
        }

        private async Task<SslStream> TakeAsync(CancellationToken token)
        {
            // Android waits 60 s for the first SOCKS byte on an idle tunnel.
            while (spare.TryDequeue(out var item))
            {
                if (Environment.TickCount64 - item.Born < 40_000)
                {
                    Refill();
                    return item.Tls;
                }
                await item.Tls.DisposeAsync().ConfigureAwait(false);
            }
            Refill();
            return await OpenAsync(0, token).ConfigureAwait(false);
        }

        public async Task PrepareDirectAsync()
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(7));
                await using var tls = await OpenAsync(3, timeout.Token).ConfigureAwait(false);
                byte[] size = new byte[1];
                await tls.ReadExactlyAsync(size, timeout.Token).ConfigureAwait(false);
                if (size[0] is < 23 or > 78) return;
                var data = new byte[size[0]];
                try
                {
                    await tls.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
                    bool saved = DirectWifi.Save(System.Text.Encoding.ASCII.GetString(data));
                    using var prefs = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\NexS");
                    prefs.SetValue("DirectReady", saved ? 1 : 0);
                    prefs.SetValue("DirectChecked", DateTime.UtcNow.ToString("O"));
                }
                finally { CryptographicOperations.ZeroMemory(data); }
            }
            catch (Exception e) when (e is IOException or OperationCanceledException or SocketException
                or AuthenticationException or ObjectDisposedException or System.Net.NetworkInformation.NetworkInformationException
                or UnauthorizedAccessException or DllNotFoundException) { /* optional on older phones */ }
        }

        public async Task ProbeAsync(bool measure, CancellationToken token)
        {
            SslStream tunnel;
            try { tunnel = await OpenAsync(measure ? (byte)2 : (byte)1, token); }
            catch { DropSpares(); throw; }
            await using var _ = tunnel;
            if (measure)
            {
                var buffer = new byte[16384];
                for (int index = 0; index < 64; index++)
                    await tunnel.ReadExactlyAsync(buffer, token);
            }
        }

        private async Task AcceptAsync(CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
                    if (Interlocked.Increment(ref sessions) <= MaxSessions)
                    {
                        _ = RelayAsync(client, token);
                    }
                    else
                    {
                        client.Dispose();
                        Interlocked.Decrement(ref sessions);
                    }
                }
            }
            catch (Exception error) when (error is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                // Stopping the local listener cancels its pending accept.
            }
        }

        private async Task RelayAsync(TcpClient app, CancellationToken lifetimeToken)
        {
            app.NoDelay = true;
            using (app)
            using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken))
            using (var transfer = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken))
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(8));
                try
                {
                    await using var tunnel = await TakeAsync(handshake.Token).ConfigureAwait(false);
                    var local = app.GetStream();
                    var download = CopyAsync(tunnel, local, false, transfer.Token);
                    var upload = UploadAsync(local, tunnel, transfer.Token);
                    var first = await Task.WhenAny(download, upload).ConfigureAwait(false);
                    if (first == download || first.IsFaulted || first.IsCanceled)
                        await transfer.CancelAsync().ConfigureAwait(false);
                    await Task.WhenAll(download, upload).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or SocketException or AuthenticationException or OperationCanceledException)
                {
                    // A failed or disconnected stream ends only that application session.
                }
                finally
                {
                    Interlocked.Decrement(ref sessions);
                }
            }
        }

        private async Task CopyAsync(Stream input, Stream output, bool upload, CancellationToken token)
        {
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(32768);
            try
            {
                int count;
                while ((count = await input.ReadAsync(buffer.AsMemory(), token).ConfigureAwait(false)) > 0)
                {
                    await output.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
                    if (upload) Interlocked.Add(ref Sent, count);
                    else Interlocked.Add(ref Received, count);
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
        }

        private async Task UploadAsync(Stream local, SslStream tunnel, CancellationToken token)
        {
            await CopyAsync(local, tunnel, true, token).ConfigureAwait(false);
            await tunnel.ShutdownAsync().ConfigureAwait(false);
        }

        private async Task<Stream> DialAsync(CancellationToken token)
        {
            long connecting = Stopwatch.GetTimestamp();
            if (usb != null)
            {
                var stream = await usb.OpenAsync("tcp:" + UsbPort, token).ConfigureAwait(false);
                RttMs = Stopwatch.GetElapsedTime(connecting).TotalMilliseconds;
                return stream;
            }
            var phone = new TcpClient { NoDelay = true };
            try
            {
                await phone.ConnectAsync(endpoint, token).ConfigureAwait(false);
                RttMs = Stopwatch.GetElapsedTime(connecting).TotalMilliseconds;
                return phone.GetStream(); // owns the socket
            }
            catch { phone.Dispose(); throw; }
        }

        private async Task<SslStream> OpenAsync(byte operation, CancellationToken token)
        {
            var tls = new SslStream(await DialAsync(token).ConfigureAwait(false), leaveInnerStreamOpen: false,
                (_, certificate, _, _) => certificate != null &&
                    CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.GetRawCertData()), fingerprint));
            try
            {
                await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = endpoint.Address.ToString(),
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
                }, token).ConfigureAwait(false);
                byte[] message = new byte[33];
                secret.CopyTo(message, 0);
                message[32] = operation;
                await tls.WriteAsync(message, token).ConfigureAwait(false);
                var reply = new byte[1];
                await tls.ReadExactlyAsync(reply, token).ConfigureAwait(false);
                if (reply[0] != 0) throw new IOException(UiLang.Pick("El teléfono rechazó el enlace.", "Phone rejected pairing."));
                return tls;
            }
            catch
            {
                await tls.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public void Dispose()
        {
            lifetime.Cancel();
            listener.Stop();
            DropSpares();
            lifetime.Dispose();
        }
    }
}

