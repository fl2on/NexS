using System.Diagnostics;
using System.Drawing.Imaging;
using Microsoft.Win32;

namespace NexS;

/// <summary>
/// Right-click › «Abrir seguro con NexS»: the file is never opened as it is. Documents (PDF, Word,
/// PowerPoint, Excel) become a pixels-only PDF, images are redrawn into a fresh PNG (no metadata, nothing
/// hidden after the picture), and videos or audio are checked for disguises first. The safe copy lives in
/// %TEMP%\NexS-seguro and opens with your usual app; the original is not touched.
/// «Abrir aislado» sends any file to Windows Sandbox.
/// </summary>
internal static class SafeOpen
{
    private static readonly string[] Docs = [".pdf", ".doc", ".docx", ".docm", ".rtf", ".odt", ".ppt", ".pptx", ".pptm", ".pps", ".ppsx", ".odp", ".xls", ".xlsx", ".xlsm", ".ods"];
    private static readonly string[] Images = [".jpg", ".jpeg", ".jfif", ".png", ".gif", ".bmp", ".tif", ".tiff", ".webp", ".ico"];
    internal static readonly string[] Programs = [".exe", ".msi", ".msix", ".appx", ".bat", ".cmd", ".ps1", ".vbs", ".scr", ".jar"];
    private static readonly string[] Media = [".mp4", ".mkv", ".avi", ".mov", ".wmv", ".webm", ".mp3", ".wav", ".flac", ".m4a", ".ogg"];

