using Microsoft.Win32;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Net;

namespace NexS;

internal static class WindowsProxy
{
    private const string Settings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const string Backup = @"Software\NexS\ProxyBackup";
    private static readonly string[] Names = ["ProxyServer", "ProxyOverride", "AutoConfigURL", "ProxyEnable"];

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr handle, int option, IntPtr buffer, int length);

    private static void Notify()
    {
        InternetSetOption(IntPtr.Zero, 39, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, 37, IntPtr.Zero, 0);
    }

    private static void Restore(RegistryKey settings)
    {
        using var backup = Registry.CurrentUser.OpenSubKey(Backup);
        if (backup == null) return;
        if (backup.GetValue("Owner") is string owner && settings.GetValue("ProxyServer") as string == owner)
        {
            foreach (var name in Names)
            {
                if (name == "AutoConfigURL" && settings.GetValue(name) != null) continue;
                if (name == "ProxyOverride" && settings.GetValue(name) as string != "<local>;127.*;localhost;[::1]") continue;
                if (name == "ProxyEnable" && settings.GetValue(name) is 0) continue;
                if (backup.GetValue(name) is { } value) settings.SetValue(name, value, backup.GetValueKind(name));
                else settings.DeleteValue(name, false);
            }
            Notify();
        }
        Registry.CurrentUser.DeleteSubKey(Backup, false);
    }

    /// <summary>Puts back proxy settings a killed NexS left behind (its helper died with it).</summary>
    internal static void RestoreLeftover()
    {
        using var mutex = new Mutex(false, @"Local\NexS.WebBridge");
        try { if (!mutex.WaitOne(0)) return; } // a live helper owns them
        catch (AbandonedMutexException) { }
        try
        {
            using var settings = Registry.CurrentUser.OpenSubKey(Settings, true);
            if (settings != null) Restore(settings);
        }
        finally { mutex.ReleaseMutex(); }
    }

    private static void Apply(RegistryKey settings, int port)
    {
        string address = $"127.0.0.1:{port}";
        using var backup = Registry.CurrentUser.CreateSubKey(Backup);
        // A proxy left by a killed NexS is not the user's: never save it as "the original", or
        // restoring would point Windows at a dead port and cut the internet.
        bool leftover = settings.GetValue("ProxyOverride") as string == "<local>;127.*;localhost;[::1]" &&
            settings.GetValue("ProxyServer") is string old && old.StartsWith("127.0.0.1:");
        foreach (var name in Names)
            if (settings.GetValue(name) is { } value && !leftover && !(value is string url && url.StartsWith("http://127.0.0.1:")))
                backup.SetValue(name, value, settings.GetValueKind(name));
        if (leftover) backup.SetValue("ProxyEnable", 0);
        backup.SetValue("Owner", address);
        backup.Flush();
        settings.SetValue("ProxyServer", address);
        settings.SetValue("ProxyOverride", "<local>;127.*;localhost;[::1]");
        settings.DeleteValue("AutoConfigURL", false);
        settings.SetValue("ProxyEnable", 1);
        Notify();
    }

    internal static void Run(int pid, int port, string stopName)
    {
        using var mutex = new Mutex(false, @"Local\NexS.WebBridge");
        try { if (!mutex.WaitOne(3000)) return; }
        catch (AbandonedMutexException) { }
        using var settings = Registry.CurrentUser.OpenSubKey(Settings, true)!;
        Restore(settings);
        using var parent = Process.GetProcessById(pid);
        using var stop = EventWaitHandle.OpenExisting(stopName);
        using var bridge = new WebBridge(port);
        try
        {
            if (!OwnsListener(pid, port) || parent.HasExited || stop.WaitOne(0)) return;
            Apply(settings, bridge.Port);
            int missed = 0;
            while (!stop.WaitOne(750) && !parent.HasExited)
            {
                missed = OwnsListener(pid, port) ? 0 : missed + 1;
                if (missed >= 2) break;
                if (settings.GetValue("ProxyServer") as string != $"127.0.0.1:{bridge.Port}" ||
                    settings.GetValue("ProxyEnable") is not 1 || settings.GetValue("AutoConfigURL") != null) break;
            }
        }
        finally
        {
            Restore(settings);
            mutex.ReleaseMutex();
        }
    }

    [DllImport("iphlpapi.dll")]
    private static extern int GetExtendedTcpTable(IntPtr table, ref int size, bool sort, int family, int tableClass, int reserved);

    private static bool OwnsListener(int pid, int port)
    {
        int bytes = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref bytes, false, 2, 3, 0);
        if (bytes < 4) return false;
        var table = Marshal.AllocHGlobal(bytes);
        try
        {
            if (GetExtendedTcpTable(table, ref bytes, false, 2, 3, 0) != 0) return false;
            // MIB_TCPTABLE_OWNER_PID starts with a count followed by six DWORDs per IPv4 listener.
            int count = Marshal.ReadInt32(table);
            for (int i = 0; i < count; i++)
            {
                var row = table + 4 + i * 24;
                if (Marshal.ReadInt32(row, 20) == pid && Marshal.ReadInt32(row, 4) == 0x0100007f &&
                    (ushort)IPAddress.NetworkToHostOrder(Marshal.ReadInt16(row, 8)) == port) return true;
            }
            return false;
        }
        finally { Marshal.FreeHGlobal(table); }
    }
}
