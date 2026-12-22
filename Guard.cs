using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32;

namespace NexS;

/// <summary>
/// Download and USB guard. Every program, script or archive that lands in Downloads or on the Desktop
/// is checked locally for token-stealer traits (Discord tokens, browser passwords, webhooks/Telegram
/// bots) and, if you set a VirusTotal key, by its hash on VirusTotal (the file itself is never
/// uploaded). A file judged dangerous is moved to NexS's quarantine, never deleted. Plugged USB
/// memories are checked for autorun files, shortcut worms and programs in their root.
/// </summary>
internal static class Guard
{
    // Files that look harmless: only checked for a disguise (a program inside), never sent to VirusTotal.
    private static readonly string[] Looks = [".pdf", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".doc", ".docx", ".xls", ".xlsx", ".txt", ".mp3", ".mp4", ".mkv", ".avi"];
    private static readonly string[] Risky = [".wsh", ".pif", ".cpl", ".reg", ".iso", ".img", ".vhd", ".appx", ".msix", ".url", ".svg", ".html", ".htm", ".exe", ".scr", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".jse", ".wsf", ".hta", ".msi", ".lnk", ".jar", ".py", ".zip", ".rar", ".7z", ".dll"];
    internal static readonly string Quarantine = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS", UiLang.Pick("cuarentena", "quarantine"));

    /// <summary>
    /// Keeps NexS from filling the disk: quarantined files older than 30 days go away, and the folder never
    /// passes 1 GB (oldest first). Runs at start and every day.
    /// </summary>
    internal static void Prune()
    {
        if (!Directory.Exists(Quarantine)) return;
        var files = new DirectoryInfo(Quarantine).GetFiles().OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        long total = 0;
        foreach (var file in files)
        {
            total += file.Length;
            if (total > 1L << 30 || file.LastWriteTimeUtc < DateTime.UtcNow.AddDays(-30))
                try { file.Delete(); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
    private static System.Threading.Timer? usbTimer;
    private static readonly System.Threading.Timer PruneTimer = new(_ => { try { Prune(); } catch (IOException) { } }, null, TimeSpan.FromMinutes(1), TimeSpan.FromDays(1));
    /// <summary>Shows a corner notice on the UI thread (set by the tray form).</summary>
    internal static Action<string> Alert = _ => { };

    /// <summary>A notice with a button: (text, button, action).</summary>
    internal static Action<string, string, Action> Choice = (_, _, _) => { };

    internal static bool On
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(@"Software\NexS"); return key?.GetValue("Guard") is not int v || v != 0; }
        set { using var key = Registry.CurrentUser.CreateSubKey(@"Software\NexS"); key.SetValue("Guard", value ? 1 : 0, RegistryValueKind.DWord); }
    }

    /// <summary>Programs on USB memories can't run (Windows policy, applied by the NexS service).</summary>
    internal static bool UsbNoRun
    {
        get => File.Exists(UsbFlag);
        set { try { if (value) File.WriteAllText(UsbFlag, "1"); else File.Delete(UsbFlag); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
    private static string UsbFlag => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "usb-bloqueo");

    private static readonly Queue<DateTime> renames = new();
    private static DateTime warned;

    private static void Burst(string path)
    {
        lock (renames)
        {
            var now = DateTime.UtcNow;
            renames.Enqueue(now);
            while (renames.Count > 0 && now - renames.Peek() > TimeSpan.FromSeconds(10)) renames.Dequeue();
            if (renames.Count < 60 || now - warned < TimeSpan.FromMinutes(5)) return;
            warned = now;
        }
        Alert((UiLang.English ? $"Possible ransomware. Many files were renamed in seconds. Latest file: {Path.GetFileName(path)}. If this wasn't you, disconnect your PC from the internet and check Task Manager" : $"Posible ransomware: se renombraron muchos archivos en segundos · el último: {Path.GetFileName(path)}. Si no fuiste tú, apaga la PC de internet y revisa el Administrador de tareas"));
    }

    internal static List<FileSystemWatcher> Watch()
    {
        var watchers = new List<FileSystemWatcher>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (string folder in new[] { Path.Combine(home, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.Desktop) })
        {
            if (!Directory.Exists(folder)) continue;
            var watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName, EnableRaisingEvents = true };
            watcher.Created += (_, e) => Queue(e.FullPath);
            watcher.Renamed += (_, e) => Queue(e.FullPath); // browsers rename .crdownload when done
            watchers.Add(watcher);
        }
        var known = RemovableDrives();
        // Ransomware canary: dozens of your files renamed or rewritten within seconds is never you.
        foreach (string folder in new[] { Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), Environment.GetFolderPath(Environment.SpecialFolder.Desktop) })
        {
            if (!Directory.Exists(folder)) continue;
            var canary = new FileSystemWatcher(folder) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.FileName, InternalBufferSize = 65536 };
            canary.Renamed += (_, e) => Burst(e.FullPath);
            canary.EnableRaisingEvents = true;
            watchers.Add(canary);
        }
        usbTimer = new System.Threading.Timer(_ =>
        {
            var now = RemovableDrives();
            foreach (var drive in now.Except(known)) if (On) _ = Task.Run(() => CheckUsbAsync(drive));
            known = now;
        }, null, 3000, 3000);
        return watchers;
    }