    /// <summary>Adds the two entries to Explorer's right-click menu (current user only, no admin).</summary>
    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, int flags, IntPtr item1, IntPtr item2);

    internal static void Install()
    {
        try
        {
            string exe = Application.ExecutablePath;
            RememberApps();
            foreach (string ext in Docs.Concat(Images).Concat(Media))
                Verb($@"Software\Classes\SystemFileAssociations\{ext}\shell\NexS.Seguro", UiLang.Pick("Abrir seguro con NexS", "Open safely with NexS"), $"\"{exe}\" --safe-open \"%1\"", exe);
            // Windows 11's short menu only lists "Abrir con": NexS shows up there too, and can be picked
            // as the default app for PDFs, Word, images… (the full menu keeps the entries above).
            using (var app = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\NexS.Seguro"))
            {
                app.SetValue("", UiLang.Pick("Abrir seguro con NexS", "Open safely with NexS"));
                app.SetValue("FriendlyTypeName", UiLang.Pick("Archivo abierto con NexS", "Open file with NexS"));
                using (var icon = app.CreateSubKey("DefaultIcon")) icon.SetValue("", $"\"{exe}\",0");
                using (var command = app.CreateSubKey(@"shell\open\command")) command.SetValue("", $"\"{exe}\" --safe-open \"%1\"");
            }
            using (var registered = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\Applications\NexS.exe"))
            {
                registered.SetValue("FriendlyAppName", UiLang.Pick("NexS (abrir seguro)", "NexS (safe open)"));
                using (var command = registered.CreateSubKey(@"shell\open\command")) command.SetValue("", $"\"{exe}\" --safe-open \"%1\"");
            }
            // One ProgId per type, so each keeps its own icon (with the NexS shield) when NexS opens it by default.
            foreach (string ext in Docs.Concat(Images).Concat(Media))
            {
                string progId = "NexS.Seguro" + ext;
                using (var type = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"Software\Classes\{progId}"))
                {
                    type.SetValue("", (UiLang.English ? $"{ext.TrimStart('.').ToUpperInvariant()} open with NexS" : $"{ext.TrimStart('.').ToUpperInvariant()} abierto con NexS"));
                    using (var icon = type.CreateSubKey("DefaultIcon")) icon.SetValue("", SafeIcons.For(ext) is { } ico ? $"\"{ico}\"" : $"\"{exe}\",0");
                    using (var command = type.CreateSubKey(@"shell\open\command")) command.SetValue("", $"\"{exe}\" --safe-open \"%1\"");
                }
                using var with = Microsoft.Win32.Registry.CurrentUser.CreateSubKey($@"Software\Classes\{ext}\OpenWithProgids");
                with.DeleteValue("NexS.Seguro", false);
                with.SetValue(progId, Array.Empty<byte>(), Microsoft.Win32.RegistryValueKind.None);
            }
            SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
            if (Sandbox.Available)
                Verb(@"Software\Classes\*\shell\NexS.Aislado", UiLang.Pick("Abrir aislado (Windows Sandbox)", "Open in isolation (Windows Sandbox)"), $"\"{exe}\" --sandbox \"%1\"", exe);
        }
        catch (Exception e) when (e is UnauthorizedAccessException or IOException or System.Security.SecurityException) { }
    }

    /// <summary>Undoes Install and SetClassicMenu.</summary>
    internal static void Uninstall()
    {
        using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
        foreach (string ext in Docs.Concat(Images).Concat(Media))
        {
            classes.DeleteSubKeyTree($@"SystemFileAssociations\{ext}\shell\NexS.Seguro", false);
            classes.DeleteSubKeyTree("NexS.Seguro" + ext, false);
            using var with = classes.OpenSubKey($@"{ext}\OpenWithProgids", true);
            with?.DeleteValue("NexS.Seguro" + ext, false);
        }
        foreach (string key in new[] { "NexS.Seguro", @"Applications\NexS.exe", @"*\shell\NexS.Aislado" }) classes.DeleteSubKeyTree(key, false);
        SetClassicMenu(false);
    }

    internal static void SetClassicMenu(bool enabled)
    {
        string exe = Application.ExecutablePath;
        foreach (string ext in Programs)
        {
            try
            {
                if (enabled)
                    Verb($@"Software\Classes\SystemFileAssociations\{ext}\shell\NexS.Revisar", UiLang.Pick("Revisar y abrir con NexS", "Check and open with NexS"), $"\"{exe}\" --check-open \"%1\"", SafeIcons.For(ext) ?? exe);
                else
                    Registry.CurrentUser.DeleteSubKeyTree($@"Software\Classes\SystemFileAssociations\{ext}\shell\NexS.Revisar", false);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                Program.Log(e);
            }
        }
        SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
    }

    private static void Verb(string key, string text, string command, string icon)
    {
        using var verb = Registry.CurrentUser.CreateSubKey(key);
        if (verb.GetValue("MUIVerb") as string == text && (verb.OpenSubKey("command")?.GetValue("") as string) == command) return;
        verb.SetValue("MUIVerb", text);
        verb.SetValue("Icon", icon);
        using var cmd = verb.CreateSubKey("command");
        cmd.SetValue("", command);
    }

    /// <summary>Child process entry point.</summary>
    // ---- opening with the app Windows had before NexS ----
    // When NexS is the default app for the type, «open» would call NexS again (and again): the safe copy
    // goes to the type's own handler instead (pngfile, AcroExch.Document…, or Windows' «Open with»).

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct ShellExecuteInfo
    {
        public int Size; public uint Mask; public IntPtr Window; public string? Verb; public string File; public string? Parameters; public string? Directory;
        public int Show; public IntPtr InstApp; public IntPtr IdList; public string? Class; public IntPtr ClassKey; public uint HotKey; public IntPtr Icon; public IntPtr Process;
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool ShellExecuteEx(ref ShellExecuteInfo info);

    /// <summary>
    /// The app you use for this type (Fotos, Edge…): Windows' current choice when it isn't NexS, which is
    /// remembered, so it is still known after you make NexS the default.
    /// </summary>
    private static string? Usual(string ext)
    {
        using var saved = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\NexS\AppsAntes");
        using (var choice = Microsoft.Win32.Registry.CurrentUser.OpenSubKey($@"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\{ext}\UserChoice"))
            if (choice?.GetValue("ProgId") is string now && !now.StartsWith("NexS.", StringComparison.OrdinalIgnoreCase))
                saved.SetValue(ext, now);
        return saved.GetValue(ext) is string id && Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(id) != null ? id : null;
    }

    /// <summary>Remembers your current apps for every type NexS can open (called at start).</summary>
    internal static void RememberApps()
    {
        foreach (string ext in Docs.Concat(Images).Concat(Media)) Usual(ext);
    }

    private static void OpenWithOriginal(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string? handler = Usual(ext);
        if (handler == null)
        using (var type = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(ext))
        {
            var candidates = new List<string?> { type?.GetValue("") as string };
            using (var with = type?.OpenSubKey("OpenWithProgids")) if (with != null) candidates.AddRange(with.GetValueNames());
            handler = candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && !c.StartsWith("NexS.", StringComparison.OrdinalIgnoreCase) &&
                Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(c + @"\shell") != null);
        }
        var info = new ShellExecuteInfo { Size = System.Runtime.InteropServices.Marshal.SizeOf<ShellExecuteInfo>(), File = path, Show = 1 };
        if (handler != null) { info.Mask = 0x1; info.Class = handler; } // SEE_MASK_CLASSNAME
        else info.Verb = "openas"; // nothing else registered: Windows asks which app
        if (!ShellExecuteEx(ref info))
            throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastWin32Error());
    }

    private static string InvalidFormat(string path)
    {
        string fallback = UiLang.Pick("Windows no reconoce el archivo como un ejecutable válido.", "Windows does not recognize the file as a valid executable.");
        if (!Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return fallback;
        try
        {
            using var stream = File.OpenRead(path);
            var headers = new System.Reflection.PortableExecutable.PEHeaders(stream);
            long end = headers.SectionHeaders.Max(section => (long)(uint)section.PointerToRawData + (uint)section.SizeOfRawData);
            if (end > stream.Length)
                return (UiLang.English ? $"The file seems incomplete. {stream.Length:N0} bytes and its header indicates at least {end:N0}." : $"El archivo parece incompleto. Tiene {stream.Length:N0} bytes y su cabecera indica al menos {end:N0}.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException or ArgumentException) { }
        return fallback;
    }

    private static void Report(string step, string path, Exception error)
    {
        int code = error is System.ComponentModel.Win32Exception win ? win.NativeErrorCode
            : (error.HResult & 0xffff0000) == 0x80070000 ? error.HResult & 0xffff : 0;
        string reason = code switch
        {
            2 or 3 => UiLang.Pick("archivo o ruta no encontrados", "file or path not found"),
            5 => UiLang.Pick("acceso denegado", "access denied"),
            32 or 33 => UiLang.Pick("archivo en uso, vuelve a intentarlo cuando se libere", "file in use, try again later"),
            193 => InvalidFormat(path),
            225 or 226 => UiLang.Pick("bloqueado por el antivirus", "blocked by antivirus"),
            740 => UiLang.Pick("Windows requiere permisos de administrador", "administrator access required"),
            1155 => UiLang.Pick("no hay aplicación asociada", "no associated app"),
            1223 => UiLang.Pick("operación cancelada", "operation canceled"),
            1260 => UiLang.Pick("bloqueado por una directiva de Windows", "blocked by Windows policy"),
            _ => error.Message
        };
        Program.Log(new Exception((UiLang.English ? $"{step} {Path.GetFileName(path)} (code {code})" : $"{step} {Path.GetFileName(path)} (código {code})"), error));
        string title = (UiLang.English ? $"Couldn't {step}" : $"No se pudo {step}");
        string number = code == 0 ? $"0x{error.HResult:X8}" : code.ToString();
        string detail = $"{reason}\nError {number} · {Path.GetFileName(path)}";
        string report = $"{title}\n{detail}\n{error.Message}";
        Overlay.Show($"{title} · {detail}", wait: true, button: UiLang.Pick("Copiar", "Copy"), action: () =>
        {
            try { Clipboard.SetText(report); }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                MessageBox.Show(report, UiLang.Pick("Portapapeles ocupado · Ctrl+C para copiar", "Clipboard busy · Ctrl+C to copy"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        });
    }

    private static bool TryOpen(string path, bool originalHandler = false)
    {
        try
        {
            if (originalHandler) OpenWithOriginal(path);
            else
            {
                using var process = Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path) });
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Report("abrir", path, e);
            return false;
        }
    }

    private static void ShowReview(string path, (int Malicious, int Engines)? remote = null)
    {
        string result = remote is { Engines: > 0 } r
            ? (UiLang.English ? $"VirusTotal · {r.Malicious} of {r.Engines} security engines flagged it" : $"VirusTotal · {r.Malicious} de {r.Engines} antivirus lo marcaron")
            : UiLang.Pick("Solo revisión local", "Local scan only");
        Overlay.Show((UiLang.English ? $"Opened without alerts · {result}\n{Path.GetFileName(path)}" : $"Abierto sin alertas · {result}\n{Path.GetFileName(path)}"), wait: true);
    }

    /// <summary>«Revisar y abrir»: the same checks as a download, then it opens, or asks if anything turned up.</summary>
    internal static void CheckOpen(string path)
    {
        string name = Path.GetFileName(path);
        try
        {
            string hash = Decision.Hash(path);
            if (Decision.Allowed(hash) is { } at)
            {
                // Your decision for this exact file: opened without asking or spending a VirusTotal lookup.
                if (!TryOpen(path)) return;
                Overlay.Show((UiLang.English ? $"Opened with your permission · Allowed {at:d MMM}, without further checks\n{name}" : $"Abierto con tu permiso · Autorizado el {at:d MMM}, sin nueva revisión\n{name}"), wait: true);
                return;
            }
            if (Decision.Refused(hash) is { } no)
            {
                Overlay.Show((UiLang.English ? $"NexS didn't open it · {name}: You chose not to open it {no:d MMM}" : $"NexS no lo abrió · {name}: decidiste no abrirlo el {no:d MMM}"), wait: true);
                return;
            }
            var (bad, caution, remote) = Guard.VerdictAsync(path).GetAwaiter().GetResult();
            if ((bad ?? caution) is { } why && !Decision.Ask(path, hash, why, bad != null, remote)) return;
            if (!TryOpen(path)) return;
            if (bad == null && caution == null)
                ShowReview(path, remote);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Report("revisar", path, e);
        }
    }

    internal static void Run(string source)
    {
        try
        {
            source = Path.GetFullPath(source);
            string ext = Path.GetExtension(source).ToLowerInvariant();
            string folder = Path.Combine(Path.GetTempPath(), "NexS-seguro");
            if (source.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) { TryOpen(source, true); return; } // already a safe copy
            if ((Guard.Disguised(source) ?? Guard.Inflated(source)) is { } why)
            {
                Overlay.Show((UiLang.English ? $"NexS didn't open it: {why}" : $"NexS no lo abrió: {why}"), wait: true);
                return;
            }
            Directory.CreateDirectory(folder);
            string name = Path.GetFileNameWithoutExtension(source);
            string target;
            if (Array.IndexOf(Docs, ext) >= 0 && ext != ".pdf")
            {
                // Word, Excel, PowerPoint…: you open them to edit, so a plain one opens as it is in its own
                // app. Only one with macros, internet templates or embedded objects (or flagged by
                // VirusTotal) becomes a read-only safe PDF, and you can still choose the original.
                string hash = Decision.Hash(source);
                var (bad, caution, remote) = Guard.VerdictAsync(source).GetAwaiter().GetResult();
                string? risk = bad ?? Guard.OfficeRisk(source) ?? caution;
                if (risk == null || Decision.Allowed(hash) != null)
                {
                    if (!TryOpen(source, true)) return;
                    if (risk == null) ShowReview(source, remote);
                    else Overlay.Show((UiLang.English ? $"Warning: opening an allowed file with alerts\n{risk}" : $"Cuidado · Abriste un archivo autorizado con alertas\n{risk}"), wait: true);
                    return;
                }
                Overlay.Show((UiLang.English ? $"Preparing a secure copy · {Path.GetFileName(source)} {risk}" : $"Preparando una copia segura · {Path.GetFileName(source)} {risk}"));
                target = Path.Combine(folder, name + " (seguro).pdf");
                SafeDoc.Convert(source, target);
                if (!TryOpen(target, true)) return;
                string original = source;
                Overlay.Show((UiLang.English ? $"Warning: opened as a safe PDF · {Path.GetFileName(source)} {risk}" : $"Cuidado: abierto como PDF seguro · {Path.GetFileName(source)} {risk}"), wait: true, button: "Original",
                    action: () => { if (Decision.Ask(original, hash, risk, bad != null, remote)) TryOpen(original, true); });
                return;
            }
            if (Array.IndexOf(Docs, ext) >= 0)
            {
                Overlay.Show((UiLang.English ? $"Preparing a secure copy · {Path.GetFileName(source)}" : $"Preparando una copia segura · {Path.GetFileName(source)}"));
                target = Path.Combine(folder, name + " (seguro).pdf");
                SafeDoc.Convert(source, target);
            }
            else if (Array.IndexOf(Images, ext) >= 0)
            {
                target = Path.Combine(folder, name + " (seguro).png");
                using var image = Image.FromFile(source);
                using var clean = new Bitmap(image.Width, image.Height, PixelFormat.Format32bppArgb);
                using (var g = Graphics.FromImage(clean)) g.DrawImage(image, 0, 0, image.Width, image.Height);
                clean.Save(target, ImageFormat.Png);
            }
            else target = source; // media: checked above, players don't run code
            if (!TryOpen(target, true)) return;
            if (target != source) Overlay.Show((UiLang.English ? $"Safe copy opened · {Path.GetFileName(target)}" : $"Copia segura abierta · {Path.GetFileName(target)}"), wait: true);
            else ShowReview(source);
        }
        catch (Exception error) // a clear message, never a crash
        {
            Report(UiLang.Pick("preparar la copia segura", "prepare the safe copy"), source, error);
        }
    }
}
