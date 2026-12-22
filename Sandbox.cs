using System.Diagnostics;
using System.Security;

namespace NexS;

/// <summary>
/// Windows Sandbox: a throwaway Windows that is wiped when closed. NexS opens a suspicious file there with
/// no network and no access to your folders (only a read-only copy of that one file).
/// Needs Windows Pro/Enterprise with the «Windows Sandbox» feature turned on.
/// </summary>
internal static class Sandbox
{
    private static string Exe => Path.Combine(Environment.SystemDirectory, "WindowsSandbox.exe");

    internal static bool Available => File.Exists(Exe);

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool IsProcessorFeaturePresent(int feature);

    // PF_VIRT_FIRMWARE_ENABLED: VT-x / AMD-V switched on in the BIOS (what Windows Sandbox needs).
    private static bool Hypervisor() => IsProcessorFeaturePresent(21);

    internal static void Open(string quarantined, string name)
    {
        // Without a hypervisor Windows Sandbox only shows «0xC0351000». Say what to do instead.
        if (!Hypervisor())
        {
            Overlay.Show(UiLang.Pick("Windows Sandbox no puede arrancar · activa la virtualización (VT-x) en la BIOS", "Windows Sandbox cannot boot · activate virtualization (VT-x) in the BIOS"), wait: true);
            return;
        }
        string folder = Path.Combine(Path.GetTempPath(), "NexS-sandbox");
        if (Directory.Exists(folder)) Directory.Delete(folder, true);
        Directory.CreateDirectory(folder);
        File.Copy(quarantined, Path.Combine(folder, Path.GetFileName(name)));
        string config = Path.Combine(Path.GetTempPath(), "NexS-sandbox.wsb");
        File.WriteAllText(config, $"""
            <Configuration>
              <Networking>Disable</Networking>
              <ClipboardRedirection>Disable</ClipboardRedirection>
              <PrinterRedirection>Disable</PrinterRedirection>
              <AudioInput>Disable</AudioInput>
              <VideoInput>Disable</VideoInput>
              <ProtectedClient>Enable</ProtectedClient>
              <MappedFolders>
                <MappedFolder>
                  <HostFolder>{SecurityElement.Escape(folder)}</HostFolder>
                  <SandboxFolder>C:\Users\WDAGUtilityAccount\Desktop\Revisar</SandboxFolder>
                  <ReadOnly>true</ReadOnly>
                </MappedFolder>
              </MappedFolders>
              <LogonCommand><Command>explorer.exe C:\Users\WDAGUtilityAccount\Desktop\Revisar</Command></LogonCommand>
            </Configuration>
            """);
        Process.Start(new ProcessStartInfo(config) { UseShellExecute = true });
    }
}
