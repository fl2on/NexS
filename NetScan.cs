using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;

namespace NexS;

/// <summary>
/// «Seguridad de tu red»: a quick look at the network the PC is on. What protects the Wi-Fi (open,
/// WEP, WPA2, WPA3), what it can do (Wi-Fi 4/5/6/7, band, signal, speed), whether someone is
/// impersonating the router (ARP spoofing), whether Windows treats it as public, and which of your
/// programs answer to the whole network. Reads only; nothing is sent anywhere.
/// </summary>
internal static class NetScan
{
    internal sealed record Check(bool Ok, string Title, string Detail);

    internal static List<Check> Run()
    {
        var checks = new List<Check>();
        WiFi(checks);
        Spoofing(checks);
        Profile(checks);
        int open = Ports.Listening().Count(l => l.Protocol.StartsWith("TCP") && l.Address is "0.0.0.0" or "::" or "[::]" && l.Path != null && !l.Path.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.Windows), StringComparison.OrdinalIgnoreCase));
        checks.Add(open == 0
            ? new(true, "Ningún programa tuyo abierto a la red", "Nadie en esta red puede conectarse a tus apps.")
            : new(false, $"{open} puerto(s) abiertos a la red", "Otros equipos de esta red pueden intentar conectarse a ellos. Revísalos en Puertos."));
        return checks;
    }

    private static string Netsh(string args)
    {
        using var p = Process.Start(new ProcessStartInfo("netsh", args) { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true, StandardOutputEncoding = System.Text.Encoding.UTF8 })!;
        string text = p.StandardOutput.ReadToEnd();
        p.WaitForExit(5000);
        return text;
    }

    private static void WiFi(List<Check> checks)
    {
        string text = Netsh("wlan show interfaces");
        string Field(params string[] names)
        {
            foreach (string name in names)
            {
                var m = Regex.Match(text, @"^\s*" + Regex.Escape(name) + @"\s*:\s*(.+)$", RegexOptions.Multiline | RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value.Trim();
            }
            return "";
        }
        string auth = Field("Authentication", "Autenticación", "Autenticaci�n");
        if (auth.Length == 0)
        {
            bool denied = text.Contains("ms-settings:privacy-location") || text.Contains("location", StringComparison.OrdinalIgnoreCase);
            checks.Add(new(true, denied ? "Wi-Fi: Windows oculta sus datos" : "Sin Wi-Fi en esta PC",
                denied ? "Windows solo los muestra con la ubicación activada para apps de escritorio. Tu tráfico va por el móvil con la protección de NexS." : "Conectada por cable o por el móvil: no hay Wi-Fi que revisar."));
            return;
        }
        string ssid = Field("SSID"), radio = Field("Radio type", "Tipo de radio"), band = Field("Band", "Banda"), channel = Field("Channel", "Canal"),
            signal = Field("Signal", "Señal", "Se�al"), rate = Field("Receive rate (Mbps)", "Velocidad de recepción (Mbps)", "Velocidad de recepci�n (Mbps)");
        bool weak = auth.Contains("Open", StringComparison.OrdinalIgnoreCase) || auth.Contains("Abierta", StringComparison.OrdinalIgnoreCase) || auth.Contains("WEP");
        bool wpa3 = auth.Contains("WPA3");
        checks.Add(new(!weak, $"Wi-Fi «{ssid}»: {auth}",
            weak ? "Cualquiera cerca puede leer lo que no vaya cifrado. Usa la VPN o el móvil." : wpa3 ? "La protección más fuerte que existe hoy para Wi-Fi." : "Segura si la contraseña es larga. WPA3 sería aún mejor si tu router lo tiene."));
        string generation = radio switch
        {
            var r when r.Contains("be") => "Wi-Fi 7",
            var r when r.Contains("ax") => "Wi-Fi 6",
            var r when r.Contains("ac") => "Wi-Fi 5",
            var r when r.EndsWith('n') => "Wi-Fi 4",
            _ => "Wi-Fi antiguo",
        };
        checks.Add(new(true, $"{generation} ({radio})" + (band.Length > 0 ? $" · {band}" : ""),
            string.Join(" · ", new[] { channel.Length > 0 ? "canal " + channel : "", signal.Length > 0 ? "señal " + signal : "", rate.Length > 0 ? rate + " Mbps de enlace" : "" }.Where(x => x.Length > 0))));
    }

    /// <summary>ARP spoofing: the router's hardware address also answering for other IPs means someone is in the middle.</summary>
    private static void Spoofing(List<Check> checks)
    {
        var gateway = NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().GatewayAddresses).Select(g => g.Address.ToString()).FirstOrDefault(a => a.Contains('.') && a != "0.0.0.0");
        if (gateway == null) return;
        using var p = Process.Start(new ProcessStartInfo("arp", "-a") { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true })!;
        string text = p.StandardOutput.ReadToEnd();
        var table = Regex.Matches(text, @"(\d+\.\d+\.\d+\.\d+)\s+([0-9a-f]{2}(-[0-9a-f]{2}){5})", RegexOptions.IgnoreCase)
            .Select(m => (Ip: m.Groups[1].Value, Mac: m.Groups[2].Value.ToLowerInvariant())).Where(e => e.Mac != "ff-ff-ff-ff-ff-ff" && !e.Mac.StartsWith("01-00-5e")).ToList();
        var mac = table.FirstOrDefault(e => e.Ip == gateway).Mac;
        if (mac == null) return;
        var twins = table.Where(e => e.Mac == mac && e.Ip != gateway).Select(e => e.Ip).Distinct().ToList();
        checks.Add(twins.Count == 0
            ? new(true, "Nadie se hace pasar por tu router", $"El router {gateway} tiene una dirección única en la red.")
            : new(false, "Alguien podría estar espiando la red", $"{string.Join(", ", twins)} usa la misma dirección física que tu router ({gateway}). Es la técnica para interceptar tráfico: usa la VPN."));
    }

    /// <summary>Public or private network: a «private» café Wi-Fi shows your PC and shared folders to everyone there.</summary>
    private static void Profile(List<Check> checks)
    {
        try
        {
            dynamic list = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"))!)!;
            foreach (dynamic network in list.GetNetworks(1)) // connected
            {
                int category = network.GetCategory();
                string name = network.GetName();
                checks.Add(category == 0
                    ? new(true, $"«{name}» es red pública", "Windows no muestra tu PC ni tus carpetas compartidas a otros equipos.")
                    : new(category == 2, $"«{name}» es red privada", "Otros equipos de esta red pueden ver tu PC. Si no es tu casa, cámbiala a pública en Configuración › Red."));
            }
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException) { }
    }
}
