using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;

namespace NexS;

/// <summary>
/// VirusTotal with the user's own key. It never sits in the way: nothing waits for an answer.
/// Only two things are asked about: programs you download (by hash, the file is never uploaded)
/// and sites the adapter finds «ultra suspicious» (cheap TLD + brand name + lure word…). Normal
/// browsing never reaches VirusTotal. A verdict needs 3 or more engines, to avoid false alarms, and
/// every block can be undone (restore the file, allow the site).
/// Free keys allow 4 lookups a minute and 500 a day; past that NexS keeps its local checks and
/// resumes the next day (VirusTotal's day starts at 00:00 UTC).
/// </summary>
internal static class VirusTotal
{
    internal const int DailyLimit = 500, Threshold = 3;
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS");
    private static readonly string KeyFile = Path.Combine(Folder, "virustotal.key");
    private static readonly string HistoryFile = Path.Combine(Folder, "virustotal.json");
    private static readonly string BlockFile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "virustotal-bloqueados.txt");
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly SemaphoreSlim Gate = new(1);
    private static DateTime pausedUntil;
    private static System.Threading.Timer? watcher;

    internal sealed record Entry(DateTime Time, string Kind, string Name, int Malicious, int Engines, string Action, string? Path = null);

    internal static readonly List<Entry> History = Load();

    internal static string? Key
    {
        get { try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(KeyFile), null, DataProtectionScope.CurrentUser)); } catch (Exception e) when (e is IOException or CryptographicException or UnauthorizedAccessException) { return null; } }
        set
        {
            if (string.IsNullOrWhiteSpace(value)) { try { File.Delete(KeyFile); } catch (IOException) { } return; }
            Directory.CreateDirectory(Folder);
            File.WriteAllBytes(KeyFile, ProtectedData.Protect(Encoding.UTF8.GetBytes(value.Trim()), null, DataProtectionScope.CurrentUser));
        }
    }

    /// <summary>Lookups used today (UTC day), kept in the registry.</summary>
    internal static int UsedToday
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\NexS");
            return key?.GetValue("VtDay") as string == DateTime.UtcNow.ToString("yyyy-MM-dd") && key.GetValue("VtUsed") is int used ? used : 0;
        }
        private set
        {
            using var key = Registry.CurrentUser.CreateSubKey(@"Software\NexS");
            key.SetValue("VtDay", DateTime.UtcNow.ToString("yyyy-MM-dd"));
            key.SetValue("VtUsed", value, RegistryValueKind.DWord);
        }
    }

    internal static string State =>
        Key == null ? UiLang.Pick("Sin clave: solo el análisis local de NexS.", "No key · Local checks only.")
        : UsedToday >= DailyLimit ? (UiLang.English ? $"Daily limit reached ({DailyLimit}). Local checks continue. Queries resume at {DateTime.UtcNow.Date.AddDays(1).ToLocalTime():HH:mm}." : $"Límite diario alcanzado ({DailyLimit}). NexS sigue con su análisis local y vuelve a consultar a las {DateTime.UtcNow.Date.AddDays(1).ToLocalTime():HH:mm}.")
        : DateTime.Now < pausedUntil ? (UiLang.English ? $"VirusTotal paused queries until {pausedUntil:HH:mm}; local checks continue." : $"VirusTotal pidió una pausa. Se reanuda a las {pausedUntil:HH:mm}; mientras, análisis local.")
        : (UiLang.English ? $"Active · {UsedToday} of {DailyLimit} queries today." : $"Activo · {UsedToday} de {DailyLimit} consultas hoy.");

    internal static async Task<string?> TestKeyAsync(string key)
    {
        key = key.Trim();
        if (!System.Text.RegularExpressions.Regex.IsMatch(key, "^[0-9a-f]{64}$")) return UiLang.Pick("La clave de VirusTotal tiene 64 caracteres (0-9, a-f).", "Enter a 64-character hexadecimal VirusTotal key.");
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.virustotal.com/api/v3/users/" + key);
            request.Headers.Add("x-apikey", key);
            using var response = await Http.SendAsync(request);
            return response.IsSuccessStatusCode ? null : (int)response.StatusCode == 401 ? UiLang.Pick("VirusTotal no reconoce esa clave.", "Invalid VirusTotal key.") : (UiLang.English ? $"VirusTotal returned {(int)response.StatusCode}." : $"VirusTotal respondió {(int)response.StatusCode}.");
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return UiLang.Pick("Sin conexión con VirusTotal.", "Can't reach VirusTotal."); }
    }

    /// <summary>(malicious, engines) for "files/sha256" or "domains/name"; null when unknown, out of quota or unreachable.</summary>
    // Answers kept for a week (file and domain verdicts barely change): the same site or file never spends twice.
    private static readonly string CacheFile = Path.Combine(Folder, "virustotal-cache.json");
    private static readonly Dictionary<string, (DateTime At, int Malicious, int Engines)> Cache = LoadCache();

    private static Dictionary<string, (DateTime, int, int)> LoadCache()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, int[]>>(File.ReadAllText(CacheFile)) ?? [];
            return saved.Where(e => e.Value.Length == 3).ToDictionary(e => e.Key, e => (new DateTime(e.Value[0] * TimeSpan.TicksPerDay + 0L), e.Value[1], e.Value[2]));
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>True when this was looked up in the last 7 days (nothing is spent asking again).</summary>
    internal static bool Known(string what) { lock (Cache) return Cache.TryGetValue(what, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromDays(7); }

    // What the antivirus that flag a file call it ("Microsoft: Trojan:Win32/…"), kept with the cache.
    private static readonly string NamesFile = Path.Combine(Folder, "virustotal-nombres.json");
    private static readonly Dictionary<string, string[]> NameCache = LoadNames();

    private static Dictionary<string, string[]> LoadNames()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string[]>>(File.ReadAllText(NamesFile)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    internal static string[]? Names(string what) { lock (NameCache) return NameCache.GetValueOrDefault(what); }

    internal static async Task<(int Malicious, int Engines)?> LookupAsync(string what)
    {
        lock (Cache)
            if (Cache.TryGetValue(what, out var hit) && DateTime.UtcNow - hit.At < TimeSpan.FromDays(7) && (hit.Malicious == 0 || Names(what) != null)) return (hit.Malicious, hit.Engines);
        var answer = await AskAsync(what);
        if (answer is { } found)
            lock (Cache)
            {
                Cache[what] = (DateTime.UtcNow.Date, found.Malicious, found.Engines);
                foreach (var old in Cache.Where(e => DateTime.UtcNow - e.Value.At > TimeSpan.FromDays(7)).Select(e => e.Key).ToList()) Cache.Remove(old);
                try { File.WriteAllText(CacheFile, JsonSerializer.Serialize(Cache.ToDictionary(e => e.Key, e => new[] { (int)(e.Value.At.Ticks / TimeSpan.TicksPerDay), e.Value.Malicious, e.Value.Engines }))); }
                catch (IOException) { }
            }
        return answer;
    }

    private static async Task<(int Malicious, int Engines)?> AskAsync(string what)
    {
        if (Key is not { } key || UsedToday >= DailyLimit || DateTime.Now < pausedUntil) return null;
        await Gate.WaitAsync();
        try
        {
            UsedToday++;
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.virustotal.com/api/v3/" + what);
            request.Headers.Add("x-apikey", key);
            using var response = await Http.SendAsync(request);
            if ((int)response.StatusCode == 429) { pausedUntil = DateTime.Now.AddHours(1); return null; }
            if (!response.IsSuccessStatusCode) return null; // 404 = VirusTotal never saw it
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var stats = doc.RootElement.GetProperty("data").GetProperty("attributes").GetProperty("last_analysis_stats");
            int malicious = stats.GetProperty("malicious").GetInt32();
            int engines = 0;
            foreach (var value in stats.EnumerateObject()) engines += value.Value.GetInt32();
            if (malicious > 0)
            {
                var attributes = doc.RootElement.GetProperty("data").GetProperty("attributes");
                var names = new List<string>();
                if (attributes.TryGetProperty("popular_threat_classification", out var popular) && popular.TryGetProperty("suggested_threat_label", out var label))
                    names.Add(label.GetString() ?? "");
                if (attributes.TryGetProperty("last_analysis_results", out var results))
                    foreach (var engine in results.EnumerateObject())
                        if (engine.Value.GetProperty("category").GetString() == "malicious" && engine.Value.GetProperty("result").GetString() is { Length: > 0 } verdict)
                            names.Add($"{engine.Name}: {verdict}");
                lock (NameCache)
                {
                    NameCache[what] = names.Where(n => n.Length > 0).Take(6).ToArray();
                    try { File.WriteAllText(NamesFile, JsonSerializer.Serialize(NameCache)); } catch (IOException) { }
                }
            }
            return (malicious, engines);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
        finally { _ = Task.Delay(15000).ContinueWith(_ => Gate.Release()); } // 4 a minute
    }

    internal static void Add(Entry entry)
    {
        lock (History)
        {
            // The same site or file again within a day: one line, not one per check.
            if (History.Any(h => h.Kind == entry.Kind && h.Name == entry.Name && h.Action == entry.Action && entry.Time - h.Time < TimeSpan.FromDays(1))) return;
            History.Add(entry);
            if (History.Count > 200) History.RemoveAt(0);
            try { File.WriteAllText(HistoryFile, JsonSerializer.Serialize(History)); } catch (IOException) { }
        }
    }

    private static List<Entry> Load()
    {
        try { return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(HistoryFile)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Asks about the suspicious sites the adapter lists in stats.json, in the background.</summary>
    internal static void Watch()
    {
        string stats = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "stats.json");
        bool busy = false;
        watcher = new System.Threading.Timer(async _ =>
        {
            if (busy || Key == null) return;
            busy = true;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(stats));
                if (!doc.RootElement.TryGetProperty("suspects", out var list) || list.ValueKind != JsonValueKind.Array) return;
                foreach (var item in list.EnumerateArray())
                {
                    string name = item.GetString() ?? "";
                    bool known;
                    lock (History) known = History.Any(e => e.Kind == "Web" && e.Name == name);
                    if (known || name.Length == 0) continue;
                    if (await LookupAsync("domains/" + name) is not { } verdict) return; // quota or offline: try later
                    bool bad = verdict.Malicious >= Threshold;
                    if (bad) SetBlocked(name, true);
                    Add(new Entry(DateTime.Now, "Web", name, verdict.Malicious, verdict.Engines, bad ? UiLang.Pick("bloqueado", "blocked") : UiLang.Pick("limpio", "clean")));
                }
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
            finally { busy = false; }
        }, null, 5000, 5000);
    }

    /// <summary>Adds or removes a site from the list the adapter blocks (with its «continuar» page).</summary>
    internal static void SetBlocked(string name, bool blocked)
    {
        try
        {
            var lines = File.Exists(BlockFile) ? File.ReadAllLines(BlockFile).Where(l => l.Length > 0).ToHashSet() : [];
            if (blocked) lines.Add(name); else lines.Remove(name);
            File.WriteAllLines(BlockFile, lines);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Undoes a verdict: the site is allowed again, or the file goes back where it was.</summary>
    internal static void Undo(Entry entry)
    {
        if (entry.Kind == "Web") SetBlocked(entry.Name, false);
        else if (entry.Path is { } quarantined && File.Exists(quarantined))
        {
            string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            File.Move(quarantined, Path.Combine(home, entry.Name), overwrite: false);
        }
        lock (History)
        {
            int index = History.IndexOf(entry);
            if (index >= 0) History[index] = entry with { Action = entry.Kind == "Web" ? UiLang.Pick("permitido por ti", "allowed by you") : UiLang.Pick("restaurado por ti", "restored by you") };
            try { File.WriteAllText(HistoryFile, JsonSerializer.Serialize(History)); } catch (IOException) { }
        }
    }
}
