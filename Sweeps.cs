using System.Text.Json;
using System.Text.RegularExpressions;

namespace NexS;

/// <summary>
/// Where stealers hide after the first run:
/// - Discord's desktop_core index.js: the real one is a single line; token loggers append code that
///   sends your token on every start. NexS puts the original line back (the injected one goes to quarantine).
/// - Browser extensions installed outside the store that can read every site and your cookies, or that
///   carry webhook/token-grabbing code.
/// Runs at start and every 30 minutes; reads files only, nothing runs.
/// </summary>
internal static class Sweeps
{
    internal sealed record Finding(string Kind, string Name, string Why);

    internal static List<Finding> Last { get; private set; } = [];

    private static System.Threading.Timer? timer;

    internal static void Watch() => timer = new System.Threading.Timer(_ =>
    {
        try
        {
            // Background work never competes with your games or apps: lowest priority, and the browser
            // extensions (the slow part) are only read again when one was added or updated.
            Thread.CurrentThread.Priority = ThreadPriority.Lowest;
            long stamp = ExtensionsStamp();
            var found = Discord().Concat(stamp != lastStamp ? Extensions() : Last.Where(f => f.Kind != "Discord")).ToList();
            lastStamp = stamp;
            foreach (var f in found.Where(f => !Last.Any(l => l.Name == f.Name && l.Why == f.Why)))
                Guard.Alert($"{f.Kind}: {f.Name} · {f.Why}");
            Last = found;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        finally { Thread.CurrentThread.Priority = ThreadPriority.Normal; }
    }, null, TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(30));

    private static long lastStamp;

    /// <summary>Newest change time of any browser's extension folders: cheap (a few directory reads).</summary>
    private static long ExtensionsStamp()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        long newest = 0;
        foreach (string browser in new[] { @"Google\Chrome\User Data", @"Microsoft\Edge\User Data", @"BraveSoftware\Brave-Browser\User Data", @"Opera Software\Opera Stable", @"Vivaldi\User Data" })
        {
            string data = Path.Combine(local, browser);
            if (!Directory.Exists(data)) continue;
            foreach (string profile in Directory.EnumerateDirectories(data))
            {
                string extensions = Path.Combine(profile, "Extensions");
                if (Directory.Exists(extensions)) newest = Math.Max(newest, Directory.GetLastWriteTimeUtc(extensions).Ticks);
            }
            if (Directory.Exists(Path.Combine(data, "Extensions"))) newest = Math.Max(newest, Directory.GetLastWriteTimeUtc(Path.Combine(data, "Extensions")).Ticks);
        }
        return newest;
    }

    private const string CleanCore = "module.exports = require('./core.asar');";

    internal static IEnumerable<Finding> Discord()
    {
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        foreach (string app in new[] { "Discord", "DiscordCanary", "DiscordPTB", "DiscordDevelopment" })
        {
            string root = Path.Combine(roaming, app);
            if (!Directory.Exists(root)) continue;
            foreach (string index in Directory.EnumerateFiles(root, "index.js", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 6 }))
            {
                if (!index.Contains(@"\discord_desktop_core\", StringComparison.OrdinalIgnoreCase)) continue;
                string text = File.ReadAllText(index).Trim();
                if (text == CleanCore || text.Length < 60) continue;
                Directory.CreateDirectory(Guard.Quarantine);
                File.Copy(index, Path.Combine(Guard.Quarantine, $"{DateTime.Now:yyyyMMdd-HHmmss} {app} index.js.bloqueado"), true);
                File.WriteAllText(index, CleanCore);
                yield return new Finding("Discord", app, UiLang.Pick("tenía código inyectado que roba tu token; NexS lo quitó. Cambia tu contraseña de Discord", "had injected code that steals your token; NexS removed it. Change your Discord password"));
            }
        }
    }

    private static readonly Regex Grab = new(@"discord(app)?\.com/api/webhooks|api\.telegram\.org/bot|dQw4w9WgXcQ|[\w-]{24}\.[\w-]{6}\.[\w-]{27,}", RegexOptions.Compiled);

    internal static IEnumerable<Finding> Extensions()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var browsers = new Dictionary<string, string>
        {
            ["Chrome"] = @"Google\Chrome\User Data", ["Edge"] = @"Microsoft\Edge\User Data", ["Brave"] = @"BraveSoftware\Brave-Browser\User Data",
            ["Opera"] = @"Opera Software\Opera Stable", ["Vivaldi"] = @"Vivaldi\User Data",
        };
        foreach (var (browser, sub) in browsers)
        {
            string data = Path.Combine(local, sub);
            if (!Directory.Exists(data)) continue;
            foreach (string manifest in Directory.EnumerateFiles(data, "manifest.json", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, MaxRecursionDepth = 5 }))
            {
                if (!manifest.Contains(@"\Extensions\", StringComparison.OrdinalIgnoreCase)) continue;
                Finding? finding = null;
                try
                {
                    using var json = JsonDocument.Parse(File.ReadAllText(manifest));
                    var m = json.RootElement;
                    string name = m.TryGetProperty("name", out var n) ? n.GetString() ?? "?" : "?";
                    bool store = m.TryGetProperty("update_url", out var u) && (u.GetString() ?? "").Contains("google.com") || (u.ValueKind == JsonValueKind.String && (u.GetString() ?? "").Contains("microsoft.com"));
                    string perms = string.Join(' ', new[] { "permissions", "host_permissions", "optional_permissions" }
                        .Where(k => m.TryGetProperty(k, out var a) && a.ValueKind == JsonValueKind.Array)
                        .SelectMany(k => m.GetProperty(k).EnumerateArray().Select(x => x.ToString())));
                    bool everywhere = perms.Contains("<all_urls>") || perms.Contains("*://*/*") || perms.Contains("http://*/*");
                    bool code = Directory.EnumerateFiles(Path.GetDirectoryName(manifest)!, "*.js", SearchOption.AllDirectories).Take(100)
                        .Any(f => new FileInfo(f).Length < 1 << 20 && Grab.IsMatch(File.ReadAllText(f)));
                    if (code) finding = new(browser, name, UiLang.Pick("extensión con código que envía tokens o datos a Discord/Telegram: quítala", "extension with code that sends tokens or data to Discord / Telegram: remove it"));
                    // off-store + cookies alone also matched Microsoft's own add-ons; only add it with the strong signs
                    else if (!store && everywhere && perms.Contains("cookies") && (perms.Contains("debugger") || perms.Contains("nativeMessaging")) && !m.TryGetProperty("key", out _))
                        finding = new(browser, name, UiLang.Pick("instalada fuera de la tienda y puede leer tus cookies en todas las webs: quítala si no la conoces", "installed outside the store and can read cookies on every site. Remove it if you don’t recognize it"));
                }
                catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { }
                if (finding != null && !finding.Name.StartsWith("__MSG_")) yield return finding;
                else if (finding != null) yield return finding with { Name = Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(manifest))!) };
            }
        }
    }
}
