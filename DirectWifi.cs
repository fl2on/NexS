using System.Runtime.InteropServices;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace NexS;

// The profile arrives over the pinned USB TLS session. The WLAN service
// encrypts the per-user key. Never put it in a file, command line or log.
internal static class DirectWifi
{
    internal static string? Profile(string pair)
    {
        if (!Regex.IsMatch(pair, @"\ADIRECT-[A-Z0-9]{2}-NexS/[a-z0-9]{8,63}\z", RegexOptions.CultureInvariant)) return null;
        var p = pair.Split('/');
        return $"""
            <WLANProfile xmlns="http://www.microsoft.com/networking/WLAN/profile/v1">
              <name>{p[0]}</name>
              <SSIDConfig><SSID><name>{p[0]}</name></SSID></SSIDConfig>
              <connectionType>ESS</connectionType>
              <connectionMode>auto</connectionMode>
              <autoSwitch>false</autoSwitch>
              <MSM><security>
                <authEncryption><authentication>WPA2PSK</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption>
                <sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>{p[1]}</keyMaterial></sharedKey>
              </security></MSM>
            </WLANProfile>
            """;
    }

    internal static bool Save(string pair)
    {
        string? xml = Profile(pair);
        if (xml == null || WlanOpenHandle(2, IntPtr.Zero, out _, out var client) != 0) return false;
        try
        {
            using (var prefs = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\NexS")) prefs.SetValue("DirectName", pair.Split('/')[0]);
            bool saved = false;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 && Guid.TryParse(nic.Id, out var id))
                    saved |= WlanSetProfile(client, ref id, 2, xml, null, true, IntPtr.Zero, out _) == 0;
            return saved;
        }
        finally { WlanCloseHandle(client, IntPtr.Zero); }
    }

    /// <summary>Joins the phone's Wi-Fi Direct network now, instead of waiting for Windows' own
    /// scan (up to a minute when disconnected): a scan for that one name, then a connect.</summary>
    internal static void Join()
    {
        using var prefs = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\NexS");
        if (prefs?.GetValue("DirectName") is not string name || WlanOpenHandle(2, IntPtr.Zero, out _, out var client) != 0) return;
        try
        {
            var ssid = new Dot11Ssid { Length = (uint)name.Length, Ssid = new byte[32] };
            System.Text.Encoding.ASCII.GetBytes(name, 0, Math.Min(32, name.Length), ssid.Ssid, 0);
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType != NetworkInterfaceType.Wireless80211 || nic.OperationalStatus == OperationalStatus.Up || !Guid.TryParse(nic.Id, out var id)) continue;
                WlanScan(client, ref id, ref ssid, IntPtr.Zero, IntPtr.Zero);
                var parameters = new ConnectionParameters { Mode = 0, Profile = name, BssType = 1 }; // by profile, infrastructure
                WlanConnect(client, ref id, ref parameters, IntPtr.Zero);
            }
        }
        finally { WlanCloseHandle(client, IntPtr.Zero); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Dot11Ssid { public uint Length; [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] Ssid; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ConnectionParameters
    {
        public int Mode;
        [MarshalAs(UnmanagedType.LPWStr)] public string Profile;
        public IntPtr Ssid, Bssids;
        public int BssType;
        public uint Flags;
    }

    [DllImport("wlanapi.dll")] private static extern uint WlanScan(IntPtr handle, ref Guid id, ref Dot11Ssid ssid, IntPtr ie, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanConnect(IntPtr handle, ref Guid id, ref ConnectionParameters parameters, IntPtr reserved);
    [DllImport("wlanapi.dll")] private static extern uint WlanOpenHandle(uint version, IntPtr reserved, out uint negotiated, out IntPtr handle);
    [DllImport("wlanapi.dll")] private static extern uint WlanCloseHandle(IntPtr handle, IntPtr reserved);
    [DllImport("wlanapi.dll", CharSet=CharSet.Unicode, ExactSpelling=true)]
    private static extern uint WlanSetProfile(IntPtr handle, ref Guid id, uint flags, string xml, string? security, bool overwrite, IntPtr reserved, out uint reason);
}
