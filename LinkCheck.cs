using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace NexS;

/// <summary>
/// «Revisar enlace»: where a link really goes, without opening it in a browser. Follows HTTP redirects
/// and the tricks shorteners use (meta refresh, location = "…"), reading the HTML as text: nothing is
/// run, no cookies are kept. Then looks at the landing page for the usual scam signs: look-alike
/// letters, a password form posting to another site, heavily obfuscated scripts, and asks VirusTotal.
/// </summary>
internal static class LinkCheck
{
    internal sealed record Result(List<string> Chain, List<(bool Bad, string Text)> Findings, int? Malicious);

    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All })
    {
        Timeout = TimeSpan.FromSeconds(10),
        DefaultRequestHeaders = { { "User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0 Safari/537.36" } },
    };

    private static readonly string[] Shorteners = ["bit.ly", "tinyurl.com", "t.co", "goo.gl", "is.gd", "cutt.ly", "shorturl.at", "rb.gy", "ow.ly", "linkvertise.com",
        "link-target.net", "lootlabs.gg", "work.ink", "ouo.io", "adf.ly", "shrinkme.io", "bit.do", "rebrand.ly", "t.ly", "s.id", "tiny.cc", "v.gd"];

    internal static bool IsShortener(string host) => Shorteners.Any(s => host == s || host.EndsWith("." + s));

    private static string lastCopied = "";

    /// <summary>Puts text on the clipboard (set by the window that owns the clipboard watcher).</summary>
    internal static Action<string> SetClipboard = _ => { };

    /// <summary>A notice with a button: (text, button, action).</summary>
    internal static Action<string, string, Action> Notice = (_, _, _) => { };

    private static readonly System.Text.RegularExpressions.Regex Tracking = new(
        @"^(utm_\w+|fbclid|gclid|dclid|gbraid|wbraid|msclkid|mc_cid|mc_eid|igshid|igsh|yclid|twclid|ttclid|_hsenc|_hsmi|mkt_tok|ref_src|ref_url|si|spm|share_source|share_medium|vero_id|oly_\w+|rb_clickid|s_cid|__s|_ga|_gl)$",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>The same link without the tracking parameters (utm_*, fbclid, gclid, si…). Everything else stays.</summary>
    internal static string Clean(string link)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var url) || url.Query.Length < 2) return link;
        var kept = url.Query[1..].Split('&').Where(p => p.Length > 0 && !Tracking.IsMatch(Uri.UnescapeDataString(p.Split('=')[0]))).ToList();
        var builder = new UriBuilder(url) { Query = string.Join('&', kept) };
        string clean = builder.Uri.AbsoluteUri;
        return clean.Length < link.Length ? clean.TrimEnd('?') : link;
    }

    private static void Open(string link) => System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(link) { UseShellExecute = true });

    /// <summary>
    /// A link you copy (from Discord, a mail, a chat):
    /// - a shortener or look-alike letters: NexS follows it without opening it, checks the page, and if it
    ///   is fine puts the final, clean link on your clipboard (paste it and you skip the ads and jumps);
    /// - any other link with tracking (utm_, fbclid…): the same link without it.
    /// Plain links are left alone and nothing is sent anywhere for them.
    /// </summary>
    internal static void Copied(string text)
    {
        text = text.Trim();
        if (text == lastCopied || text.Length > 2000 || text.Contains(' ') || text.Contains('\n') || !Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")) return;
        lastCopied = text;
        if (url.IsLoopback || System.Net.IPAddress.TryParse(url.Host, out var ip) && (ip.IsIPv6LinkLocal || IsPrivate(ip))) return; // localhost, router panels
        if (!IsShortener(url.Host) && !MixedScripts(url.Host)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await RunAsync(text);
                var bad = result.Findings.FirstOrDefault(f => f.Bad && !f.Text.StartsWith(UiLang.Pick("Se queda en un acortador", "Ends at a link shortener")));
                if (bad.Text != null)
                {
                    Notice((UiLang.English ? $"Warning: suspicious link · {bad.Text}" : $"Cuidado con este enlace · {bad.Text}"), "", () => { });
                    return;
                }
                string final = result.Chain.Count > 0 ? Clean(result.Chain[^1]) : text;
                var target = new Uri(final);
                string vt = result.Malicious is int m ? (m == 0 ? UiLang.Pick(" · limpio", " · clean") : (UiLang.English ? $" · {m} security engines flagged it" : $" · {m} antivirus lo marcan")) : "";
                if (target.Host == url.Host) // still on the shortener (it needs a click or a captcha)
                {
                    Notice((UiLang.English ? $"Shortener with ads · {url.Host} hides the destination behind ads." : $"Acortador con anuncios · {url.Host} no deja ver el destino sin pasar por su página. No pulses sus botones de descarga."), "", () => { });
                    return;
                }
                // Copied a shortener: what you paste is already the real, clean link (ready to send to someone).
                lastCopied = final;
                SetClipboard(final);
                Notice((UiLang.English ? $"Destination link copied · {Short(url.Host)} → {Short(target.Host)}{vt}, tracking removed" : $"Enlace real copiado · {Short(url.Host)} → {Short(target.Host)}{vt}, sin rastreadores"), UiLang.Pick("Ir", "Go"), () => Open(final));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or UriFormatException) { }
        });
    }

    private static string Short(string host) => host.StartsWith("www.") ? host[4..] : host;

    private static bool IsPrivate(System.Net.IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && (b[0] == 10 || b[0] == 172 && b[1] >= 16 && b[1] <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254);
    }

    internal static async Task<Result> RunAsync(string text)
    {
        var chain = new List<string>();
        var findings = new List<(bool, string)>();
        if (!Uri.TryCreate(text.Trim(), UriKind.Absolute, out var url) && !Uri.TryCreate("https://" + text.Trim(), UriKind.Absolute, out url))
            return new([], [(true, UiLang.Pick("Eso no parece un enlace.", "That doesn't look like a link."))], null);
        if (url.Scheme is not ("http" or "https")) return new([], [(true, (UiLang.English ? $"Link «{url.Scheme}:»: Only open it if you trust the sender." : $"Enlace «{url.Scheme}:»: no es una web. No lo abras si no sabes qué es."))], null);
        string html = "";
        try
        {
        for (int hop = 0; hop < 10; hop++)
        {
            chain.Add(url.ToString());
            using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } next)
            {
                url = next.IsAbsoluteUri ? next : new Uri(url, next);
                continue;
            }
            var media = response.Content.Headers.ContentType?.MediaType ?? "";
            if (!media.Contains("html")) { findings.Add((false, (UiLang.English ? $"Links to a file ({media}), instead of a page." : $"Lleva a un archivo ({media}), no a una página."))); break; }
            using var stream = await response.Content.ReadAsStreamAsync();
            var buffer = new byte[256 * 1024];
            int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false);
            html = System.Text.Encoding.UTF8.GetString(buffer, 0, read);
            // Shortener pages that jump with HTML or a script instead of a real redirect.
            var jump = Regex.Match(html, @"http-equiv=[""']?refresh[""']?[^>]*url=([^""'>\s]+)", RegexOptions.IgnoreCase);
            if (!jump.Success) jump = Regex.Match(html, @"(?:window\.|document\.)?location(?:\.href)?\s*=\s*[""'](https?://[^""']+)[""']", RegexOptions.IgnoreCase);
            if (jump.Success && Uri.TryCreate(url, WebUtility.HtmlDecode(jump.Groups[1].Value), out var target) && target.Scheme is "http" or "https" && target != url)
            {
                url = target;
                continue;
            }
            break;
        }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            findings.Add((true, UiLang.Pick("La web no responde o NexS ya la bloquea por peligrosa.", "Site unavailable or already blocked by NexS.")));
        }

        string hostName = url.IdnHost;
        if (chain.Count > 1) findings.Add((false, (UiLang.English ? $"Redirects {chain.Count - 1} {(chain.Count == 2 ? "time" : "times")} until {url.Host}." : $"Redirige {chain.Count - 1} {(chain.Count == 2 ? "vez" : "veces")} hasta {url.Host}.")));
        if (Shorteners.Any(s => hostName == s || hostName.EndsWith("." + s)))
            findings.Add((true, UiLang.Pick("Se queda en un acortador con anuncios: esas páginas suelen esconder descargas falsas. No sigas sus botones.", "The link leads to an ad-supported shortener.")));
        if (url.Scheme == "http") findings.Add((true, UiLang.Pick("La página final no usa https: lo que escribas viaja sin cifrar.", "This page uses HTTP. Your traffic may be visible to others.")));
        if (MixedScripts(url.Host)) findings.Add((true, UiLang.Pick("El dominio mezcla letras de otros alfabetos para imitar a otro sitio.", "This domain mixes characters from different alphabets.")));
        if (IPAddress.TryParse(url.Host, out _)) findings.Add((true, UiLang.Pick("Es una dirección IP sin nombre: las webs reales casi nunca se ven así.", "This link uses an IP address instead of a domain name.")));
        if (html.Length > 0)
        {
            // A password box whose form posts to a different site: the classic phishing page.
            foreach (Match form in Regex.Matches(html, @"<form[^>]*action=[""']([^""']+)[""'][\s\S]{0,4000}?</form>", RegexOptions.IgnoreCase))
                if (form.Value.Contains("type=\"password\"", StringComparison.OrdinalIgnoreCase) || form.Value.Contains("type='password'", StringComparison.OrdinalIgnoreCase) || form.Value.Contains("type=password", StringComparison.OrdinalIgnoreCase))
                    if (Uri.TryCreate(url, form.Groups[1].Value, out var post) && post.Host != url.Host)
                        findings.Add((true, (UiLang.English ? $"Asks for a password and sends it to a different site ({post.Host})." : $"Pide una contraseña y la envía a otro sitio ({post.Host}).")));
            int tricks = Regex.Matches(html, @"\b(eval|atob|unescape|fromCharCode|document\.write)\s*\(", RegexOptions.IgnoreCase).Count;
            if (tricks >= 8) findings.Add((true, (UiLang.English ? $"Code is deliberately obscured ({tricks} obfuscation techniques)." : $"El código está ofuscado a propósito ({tricks} trucos para esconderlo).")));
            if (Regex.IsMatch(html, @"<iframe[^>]+(width|height)=[""']?0", RegexOptions.IgnoreCase)) findings.Add((true, UiLang.Pick("Tiene marcos invisibles: algo se carga sin que lo veas.", "Hidden frames load additional content.")));
            if (Regex.IsMatch(html, @"\.(exe|scr|msi|bat|vbs|hta)[""'?]", RegexOptions.IgnoreCase) && Regex.IsMatch(html, @"download", RegexOptions.IgnoreCase))
                findings.Add((true, UiLang.Pick("Ofrece descargar un programa directamente.", "Offers a direct program download.")));
        }
        int? malicious = null;
        if (await VirusTotal.LookupAsync("domains/" + hostName) is { } verdict)
        {
            malicious = verdict.Malicious;
            findings.Add((verdict.Malicious >= VirusTotal.Threshold, (UiLang.English ? $"VirusTotal: {verdict.Malicious} of {verdict.Engines} security engines flagged it." : $"VirusTotal: {verdict.Malicious} de {verdict.Engines} antivirus lo marcan.")));
            VirusTotal.Add(new VirusTotal.Entry(DateTime.Now, "Web", hostName, verdict.Malicious, verdict.Engines, verdict.Malicious >= VirusTotal.Threshold ? UiLang.Pick("bloqueado", "blocked") : UiLang.Pick("limpio", "clean")));
            if (verdict.Malicious >= VirusTotal.Threshold) VirusTotal.SetBlocked(hostName, true);
        }
        if (!findings.Any(f => f.Item1)) findings.Add((false, UiLang.Pick("No se ve nada raro.", "No suspicious signs found.")));
        return new(chain, findings, malicious);
    }

    /// <summary>A label that mixes Latin with Cyrillic or Greek letters (pаypal with a Russian «а»).</summary>
    internal static bool MixedScripts(string host)
    {
        string unicode;
        try { unicode = new IdnMapping().GetUnicode(host); } catch (ArgumentException) { return true; }
        foreach (var label in unicode.Split('.'))
        {
            bool latin = label.Any(c => c < 128 && char.IsLetter(c));
            bool other = label.Any(c => c is >= '\u0370' and <= '\u03FF' or >= '\u0400' and <= '\u04FF' or >= '\u0530' and <= '\u058F');
            if (latin && other) return true;
        }
        return false;
    }
}
