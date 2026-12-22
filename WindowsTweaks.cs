using System.Text.Json;

namespace NexS;

/// <summary>
/// Privacy tweaks for Windows, in the spirit of winutil but reversible one by one. The NexS service
/// (which has the rights) applies them from windows.json; it only knows a fixed list of policies.
/// </summary>
internal static class WindowsTweaks
{
    private static readonly string File = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "windows.json");

    private static Dictionary<string, bool> Read()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, bool>>(System.IO.File.ReadAllText(File)) ?? []; }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }

    // Same policies as the service (tun/tweaks.go): one value per tweak is enough to tell its real state.
    private static readonly Dictionary<string, (string Key, string Value, int On)> Policies = new()
    {
        ["telemetry"] = (@"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0),
        ["activity"] = (@"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0),
        ["delivery"] = (@"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0),
        ["location"] = (@"SOFTWARE\Policies\Microsoft\Windows\AppPrivacy", "LetAppsAccessLocation", 2),
        ["ransom"] = (@"SOFTWARE\Policies\Microsoft\Windows Defender\Windows Defender Exploit Guard\Controlled Folder Access", "EnableControlledFolderAccess", 1),
        ["ads"] = (@"SOFTWARE\Policies\Microsoft\Windows\CloudContent", "DisableWindowsConsumerFeatures", 1),
    };

    /// <summary>What Windows really has now (set by NexS, another tool or a company policy), not what NexS last asked for.</summary>
    internal static bool Get(string name)
    {
        if (!Policies.TryGetValue(name, out var p)) return Read().GetValueOrDefault(name);
        using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(p.Key);
        return key?.GetValue(p.Value) is int value && value == p.On;
    }

    internal static void Set(string name, bool on)
    {
        var all = Read();
        if (all.TryGetValue(name, out bool was) && was == on && Get(name) == on) return; // nothing changes: don't touch Windows
        all[name] = on;
        try { System.IO.File.WriteAllText(File, JsonSerializer.Serialize(all)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>Deletes temp files older than a day (in use ones are skipped). Returns bytes freed.</summary>
    internal static long CleanTemp()
    {
        long freed = 0;
        foreach (var file in new DirectoryInfo(Path.GetTempPath()).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true }))
        {
            try
            {
                if (file.LastWriteTime > DateTime.Now.AddDays(-1)) continue;
                long size = file.Length;
                file.Delete();
                freed += size;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return freed;
    }
}