    private static HashSet<string> RemovableDrives() =>
        DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Removable && d.IsReady).Select(d => d.RootDirectory.FullName).ToHashSet();

    private static void Queue(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (!On) return;
        if (Array.IndexOf(Looks, ext) >= 0)
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(2000);
                try { if (Disguised(path) != null) await CheckAsync(path); } // quarantines it with the reason
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            });
            return;
        }
        if (Array.IndexOf(Risky, ext) < 0 && !Disguise(Path.GetFileName(path))) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(2000); // let the browser finish and release it
            try { await CheckAsync(path); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        });
    }

    /// <summary>
    /// What NexS thinks of a file. Bad: proof it is malware (own checks, or VirusTotal's antivirus).
    /// Caution: a reason to think twice (packed or obfuscated program, a few antivirus flag it).
    /// VirusTotal only gets the SHA-256, never the file, so size doesn't matter: a 2 GB installer is one
    /// lookup. A file VirusTotal has never seen gets only the local checks.
    /// </summary>
    internal static async Task<(string? Bad, string? Caution, (int Malicious, int Engines)? Remote)> VerdictAsync(string path)
    {
        string ext = Path.GetExtension(path).ToLowerInvariant();
        string? local = Disguised(path) ?? Inflated(path) ?? Stealer(path) ?? Script(path) ?? (ext is ".exe" or ".dll" or ".msi" or ".scr" && Signature(path) == Signed.Broken ? UiLang.Pick("firma digital falsa o alterada", "invalid or altered digital signature") : null);
        (int Malicious, int Engines)? remote = null;
        if (local == null && VirusTotal.Key != null && ext is not (".zip" or ".rar" or ".7z" or ".py" or ".js"))
        {
            byte[] hash;
            using (var stream = File.OpenRead(path)) hash = await SHA256.HashDataAsync(stream);
            remote = await VirusTotal.LookupAsync("files/" + Convert.ToHexStringLower(hash));
        }
        string? bad = local ?? (remote?.Malicious >= VirusTotal.Threshold ? (UiLang.English ? $"{remote.Value.Malicious} of {remote.Value.Engines} security engines flagged it as dangerous" : $"{remote.Value.Malicious} de {remote.Value.Engines} antivirus lo marcan como peligroso") : null);
        string? caution = bad != null ? null
            : remote?.Malicious > 0 ? (UiLang.English ? $"{remote.Value.Malicious} of {remote.Value.Engines} security engines flagged it" : $"{remote.Value.Malicious} de {remote.Value.Engines} antivirus lo marcan")
            : ext is ".exe" or ".dll" or ".scr" && Signature(path) != Signed.Valid ? Packed(path) : null;
        return (bad, caution, remote);
    }

    /// <summary>
    /// Office documents that do something when opened: macros (VBA), a template or object loaded from the
    /// internet (how many phishing .docx work with no macro at all), or RTF with embedded objects (exploits).
    /// A plain document returns null and opens as it is, editable.
    /// </summary>
    internal static string? OfficeRisk(string path)
    {
        try
        {
            byte[] head = new byte[8];
            using (var s = File.OpenRead(path)) s.ReadAtLeast(head, 8, throwOnEndOfStream: false);
            if (head[0] == 'P' && head[1] == 'K') // docx, xlsx, pptx, odt… (zip)
            {
                using var zip = System.IO.Compression.ZipFile.OpenRead(path);
                if (zip.Entries.Any(e => e.Name.Equals("vbaProject.bin", StringComparison.OrdinalIgnoreCase) || e.FullName.StartsWith("Basic/", StringComparison.OrdinalIgnoreCase)))
                    return UiLang.Pick("tiene macros: código que se ejecuta al abrirlo", "contains macros that run when opened");
                foreach (var rels in zip.Entries.Where(e => e.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase)).Take(50))
                {
                    using var reader = new StreamReader(rels.Open());
                    string xml = reader.ReadToEnd();
                    if (System.Text.RegularExpressions.Regex.IsMatch(xml, @"Type=""[^""]*(attachedTemplate|oleObject|frame|subDocument)""[^>]*Target=""(https?|\\\\)|Target=""(https?|\\\\)[^""]*""[^>]*Type=""[^""]*(attachedTemplate|oleObject|frame|subDocument)""", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                        return UiLang.Pick("carga una plantilla u objeto de internet al abrirse (truco de phishing)", "loads a remote template or object when opened (possible phishing)");
                }
                return null;
            }
            byte[] all = File.ReadAllBytes(path).AsSpan(0, (int)Math.Min(new FileInfo(path).Length, 32 << 20)).ToArray();
            string text = Encoding.Latin1.GetString(all);
            if (head[0] == 0xD0 && head[1] == 0xCF) // .doc, .xls, .ppt (OLE)
                return text.Contains("_VBA_PROJECT") || Encoding.Unicode.GetString(all).Contains("_VBA_PROJECT") ? UiLang.Pick("tiene macros: código que se ejecuta al abrirlo", "contains macros that run when opened") : null;
            if (text.StartsWith("{\\rtf") && (text.Contains("\\objdata") || text.Contains("\\objupdate")))
                return UiLang.Pick("lleva objetos incrustados que se activan solos (típico de exploits)", "contains embedded objects that activate when opened");
            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    /// <summary>
    /// Packed or protected programs (UPX, Themida, VMProtect, Enigma…, or code that is almost pure
    /// noise): their real code only appears when they run, so neither NexS nor most antivirus can read it.
    /// Many cheats and stealers ship like this; signed programs from real publishers almost never do.
    /// </summary>
    internal static string? Packed(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            using var read = new BinaryReader(stream);
            if (stream.Length < 1024 || read.ReadUInt16() != 0x5A4D) return null; // MZ
            stream.Position = 0x3C;
            stream.Position = read.ReadInt32();
            if (read.ReadUInt32() != 0x4550) return null; // PE
            stream.Position += 2;
            int sections = read.ReadUInt16();
            stream.Position += 12;
            int optional = read.ReadUInt16();
            stream.Position += 2 + optional;
            var packers = new[] { "UPX", ".themida", ".winlice", ".vmp", ".enigma", ".aspack", ".adata", "MPRESS", ".petite", "PEC2", ".nsp", ".boom" };
            double worst = 0;
            for (int i = 0; i < Math.Min(sections, 64); i++)
            {
                string name = System.Text.Encoding.ASCII.GetString(read.ReadBytes(8)).TrimEnd('\0');
                stream.Position += 8;
                int size = read.ReadInt32(), at = read.ReadInt32();
                stream.Position += 12;
                uint flags = read.ReadUInt32();
                if (packers.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) return (UiLang.English ? $"packed with {name.Trim('.').ToUpperInvariant()}: hides its code until it runs" : $"empaquetado con {name.Trim('.').ToUpperInvariant()}: esconde su código hasta que se ejecuta");
                if ((flags & 0x20000000) != 0 && size > 64 << 10) // executable code section
                {
                    long back = stream.Position;
                    stream.Position = at;
                    var bytes = read.ReadBytes(Math.Min(size, 4 << 20));
                    stream.Position = back;
                    var counts = new int[256];
                    foreach (byte b in bytes) counts[b]++;
                    double entropy = 0;
                    foreach (int c in counts) if (c > 0) { double p = (double)c / bytes.Length; entropy -= p * Math.Log2(p); }
                    worst = Math.Max(worst, entropy);
                }
            }
            return worst > 7.2 ? UiLang.Pick("su código está cifrado u ofuscado: no se puede revisar sin ejecutarlo", "encrypted or obfuscated code prevents inspection") : null; // normal code ~6.0–6.7
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or EndOfStreamException or ArgumentException) { return null; }
    }

    internal static async Task CheckAsync(string path)
    {
        if (!File.Exists(path)) return;
        string name = Path.GetFileName(path);
        string hash = Decision.Hash(path);
        if (Decision.Allowed(hash) != null) return; // you already chose to open this exact file
        var (local, caution, remote) = await VerdictAsync(path);
        bool bad = local != null;
        string? moved = null;
        if (bad)
        {
            Directory.CreateDirectory(Quarantine);
            moved = Path.Combine(Quarantine, $"{DateTime.Now:yyyyMMdd-HHmmss} {name}.bloqueado");
            File.Move(path, moved);
            string quarantined = moved;
            // Kept away from you, but your call: «Abrir igualmente» asks once more, then puts it back and opens it.
            if (Decision.Refused(hash) == null) // you said «no, don't ask again»: quarantined quietly
            Choice((UiLang.English ? $"Warning: NexS quarantined «{name}» · {local}" : $"Cuidado: NexS apartó «{name}» · {local}"), UiLang.Pick("Abrir igualmente", "Open anyway"), () =>
            {
                if (!File.Exists(quarantined)) return;
                File.Move(quarantined, path); // back, so the details (signature, origin) read the real file
                if (!Decision.Ask(path, hash, local!, true, remote)) { File.Move(path, quarantined); return; }
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            });
        }
        else if (caution != null) Alert((UiLang.English ? $"Potential risk in «{name}» · {caution}" : $"Posible riesgo en «{name}» · {caution}"));
        string action = local != null ? UiLang.Pick("apartado: ", "quarantined: ") + local : caution != null ? UiLang.Pick("cuidado: ", "warning: ") + caution : remote == null ? UiLang.Pick("sin señales (análisis local)", "no threats found (local scan)") : UiLang.Pick("limpio", "clean");
        VirusTotal.Add(new VirusTotal.Entry(DateTime.Now, UiLang.Pick("Archivo", "File"), name, remote?.Malicious ?? 0, remote?.Engines ?? 0, action, moved));
    }

    private static readonly (System.Text.RegularExpressions.Regex Pattern, string Why)[] Payloads =
    [
        (new(@"(downloadstring|downloadfile|invoke-webrequest|iwr|irm|invoke-restmethod|net\.webclient)[^\n]{0,200}(\|\s*iex|invoke-expression|\biex\b)|(\biex\b|invoke-expression)\s*\(?\s*\(?\s*(new-object|iwr|irm|invoke-)", System.Text.RegularExpressions.RegexOptions.IgnoreCase), UiLang.Pick("descarga y ejecuta código de internet a escondidas", "silently downloads and runs code from the internet")),
        (new(@"(powershell|pwsh)(\.exe)?[^\n]{0,80}\s-e(nc|ncodedcommand)?\s+[a-z0-9+/=]{40,}", System.Text.RegularExpressions.RegexOptions.IgnoreCase), UiLang.Pick("ejecuta un comando de PowerShell oculto en base64", "runs a hidden Base64-encoded PowerShell command")),
        (new(@"add-mppreference[^\n]{0,60}-exclusion|set-mppreference[^\n]{0,60}-disable(realtime|ioav|behavior)", System.Text.RegularExpressions.RegexOptions.IgnoreCase), UiLang.Pick("intenta apagar o esquivar el antivirus", "tries to disable or bypass antivirus protection")),
        (new(@"certutil(\.exe)?\s[^\n]{0,40}-urlcache|bitsadmin(\.exe)?\s[^\n]{0,40}/transfer|mshta(\.exe)?\s+(https?|vbscript|javascript):", System.Text.RegularExpressions.RegexOptions.IgnoreCase), UiLang.Pick("usa herramientas de Windows para bajar y ejecutar malware", "uses Windows tools to download and run malware")),
        (new(@"vssadmin(\.exe)?\s+delete\s+shadows|wbadmin\s+delete\s+catalog|bcdedit[^\n]{0,40}recoveryenabled\s+no", System.Text.RegularExpressions.RegexOptions.IgnoreCase), UiLang.Pick("borra las copias de seguridad de Windows (típico de ransomware)", "deletes Windows backups (a sign of ransomware)")),
        (new(@"exec\s*\(\s*(base64\.b64decode|zlib\.decompress|marshal\.loads|bytes\.fromhex)|exec\s*\(\s*__import__\s*\(\s*['""](base64|zlib|marshal)", System.Text.RegularExpressions.RegexOptions.IgnoreCase), UiLang.Pick("ejecuta código Python oculto", "runs hidden Python code")),
        (new(@"eval\s*\(\s*(atob|buffer\.from)\s*\(|child_process[^\n]{0,200}(curl|powershell|iwr)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase), UiLang.Pick("ejecuta código JavaScript escondido o descargado", "runs hidden or downloaded JavaScript code")),
    ];

    /// <summary>
    /// Scripts (also the ones inside a project cloned or downloaded from GitHub) with the usual droppers:
    /// download-and-run, hidden base64 commands, switching the antivirus off, deleting backups, or
    /// exec() of packed code. Only text files up to 2 MB; programs are checked elsewhere.
    /// </summary>
    internal static string? Script(string path)
    {
        var info = new FileInfo(path);
        if (info.Length > 2 << 20 || info.Extension.ToLowerInvariant() is not (".ps1" or ".psm1" or ".bat" or ".cmd" or ".vbs" or ".js" or ".jse" or ".wsf" or ".hta" or ".py" or ".pyw" or ".sh" or ".lnk" or ".mjs" or ".cjs")) return null;
        byte[] bytes = File.ReadAllBytes(path);
        string text = Encoding.UTF8.GetString(bytes) + "\n" + Encoding.Unicode.GetString(bytes); // .lnk keep their arguments in UTF-16
        foreach (var (pattern, why) in Payloads) if (pattern.IsMatch(text)) return why;
        return null;
    }

    /// <summary>Names made to fool the eye: «foto.jpg.exe», a right-to-left mark that shows «fdp.exe» as «exe.pdf», or long gaps before the real extension.</summary>
    internal static bool Disguise(string name) =>
        name.IndexOfAny(['\u202E', '\u202D', '\u2066', '\u2067', '\u2068', '\u200F']) >= 0
        || System.Text.RegularExpressions.Regex.IsMatch(name, @"\.(pdf|jpe?g|png|gif|docx?|xlsx?|txt|mp[34]|zip)\s*\.(exe|scr|com|pif|bat|cmd|vbs|js|jse|hta|lnk|msi|ps1|cpl)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
        || System.Text.RegularExpressions.Regex.IsMatch(name, @"\s{6,}\.\w+$");

    /// <summary>
    /// A file whose name says document, photo or video but whose content is a program (the first bytes
    /// don't lie: «MZ» is a Windows program), or whose name is a disguise. Returns why, or null.
    /// </summary>
    internal static string? Disguised(string path)
    {
        string name = Path.GetFileName(path);
        if (Disguise(name)) return UiLang.Pick("nombre disfrazado para parecer otro tipo de archivo", "file name disguises its type");
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (Array.IndexOf(Looks, ext) < 0) return null;
        var head = new byte[4];
        using (var stream = File.OpenRead(path)) if (stream.Read(head) < 2) return null;
        if (head[0] == 'M' && head[1] == 'Z') return (UiLang.English ? $"claims to be {ext} but it's a program" : $"dice ser {ext} pero es un programa");
        if (ext is ".pdf" or ".jpg" or ".jpeg" or ".png" && head[0] == 'P' && head[1] == 'K' && ext != ".docx") return (UiLang.English ? $"claims to be {ext} but it's an archive" : $"dice ser {ext} pero es un archivo comprimido");
        return null;
    }

    /// <summary>
    /// Inflated files: a 20 MB stealer padded with hundreds of MB of zeros (or one repeated byte) so
    /// antivirus engines and VirusTotal's upload limit skip it. Real programs and installers this big
    /// are full of compressed data, never long runs of one byte. Three 1 MB samples are enough.
    /// </summary>
    internal static string? Inflated(string path)
    {
        var info = new FileInfo(path);
        if (info.Length < 64L << 20 || info.Extension.ToLowerInvariant() is ".zip" or ".7z" or ".rar" or ".iso" or ".vhd" or ".vhdx") return null;
        var buffer = new byte[1 << 20];
        using var stream = info.OpenRead();
        int padded = 0;
        foreach (double at in new[] { 0.35, 0.7, 1.0 })
        {
            stream.Position = Math.Max(0, (long)(info.Length * at) - buffer.Length);
            int read = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            var counts = new int[256];
            for (int i = 0; i < read; i++) counts[buffer[i]]++;
            if (read > 0 && counts.Max() > read * 0.97) padded++;
        }
        return padded >= 2 ? (UiLang.English ? $"artificially inflated ({info.Length >> 20} MB of padding) to evade scanning" : $"inflado a propósito ({info.Length >> 20} MB de relleno) para no ser analizado") : null;
    }

    /// <summary>
    /// Token loggers and info-stealers read the same few places: Discord's leveldb tokens, browsers'
    /// saved passwords and cookies, crypto wallets. Then they post them to a webhook or a Telegram bot.
    /// A program that names both a target and an exfiltration route is a stealer.
    /// plain strings only; packed/obfuscated stealers are left to VirusTotal.
    /// </summary>
    internal static string? Stealer(string path)
    {
        var info = new FileInfo(path);
        // only the first 16 MB; inflated files keep their code at the start, big installers go to VirusTotal
        byte[] bytes = new byte[Math.Min(info.Length, 16 << 20)];
        using (var stream = info.OpenRead()) stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
        string text = Encoding.Latin1.GetString(bytes) + Encoding.Unicode.GetString(bytes);
        bool Has(string s) => text.Contains(s, StringComparison.OrdinalIgnoreCase);
        bool target = Has(@"discord\Local Storage\leveldb") || Has("discordcanary") || (Has("Login Data") && Has("Local State")) || Has("dQw4w9WgXcQ:") || Has("Exodus\\exodus.wallet");
        bool exfil = Has("discord.com/api/webhooks") || Has("discordapp.com/api/webhooks") || Has("api.telegram.org/bot");
        if (target && exfil) return UiLang.Pick("roba tokens o contraseñas y los envía fuera", "steals tokens or passwords and sends them out");
        // A program with a Discord webhook (in plain text, UTF-16 like .NET keeps its strings, or base64 to hide it):
        // real apps never ship one, token loggers always do.
        bool program = info.Extension.ToLowerInvariant() is ".exe" or ".dll" or ".scr" or ".com" or ".pif" or ".bat" or ".cmd" or ".ps1" or ".vbs" or ".js" or ".py" or ".pyw" or ".jar";
        bool hiddenHook = Has("aHR0cHM6Ly9kaXNjb3JkLmNvbS9hcGkvd2ViaG9va3") || Has("aHR0cHM6Ly9kaXNjb3JkYXBwLmNvbS9hcGkvd2ViaG9va3");
        if (program && hiddenHook) return UiLang.Pick("esconde un webhook de Discord para enviar tus datos", "hides a Discord webhook to send your data");
        if (program && (Has("discord.com/api/webhooks/") || Has("discordapp.com/api/webhooks/")) && (target || Has("Local State") || Has("\\Cookies"))) return UiLang.Pick("envía datos de tu PC a un webhook de Discord", "sends your PC's data to a Discord webhook");
        return null;
    }

    /// <summary>
    /// A plugged USB memory: autorun.inf, the shortcut worm (hidden folders replaced by .lnk files that
    /// run a script) and programs sitting in the root are reported; the risky files are quarantined.
    /// </summary>
    internal static async Task CheckUsbAsync(string root)
    {
        var found = new List<string>();
        var programs = new List<FileInfo>();
        string drive = root.TrimEnd('\\');
        void Remove(FileInfo file, string why)
        {
            found.Add($"{file.Name} ({why})");
            Directory.CreateDirectory(Quarantine);
            string target = Path.Combine(Quarantine, $"{DateTime.Now:yyyyMMdd-HHmmss} USB {file.Name}.bloqueado");
            try { File.Move(file.FullName, target); VirusTotal.Add(new VirusTotal.Entry(DateTime.Now, "USB", file.Name, 0, 0, UiLang.Pick("apartado: ", "quarantined: ") + why, target)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        try
        {
            // The root plus one level: where autorun tricks and «open me» programs live.
            var files = new DirectoryInfo(root).EnumerateFiles().Concat(
                new DirectoryInfo(root).EnumerateDirectories().Take(50).SelectMany(d => { try { return d.EnumerateFiles().Take(200).ToList(); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; } }));
            foreach (var file in files.Take(2000).ToList())
            {
                string ext = file.Extension.ToLowerInvariant();
                bool top = file.DirectoryName?.TrimEnd('\\') == drive;
                bool autorun = top && file.Name.Equals("autorun.inf", StringComparison.OrdinalIgnoreCase);
                bool script = top && ext is ".vbs" or ".js" or ".jse" or ".wsf" or ".hta" or ".bat" or ".cmd" or ".ps1" or ".scr";
                string hidden = Path.Combine(root, Path.GetFileNameWithoutExtension(file.Name));
                bool worm = top && ext == ".lnk" && Directory.Exists(hidden) && new DirectoryInfo(hidden).Attributes.HasFlag(FileAttributes.Hidden);
                if (autorun) Remove(file, "autoarranque");
                else if (script) Remove(file, UiLang.Pick("script en la raíz", "script in root folder"));
                else if (worm) Remove(file, UiLang.Pick("acceso directo falso", "fake shortcut"));
                else if (ext is ".exe" or ".dll" or ".msi" or ".scr" or ".com" or ".sys")
                {
                    if ((Disguised(file.FullName) ?? Inflated(file.FullName) ?? Stealer(file.FullName) ?? Script(file.FullName)) is { } why) Remove(file, why);
                    else if (Signature(file.FullName) == Signed.Broken) Remove(file, UiLang.Pick("firma digital falsa o alterada", "invalid or altered digital signature"));
                    else if (Signature(file.FullName) == Signed.No) programs.Add(file);
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        // Unsigned programs: a second opinion from VirusTotal, in the background (signed ones are known publishers).
        foreach (var file in programs.Take(20))
        {
            byte[] hash;
            try { using var stream = file.OpenRead(); hash = await SHA256.HashDataAsync(stream); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            if (await VirusTotal.LookupAsync("files/" + Convert.ToHexStringLower(hash)) is not { } verdict) continue;
            if (verdict.Malicious >= VirusTotal.Threshold) Remove(file, (UiLang.English ? $"according to VirusTotal ({verdict.Malicious} antivirus)" : $"peligroso según VirusTotal ({verdict.Malicious} antivirus)"));
            else VirusTotal.Add(new VirusTotal.Entry(DateTime.Now, "USB", file.Name, verdict.Malicious, verdict.Engines, UiLang.Pick("limpio", "clean")));
        }
        VirusTotal.Add(new VirusTotal.Entry(DateTime.Now, "USB", UiLang.Pick("Memoria ", "Drive ") + drive, 0, 0, found.Count == 0 ? (UiLang.English ? $"checked: no threats found · {programs.Count} unsigned programs" : $"revisada: nada peligroso · {programs.Count} programas sin firma") : (UiLang.English ? $"checked: {found.Count} quarantined file(s)" : $"revisada: {found.Count} apartado(s)")));
        if (found.Count > 0) Alert((UiLang.English ? $"USB {drive}: NexS quarantined {found.Count} dangerous file(s). Check quarantine." : $"USB {drive}: NexS apartó {found.Count} archivo(s) peligrosos. Están en cuarentena; puedes restaurarlos en VirusTotal."));
    }

    internal enum Signed { No, Valid, Broken }

    /// <summary>
    /// Authenticode, checked by Windows itself (WinVerifyTrust): a valid signature from a trusted
    /// publisher, none, or a broken one. Broken covers forged certificates and files altered after
    /// signing (bytes appended to change the SHA-256 so antivirus databases don't recognise it).
    /// </summary>
    internal static Signed Signature(string path)
    {
        var file = new WinTrustFileInfo { cbStruct = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WinTrustFileInfo>(), pcwszFilePath = path };
        var filePtr = System.Runtime.InteropServices.Marshal.AllocHGlobal(System.Runtime.InteropServices.Marshal.SizeOf<WinTrustFileInfo>());
        try
        {
            System.Runtime.InteropServices.Marshal.StructureToPtr(file, filePtr, false);
            var data = new WinTrustData
            {
                cbStruct = (uint)System.Runtime.InteropServices.Marshal.SizeOf<WinTrustData>(),
                dwUIChoice = 2, // no UI
                fdwRevocationChecks = 0,
                dwUnionChoice = 1, // file
                pFile = filePtr,
                dwStateAction = 0,
                dwProvFlags = 0x1000 | 0x10, // cache only for revocation, no network: zero latency
            };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            uint result = WinVerifyTrust(IntPtr.Zero - 1, ref action, ref data);
            return result switch
            {
                0 => Padded(path) is true ? Signed.Broken : Signed.Valid,
                // It carries a signature that doesn't hold: altered after signing, forged or self-made
                // certificate, revoked. An old certificate that simply expired is not a lie.
                0x800B0101 => Signed.No,
                _ => Padded(path) is null ? Signed.No : Signed.Broken,

            };
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(filePtr); }
    }

    /// <summary>
    /// Bytes added after the signature (CVE-2013-3900): Windows still says «valid» by default, but the
    /// file's SHA-256 is new, so hash databases miss it. A signed PE must end where its certificate ends.
    /// </summary>
    /// <returns>null when the file carries no signature at all.</returns>
    private static bool? Padded(string path)
    {
        try
        {
            using var reader = new BinaryReader(File.OpenRead(path));
            long length = reader.BaseStream.Length;
            reader.BaseStream.Position = 0x3C;
            int pe = reader.ReadInt32();
            reader.BaseStream.Position = pe + 24;
            bool pe64 = reader.ReadUInt16() == 0x20B;
            reader.BaseStream.Position = pe + 24 + (pe64 ? 112 : 96) + 4 * 8; // data directory 4: certificates
            uint offset = reader.ReadUInt32(), size = reader.ReadUInt32();
            if (offset == 0 || size == 0) return null;
            return length - (offset + size) > 8;
        }
        catch (Exception e) when (e is IOException or EndOfStreamException or UnauthorizedAccessException) { return null; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private struct WinTrustFileInfo { public uint cbStruct; public string pcwszFilePath; public IntPtr hFile; public IntPtr pgKnownSubject; }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint cbStruct; public IntPtr pPolicyCallbackData; public IntPtr pSIPClientData; public uint dwUIChoice;
        public uint fdwRevocationChecks; public uint dwUnionChoice; public IntPtr pFile; public uint dwStateAction;
        public IntPtr hWVTStateData; public IntPtr pwszURLReference; public uint dwProvFlags; public uint dwUIContext; public IntPtr pSignatureSettings;
    }

    [System.Runtime.InteropServices.DllImport("wintrust.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WinTrustData data);

    private static readonly System.Text.RegularExpressions.Regex Paste = new(
        @"(?i)(powershell|pwsh|cmd(\.exe)?\s+/c|mshta|msiexec\s+/i\s*https?:|iwr|irm|invoke-(webrequest|restmethod|expression)|frombase64string|-enc(odedcommand)?\s+[a-z0-9+/=]{20,}|certutil\s+-urlcache|bitsadmin)",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// "Verify you are human: press Win+R and paste this": a page put a command on your clipboard.
    /// Returns why it is a trap, or null. A one-line command that downloads and runs something.
    /// </summary>
    internal static string? PasteTrap(string text)
    {
        if (text.Length is < 12 or > 4000) return null;
        string t = text.Trim();
        if (t.Contains('\n') || !Paste.IsMatch(t)) return null;
        bool downloads = t.Contains("http", StringComparison.OrdinalIgnoreCase) || t.Contains("frombase64", StringComparison.OrdinalIgnoreCase) || t.Contains("-enc", StringComparison.OrdinalIgnoreCase);
        if (!downloads) return null;
        bool hidden = t.Contains("hidden", StringComparison.OrdinalIgnoreCase) || t.Contains("-w h", StringComparison.OrdinalIgnoreCase) || t.IndexOf('#') > t.Length / 3; // «# No soy un robot» hides the command
        return hidden ? UiLang.Pick("una web te pidió ejecutar un comando escondido que descarga algo", "a site asked you to run a hidden download command") : UiLang.Pick("este comando descarga algo y lo ejecuta en tu PC", "this command downloads and runs a file on your PC");
    }
}
