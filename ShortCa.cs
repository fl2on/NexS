using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace NexS;

/// <summary>
/// "Acortadores en el navegador": the NexS service makes a CA that is name-constrained to link
/// shorteners (bit.ly, tinyurl…) and can't vouch for any other site. Here it goes into the user's own
/// trusted roots (Windows asks the user to confirm) and the service is told it may answer those visits.
/// Turning it off removes it and tells the service to stop first.
/// </summary>
internal static class ShortCa
{
    private static readonly string Data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "NexS");
    private static readonly string Public = Path.Combine(Data, "nexs-ca.cer"), Flag = Path.Combine(Data, "acortadores");
    private const string Subject = "NexS · solo "; // every NexS CA, old or new

    internal static bool On { get => Prefs.Get("ShortLinks", true); set { Prefs.Set("ShortLinks", value); _ = Task.Run(Sync); } }

    /// <summary>Brings the store and the service's flag in line with the setting. Safe to call often.</summary>
    internal static void Sync()
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            var ours = store.Certificates.Cast<X509Certificate2>().Where(c => c.GetNameInfo(X509NameType.SimpleName, false).StartsWith(Subject)).ToList();
            if (!On || !File.Exists(Public))
            {
                File.Delete(Flag); // the service stops answering before the certificate goes away
                foreach (var old in ours) store.Remove(old);
                return;
            }
            var current = X509CertificateLoader.LoadCertificateFromFile(Public);
            foreach (var old in ours.Where(c => c.Thumbprint != current.Thumbprint)) store.Remove(old);
            if (!ours.Any(c => c.Thumbprint == current.Thumbprint)) store.Add(current); // Windows shows its own confirmation
            File.WriteAllText(Flag, current.Thumbprint);
        }
        // The user said No in Windows' dialog, or the store is locked: nothing is intercepted.
        catch (Exception e) when (e is CryptographicException or IOException or UnauthorizedAccessException)
        {
            try { File.Delete(Flag); } catch (IOException) { }
            if (e is CryptographicException) Prefs.Set("ShortLinks", false);
        }
    }
}
