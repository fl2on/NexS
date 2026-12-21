using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace NexS;

/// <summary>
/// WireGuard configs (any provider) for the phone's VPN. Imported here by dropping the
/// .conf on the window, checked strictly, kept encrypted for this Windows user (DPAPI), and sent to
/// the phone over the link. The phone checks it again with the same rules before using it.
/// </summary>
internal static partial class WireGuard
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS", "vpn");
    private static string PendingFile => Path.Combine(Folder, "pendiente");
    internal static string SitesFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS", "vpn-sitios.txt");

    [GeneratedRegex(@"^[A-Za-z0-9+/]{43}=$")] private static partial Regex Key();
    [GeneratedRegex(@"^[0-9a-fA-F.:]{2,39}(/\d{1,3})?$")] private static partial Regex Address();
    [GeneratedRegex(@"^(\[[0-9a-fA-F:]+\]|[A-Za-z0-9.-]{1,253}):\d{1,5}$")] private static partial Regex Endpoint();
    [GeneratedRegex(@"[^\p{L}\p{N} #._-]")] private static partial Regex Unsafe();

    /// <summary>
    /// Returns the config rewritten clean, and the server's name. Only WireGuard's own keys pass;
    /// script hooks (PostUp, PreUp, PostDown…), extra sections and anything malformed are refused.
    /// </summary>
    internal static (string Clean, string Server) Validate(string text)
    {
        if (text.Length > 4096 || text.Contains('\0')) throw new FormatException(UiLang.Pick("El archivo no es una configuración de WireGuard.", "The file is not a WireGuard configuration."));
        var clean = new StringBuilder();
        string section = "", server = "";
        int peers = 0;
        bool privateKey = false, publicKey = false, address = false, endpoint = false;
        foreach (var raw in text.Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;
            if (line[0] is '#' or ';')
            {
                if (section == "peer" && server.Length == 0 && line.Length > 1)
                {
                    server = Unsafe().Replace(line[1..].Trim(), "");
                    if (server.Length > 40) server = server[..40];
                    clean.Append("# ").Append(server).Append('\n');
                }
                continue;
            }
            if (line[0] == '[')
            {
                section = line.Equals("[Interface]", StringComparison.OrdinalIgnoreCase) ? "interface"
                    : line.Equals("[Peer]", StringComparison.OrdinalIgnoreCase) ? "peer" : throw new FormatException((UiLang.English ? $"Section not permitted: {line}" : $"Sección no permitida: {line}"));
                if (section == "peer" && ++peers > 1) throw new FormatException(UiLang.Pick("Solo se admite un servidor por archivo.", "Only one server is supported per file."));
                clean.Append(section == "peer" ? "\n[Peer]\n" : "[Interface]\n");
                continue;
            }
            int eq = line.IndexOf('=');
            if (eq < 0 || section.Length == 0) throw new FormatException((UiLang.English ? $"Invalid line: {line}" : $"Línea no válida: {line}"));
            string name = line[..eq].Trim(), value = line[(eq + 1)..].Trim();
            switch (section + "." + name.ToLowerInvariant())
            {
                case "interface.privatekey" or "peer.publickey" or "peer.presharedkey":
                    if (!Key().IsMatch(value)) throw new FormatException((UiLang.English ? $"Invalid key in {name}." : $"Clave no válida en {name}."));
                    privateKey |= name.Equals("PrivateKey", StringComparison.OrdinalIgnoreCase);
                    publicKey |= name.Equals("PublicKey", StringComparison.OrdinalIgnoreCase);
                    break;
                case "interface.address" or "interface.dns" or "peer.allowedips":
                    foreach (var part in value.Split(','))
                        if (!Address().IsMatch(part.Trim())) throw new FormatException((UiLang.English ? $"Invalid address: {part.Trim()}" : $"Dirección no válida: {part.Trim()}"));
                    address |= name.Equals("Address", StringComparison.OrdinalIgnoreCase);
                    break;
                case "interface.mtu" or "peer.persistentkeepalive":
                    if (!int.TryParse(value, out int number) || number is < 0 or > 65535) throw new FormatException((UiLang.English ? $"Number not valid in {name}." : $"Número no válido en {name}."));
                    break;
                case "peer.endpoint":
                    if (!Endpoint().IsMatch(value)) throw new FormatException(UiLang.Pick("Servidor (Endpoint) no válido.", "Invalid server (Endpoint)."));
                    endpoint = true;
                    break;
                default:
                    throw new FormatException((UiLang.English ? $"Option not allowed for safety: {name}" : $"Opción no permitida por seguridad: {name}"));
            }
            clean.Append(name).Append(" = ").Append(value).Append('\n');
        }
        if (!privateKey || !publicKey || !address || !endpoint || peers != 1)
            throw new FormatException(UiLang.Pick("Faltan datos: hace falta PrivateKey, Address, PublicKey y Endpoint.", "Data missing: PrivateKey, Address, PublicKey and Endpoint required."));
        return (clean.ToString(), server.Length > 0 ? server : UiLang.Pick("Servidor", "Server"));
    }

    /// <summary>Validates and stores a config; it becomes the one sent to the phone.</summary>
    internal static string Import(string text)
    {
        var (clean, server) = Validate(text.Replace("\r", ""));
        Directory.CreateDirectory(Folder);
        string file = Path.Combine(Folder, string.Concat(server.Split(Path.GetInvalidFileNameChars())).Replace('#', '-') + ".wg");
        File.WriteAllBytes(file, ProtectedData.Protect(Encoding.UTF8.GetBytes(clean), null, DataProtectionScope.CurrentUser));
        File.WriteAllText(PendingFile, Path.GetFileName(file));
        return server;
    }

    internal static IEnumerable<string> Saved() =>
        Directory.Exists(Folder) ? Directory.EnumerateFiles(Folder, "*.wg").Select(Path.GetFileNameWithoutExtension).OfType<string>() : [];

    internal static void Delete(string name) => File.Delete(Path.Combine(Folder, name + ".wg"));

    internal static void Choose(string name)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(PendingFile, name + ".wg");
    }

    internal static bool Pending => File.Exists(PendingFile);

    private static string OnPhoneFile => Path.Combine(Folder, "movil.txt");

    /// <summary>The server the phone confirmed it is using, if any.</summary>
    internal static string? OnPhone => File.Exists(OnPhoneFile) ? File.ReadAllText(OnPhoneFile).Trim() : null;

    /// <summary>Sends the chosen config to the phone through the link's SOCKS port. Returns the phone's answer.</summary>
    internal static async Task<(bool Ok, string Message)> SendAsync(int socksPort)
    {
        if (!Pending) return (false, UiLang.Pick("No hay ninguna configuración para enviar.", "No configuration to send."));
        if (socksPort == 0) return (false, UiLang.Pick("Se enviará al móvil en cuanto conectes.", "Will send when your phone connects."));
        string file = Path.Combine(Folder, File.ReadAllText(PendingFile).Trim());
        byte[] config;
        try { config = ProtectedData.Unprotect(File.ReadAllBytes(file), null, DataProtectionScope.CurrentUser); }
        catch (Exception error) when (error is IOException or CryptographicException) { return (false, UiLang.Pick("No se pudo leer la configuración guardada.", "Couldn't read saved configuration.")); }
        try
        {
            using var client = new TcpClient { NoDelay = true };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await client.ConnectAsync("127.0.0.1", socksPort, timeout.Token);
            var stream = client.GetStream();
            var request = new List<byte> { 5, 1, 0, 5, 0x85, 0, 1, 0, 0, 0, 0, 0, 0, (byte)(config.Length >> 8), (byte)config.Length };
            request.AddRange(config);
            await stream.WriteAsync(request.ToArray(), timeout.Token);
            var head = new byte[12 + 3];
            await stream.ReadExactlyAsync(head.AsMemory(0, 12), timeout.Token);
            if (head[3] != 0) return (false, UiLang.Pick("La app del móvil es antigua: instala la versión nueva de NexS en el móvil.", "Update NexS on Android."));
            await stream.ReadExactlyAsync(head.AsMemory(12, 3), timeout.Token);
            var message = new byte[(head[13] << 8) | head[14]];
            await stream.ReadExactlyAsync(message, timeout.Token);
            if (head[12] == 0) { File.Delete(PendingFile); File.WriteAllText(OnPhoneFile, Path.GetFileNameWithoutExtension(file)); }
            return (head[12] == 0, Encoding.UTF8.GetString(message));
        }
        catch (Exception error) when (error is IOException or SocketException or OperationCanceledException)
        {
            return (false, UiLang.Pick("El móvil no respondió. Se reintentará al reconectar.", "No reply. Will retry when connected."));
        }
        finally { CryptographicOperations.ZeroMemory(config); }
    }

    /// <summary>What the phone says about its VPN («Conectada», «Sin respuesta del servidor»…), or null if it can't tell.</summary>
    internal static string? PhoneState { get; private set; }

    private static System.Threading.Timer? watch;
    private static int silent;
    private static DateTime warned;

    /// <summary>
    /// Every minute asks the phone how the VPN is doing. Two «no response» in a row usually mean the
    /// configuration expired (some expire) or the server is gone: NexS says so and where to fix it.
    /// </summary>
    internal static void Watch(Func<int> port) => watch = new System.Threading.Timer(async _ =>
    {
        if (port() == 0 || !Saved().Any()) return;
        PhoneState = await StateAsync(port());
        silent = PhoneState?.StartsWith(UiLang.Pick("Sin respuesta", "No response")) == true || PhoneState?.StartsWith("Error") == true ? silent + 1 : 0;
        if (silent >= 2 && DateTime.UtcNow - warned > TimeSpan.FromHours(6))
        {
            warned = DateTime.UtcNow;
            Guard.Alert(UiLang.Pick("Tu VPN no responde · puede que la configuración haya caducado. Abre NexS › VPN WireGuard › «Renovar la configuración»", "Your VPN isn't responding. Check whether the configuration expired"));
        }
    }, null, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));

    private static async Task<string?> StateAsync(int socksPort)
    {
        try
        {
            using var client = new TcpClient { NoDelay = true };
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await client.ConnectAsync("127.0.0.1", socksPort, timeout.Token);
            var stream = client.GetStream();
            await stream.WriteAsync(new byte[] { 5, 1, 0, 5, 0x85, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0 }, timeout.Token);
            var head = new byte[15];
            await stream.ReadExactlyAsync(head, timeout.Token);
            if (head[3] != 0 || head[12] != 0) return null; // old phone app
            var message = new byte[(head[13] << 8) | head[14]];
            await stream.ReadExactlyAsync(message, timeout.Token);
            return Encoding.UTF8.GetString(message) switch
            {
                "Sin respuesta del servidor" or "No response from server" => UiLang.Pick("Sin respuesta del servidor", "No response from server"),
                "Conectada" or "Connected" => UiLang.Pick("Conectada", "Connected"),
                "Apagada" or "Off" => UiLang.Pick("Apagada", "Off"),
                "Conectando…" or "Connecting…" => UiLang.Pick("Conectando…", "Connecting…"),
                var state => state
            };
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException) { return null; }
    }
}
