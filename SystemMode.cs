using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Win32;

namespace NexS;

/// <summary>Saved choices, in HKCU\Software\NexS.</summary>
internal static class Prefs
{
    private const string Key = @"Software\NexS";
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";

    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";

    internal static bool Get(string name, bool fallback)
    {
        using var key = Registry.CurrentUser.OpenSubKey(Key);
        return key?.GetValue(name) is int value ? value != 0 : fallback;
    }

    internal static void Set(string name, bool value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        key.SetValue(name, value ? 1 : 0, RegistryValueKind.DWord);
    }

    internal static bool WizardDone { get => Get("WizardDone", false); set => Set("WizardDone", value); }
    internal static bool SystemWide { get => Get("SystemWide", true); set => Set("SystemWide", value); }
    internal static bool Notifications { get => Get("Notifications", true); set => Set("Notifications", value); }
    internal static bool AutoClean { get => Get("ShareCopies", true); set => Set("ShareCopies", value); }
    internal static bool SafeDocs { get => Get("SafeDocs", true); set => Set("SafeDocs", value); }
    /// <summary>Monthly limit for the phone's data in GB (0 = none) and whether NexS disconnects at it.</summary>
    internal static int DataLimitGb
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(Key); return key?.GetValue("DataLimitGb") is int value ? value : 0; }
        set { using var key = Registry.CurrentUser.CreateSubKey(Key); key.SetValue("DataLimitGb", value, RegistryValueKind.DWord); }
    }
    internal static bool CutAtLimit { get => Get("CutAtLimit", false); set => Set("CutAtLimit", value); }

    internal static bool StartWithWindows
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(Run);
            using var approved = Registry.CurrentUser.OpenSubKey(Approved);
            // Task Manager and Settings turn an entry off here (odd first byte) and leave the Run value.
            return key?.GetValue("NexS") != null && !(approved?.GetValue("NexS") is byte[] { Length: > 0 } state && (state[0] & 1) == 1);
        }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(Run);
            if (value) key.SetValue("NexS", $"\"{Application.ExecutablePath}\" --tray");
            else key.DeleteValue("NexS", false);
            using var approved = Registry.CurrentUser.OpenSubKey(Approved, true);
            approved?.DeleteValue("NexS", false);
        }
    }
}

/// <summary>
/// The NexS adapter: nexs-tun.exe runs as a Windows service installed once (one UAC
/// prompt), so the adapter is always present and every later start needs no permission. The
/// service routes traffic only while this NexS.exe listens on the link's SOCKS port.
/// </summary>
internal sealed class SystemMode : IDisposable
{
    private static string Helper => Path.Combine(AppContext.BaseDirectory, "nexs-tun.exe");

    internal static bool Available => File.Exists(Helper) && File.Exists(Path.Combine(AppContext.BaseDirectory, "wintun.dll"));

    internal bool Running => Installed(null) && NetworkInterface.GetAllNetworkInterfaces().Any(n => n.Name == "NexS");

    private static bool Installed(int? port)
    {
        using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\NexS");
        return key?.GetValue("ImagePath") is string path &&
            path.StartsWith($"\"{Helper}\" service ", StringComparison.OrdinalIgnoreCase) &&
            (port == null || path.EndsWith($" service {port}", StringComparison.Ordinal));
    }

    /// <summary>Returns null on success, otherwise a message for the user.</summary>
    internal string? Start(int socksPort)
    {
        if (!Available) return UiLang.Pick("Falta nexs-tun.exe o wintun.dll junto a NexS.exe.", "Missing nexs-tun.exe or wintun.dll next to NexS.exe.");
        if (Installed(socksPort))
        {
            if (Running) return null;
            // Installed but stopped: the user may start it without administrator rights.
            using (var sc = Process.Start(new ProcessStartInfo("sc.exe", "start NexS") { CreateNoWindow = true, UseShellExecute = false }))
                sc?.WaitForExit(5000);
            for (int i = 0; i < 20 && !Running; i++) Thread.Sleep(250);
            if (Running) return null;
        }
        return Elevated($"install {socksPort}") ? null : UiLang.Pick("Sin permiso de administrador: solo el navegador y las apps con proxy usan el teléfono.", "Without administrator access, only browsers and proxy-enabled apps use the phone.");
    }

    /// <summary>Removes the adapter and its service (the user turned system mode off).</summary>
    internal void Stop()
    {
        if (Installed(null)) Elevated("uninstall");
    }

    private static bool Elevated(string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(Helper)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                Arguments = arguments,
            });
            process?.WaitForExit(20000);
            return process is { HasExited: true, ExitCode: 0 };
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // 1223: UAC declined
    }

    public void Dispose() { } // the service stays; with NexS closed it routes nothing

    /// <summary>Names the Windows adapter that reaches the phone: USB, Wi-Fi Direct, Wi-Fi or Ethernet.</summary>
    internal static string Transport(IPAddress phone)
    {
        var target = phone.GetAddressBytes();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var item in nic.GetIPProperties().UnicastAddresses)
            {
                if (item.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var own = item.Address.GetAddressBytes();
                var mask = item.IPv4Mask.GetAddressBytes();
                bool same = true;
                for (int i = 0; i < 4; i++) same &= (own[i] & mask[i]) == (target[i] & mask[i]);
                if (!same) continue;
                string text = (nic.Description + " " + nic.Name).ToLowerInvariant();
                if (text.Contains("ndis") || text.Contains("usb") || text.Contains("android")) return "USB";
                if (text.Contains("direct")) return "Wi-Fi Direct";
                return nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? "Wi-Fi" : "Ethernet";
            }
        }
        return UiLang.Pick("red local", "Local network");
    }
}
