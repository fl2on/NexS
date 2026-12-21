using System.Runtime.InteropServices;
using System.Text;

namespace NexS;

// Inspect the actual ADB parent chain, including composite devices. A PCI ID
// alone does not establish the link's negotiated speed or its latency.
internal static class UsbTopology
{
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, uint capacity, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern uint CM_Get_DevNode_Registry_PropertyW(uint node, uint property, out uint type, StringBuilder data, ref uint bytes, uint flags);

    internal static string Describe(string path)
    {
        var parts = path.Split('#');
        if (parts.Length < 4) return "";
        string id = $@"USB\{parts[1]}\{parts[2]}";
        if (CM_Locate_DevNodeW(out uint node, id, 0) != 0) return "";
        int hubs = 0;
        var value = new StringBuilder(512);
        string port = "";
        for (int i = 0; i < 16; i++)
        {
            uint len = 1024;
            if (CM_Get_DevNode_Registry_PropertyW(node, 14, out _, value, ref len, 0) == 0)
            {
                var m = System.Text.RegularExpressions.Regex.Match(value.ToString(), @"Port_#0*([1-9]\d*)");
                if (m.Success && port.Length == 0) port = " · puerto " + m.Groups[1].Value;
            }
            if (CM_Get_Parent(out var parent, node, 0) != 0) break;
            node = parent;
            if (CM_Get_Device_IDW(node, value, 512, 0) != 0) break;
            string parentId = value.ToString().ToUpperInvariant();
            if (parentId.StartsWith(@"PCI\"))
            {
                string controller = parentId.StartsWith(@"PCI\VEN_8086&DEV_51ED") ? "Intel 51ED (chipset)"
                    : parentId.StartsWith(@"PCI\VEN_8086&DEV_461E") ? "Intel 461E (Thunderbolt)" : "USB";
                return controller + port + (hubs == 0 ? UiLang.Pick(" · sin hubs externos", " · without external hubs") : (UiLang.English ? $" · intermediate hubs {hubs}" : $" · hubs intermedios {hubs}"));
            }
            if (!parentId.StartsWith(@"USB\") || parentId.StartsWith(@"USB\ROOT_HUB")) continue;
            len = 1024;
            if (CM_Get_DevNode_Registry_PropertyW(node, 5, out _, value, ref len, 0) == 0 &&
                value.ToString().StartsWith("USBHUB", StringComparison.OrdinalIgnoreCase)) hubs++;
        }
        return "";
    }
}
