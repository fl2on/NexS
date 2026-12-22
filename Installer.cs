using Microsoft.Win32;

namespace NexS;

/// <summary>The per-user half of NexS.msi, run as the signed-in user: first install and uninstall.</summary>
internal static class Installer
{
    private static string SendTo => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.SendTo), "NexS · quitar metadatos.lnk");

    internal static void Setup(bool autostart)
    {
        Prefs.StartWithWindows = autostart;
        Prefs.Set("AutoStart", autostart); // the welcome page starts from what was chosen in the installer
        Try(() => File.Delete(SendTo)); // may point to an older copy; NexS makes it again when it starts
    }

    /// <summary>
    /// Leaves Windows as it was. Kept on purpose: quarantined files and VPN configurations, which are the user's.
    /// only the account that uninstalls; other accounts keep harmless leftovers in their own HKCU.
    /// </summary>
    internal static void Remove()
    {
        Try(() => Prefs.StartWithWindows = false);
        Try(WindowsProxy.RestoreLeftover); // before its backup in Software\NexS goes away
        Try(SafeOpen.Uninstall);
        Try(() => File.Delete(SendTo));
        Try(ShellMenu.Uninstall);
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS");
        if (Directory.Exists(data))
        {
            foreach (string folder in new[] { "iconos", "menu" })
                Try(() => { if (Directory.Exists(Path.Combine(data, folder))) Directory.Delete(Path.Combine(data, folder), true); });
            foreach (string file in Directory.GetFiles(data)) Try(() => File.Delete(file));
            foreach (string folder in Directory.GetDirectories(data)) Try(() => Directory.Delete(folder)); // only if empty
            Try(() => Directory.Delete(data));
        }
        Try(() => Registry.CurrentUser.DeleteSubKeyTree(@"Software\NexS", false));
    }

    /// <summary>One step failing must not stop the rest of the clean-up.</summary>
    private static void Try(Action step)
    {
        try { step(); }
        catch (Exception e) when (e is not OutOfMemoryException) { }
    }
}
