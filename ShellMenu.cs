using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NexS;

/// <summary>
/// «Revisar y abrir con NexS» in Windows 11's short right-click menu (where only packaged extensions
/// appear): a sparse package gives NexS.exe an identity and registers this IExplorerCommand. Explorer
/// starts «NexS.exe -Embedding», which serves the command and leaves after a minute without use.
/// registered unsigned, which Windows allows with Developer Mode on; other PCs need the
/// package signed with a trusted certificate.
/// </summary>
internal static class ShellMenu
{
    internal const string Clsid = "6E657853-5265-7669-7361-722D4E657853";
    private const string PackageName = "NexS.MenuContextual";


    // ---- registration (from the running app, once) ----

    internal static async Task InstallAsync()
    {
        bool installed = false;
        try
        {
            var manager = new Windows.Management.Deployment.PackageManager();
            string version = typeof(ShellMenu).Assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}.0" : "1.0.0.0";
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS", "menu");
            string manifest = Path.Combine(folder, "AppxManifest.xml");
            string xml = Manifest(version);
            bool current = File.Exists(manifest) && File.ReadAllText(manifest) == xml;
            installed = manager.FindPackagesForUser("").Any(p => p.Id.Name == PackageName && p.Status.VerifyIsOK());
            if (current && installed) return;
            Directory.CreateDirectory(Path.Combine(folder, "assets"));
            using (var icon = new Icon(typeof(ShellMenu).Assembly.GetManifestResourceStream("NexS.ico")!, 256, 256))
                icon.ToBitmap().Save(Path.Combine(folder, "assets", "logo.png"), System.Drawing.Imaging.ImageFormat.Png);
            File.WriteAllText(manifest, xml);
            var options = new Windows.Management.Deployment.RegisterPackageOptions
            {
                ExternalLocationUri = new Uri(AppContext.BaseDirectory),
                DeveloperMode = true,
                ForceUpdateFromAnyVersion = true,
            };
            var result = await manager.RegisterPackageByUriAsync(new Uri(manifest), options);
            if (result.ExtendedErrorCode != null) Program.Log(result.ExtendedErrorCode);
            else installed = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException or ArgumentException or InvalidOperationException) { Program.Log(e); }
        finally { SafeOpen.SetClassicMenu(!installed); }
    }

    internal static void Uninstall()
    {
        var manager = new Windows.Management.Deployment.PackageManager();
        foreach (var package in manager.FindPackagesForUser("").Where(p => p.Id.Name == PackageName).ToList())
            manager.RemovePackageAsync(package.Id.FullName).AsTask().Wait(TimeSpan.FromSeconds(30));
    }

    private static string Manifest(string version) => $"""
        <?xml version="1.0" encoding="utf-8"?>
        <Package xmlns="http://schemas.microsoft.com/appx/manifest/foundation/windows10"
                 xmlns:uap="http://schemas.microsoft.com/appx/manifest/uap/windows10"
                 xmlns:uap10="http://schemas.microsoft.com/appx/manifest/uap/windows10/10"
                 xmlns:desktop4="http://schemas.microsoft.com/appx/manifest/desktop/windows10/4"
                 xmlns:desktop5="http://schemas.microsoft.com/appx/manifest/desktop/windows10/5"
                 xmlns:com="http://schemas.microsoft.com/appx/manifest/com/windows10"
                 xmlns:rescap="http://schemas.microsoft.com/appx/manifest/foundation/windows10/restrictedcapabilities"
                 IgnorableNamespaces="uap uap10 desktop4 desktop5 com rescap">
          <Identity Name="{PackageName}" Publisher="CN=NexS" Version="{version}" ProcessorArchitecture="neutral" />
          <Properties>
            <DisplayName>NexS</DisplayName>
            <PublisherDisplayName>NexS</PublisherDisplayName>
            <Logo>assets\logo.png</Logo>
            <uap10:AllowExternalContent>true</uap10:AllowExternalContent>
          </Properties>
          <Dependencies>
            <TargetDeviceFamily Name="Windows.Desktop" MinVersion="10.0.19041.0" MaxVersionTested="10.0.26100.0" />
          </Dependencies>
          <Resources><Resource Language="es-es" /></Resources>
          <Capabilities>
            <rescap:Capability Name="runFullTrust" />
            <rescap:Capability Name="unvirtualizedResources" />
          </Capabilities>
          <Applications>
            <Application Id="NexS" Executable="NexS.exe" uap10:TrustLevel="mediumIL" uap10:RuntimeBehavior="win32App">
              <uap:VisualElements DisplayName="NexS" Description="NexS" BackgroundColor="transparent"
                                  Square150x150Logo="assets\logo.png" Square44x44Logo="assets\logo.png" AppListEntry="none" />
              <Extensions>
                <desktop4:Extension Category="windows.fileExplorerContextMenus">
                  <desktop4:FileExplorerContextMenus>
        {string.Concat(SafeOpen.Programs.Select(t => $"""
                    <desktop5:ItemType Type="{t}"><desktop5:Verb Id="NexSRevisar" Clsid="{Clsid}" /></desktop5:ItemType>

        """))}
                  </desktop4:FileExplorerContextMenus>
                </desktop4:Extension>
                <com:Extension Category="windows.comServer">
                  <com:ComServer>
                    <com:ExeServer Executable="NexS.exe" Arguments="-Embedding" DisplayName="NexS">
                      <com:Class Id="{Clsid}" DisplayName="Revisar y abrir con NexS" />
                    </com:ExeServer>
                  </com:ComServer>
                </com:Extension>
              </Extensions>
            </Application>
          </Applications>
        </Package>
        """;

    // ---- the COM server Explorer starts ----

    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(ref Guid clsid, [MarshalAs(UnmanagedType.IUnknown)] object factory, int context, int flags, out int cookie);

    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(int cookie);

    internal static DateTime lastUse = DateTime.Now;

    internal static void Serve()
    {
        var clsid = new Guid(Clsid);
        if (CoRegisterClassObject(ref clsid, new Factory(), 4 /* CLSCTX_LOCAL_SERVER */, 1 /* REGCLS_MULTIPLEUSE */, out int cookie) != 0) return;
        var idle = new System.Windows.Forms.Timer { Interval = 5000 };
        idle.Tick += (_, _) => { if (DateTime.Now - lastUse > TimeSpan.FromMinutes(1)) Application.ExitThread(); };
        idle.Start();
        Application.Run();
        CoRevokeClassObject(cookie);
    }
}

// COM sees only public types: the class factory, the command and the shell interfaces live out here.
[ComVisible(true), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("00000001-0000-0000-C000-000000000046")]
public interface IClassFactory
{
    [PreserveSig] int CreateInstance(IntPtr outer, ref Guid riid, out IntPtr result);
    [PreserveSig] int LockServer(bool locked);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class Factory : IClassFactory
{
    public int CreateInstance(IntPtr outer, ref Guid riid, out IntPtr result)
    {
        result = IntPtr.Zero;
        if (outer != IntPtr.Zero) return unchecked((int)0x80040110); // CLASS_E_NOAGGREGATION
        ShellMenu.lastUse = DateTime.Now;
        IntPtr unknown = Marshal.GetIUnknownForObject(new Command());
        try { return Marshal.QueryInterface(unknown, in riid, out result); }
        finally { Marshal.Release(unknown); }
    }

    public int LockServer(bool locked) => 0;
}

[ComVisible(true), InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("a08ce4d0-fa25-44ab-b57c-c7b1c323e0b9")]
public interface IExplorerCommand
{
    [PreserveSig] int GetTitle(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] out string? title);
    [PreserveSig] int GetIcon(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] out string? icon);
    [PreserveSig] int GetToolTip(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] out string? tip);
    [PreserveSig] int GetCanonicalName(out Guid name);
    [PreserveSig] int GetState(IntPtr items, [MarshalAs(UnmanagedType.Bool)] bool slowOk, out uint state);
    [PreserveSig] int Invoke(IntPtr items, IntPtr bind);
    [PreserveSig] int GetFlags(out uint flags);
    [PreserveSig] int EnumSubCommands(out IntPtr commands);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("b63ea76d-1f85-456f-a19c-48159efa858b")]
public interface IShellItemArray
{
    void BindToHandler(IntPtr bind, ref Guid handler, ref Guid riid, out IntPtr result);
    void GetPropertyStore(int flags, ref Guid riid, out IntPtr result);
    void GetPropertyDescriptionList(IntPtr key, ref Guid riid, out IntPtr result);
    void GetAttributes(int flags, uint mask, out uint attributes);
    void GetCount(out uint count);
    void GetItemAt(uint index, out IShellItem item);
}

[ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
public interface IShellItem
{
    void BindToHandler(IntPtr bind, ref Guid handler, ref Guid riid, out IntPtr result);
    void GetParent(out IShellItem parent);
    void GetDisplayName(uint form, [MarshalAs(UnmanagedType.LPWStr)] out string name);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
public sealed class Command : IExplorerCommand
{
    public int GetTitle(IntPtr items, out string? title) { title = UiLang.Pick("Revisar y abrir con NexS", "Check and open with NexS"); return 0; }

    public int GetIcon(IntPtr items, out string? icon)
    {
        icon = SafeIcons.For(".exe") ?? Path.Combine(AppContext.BaseDirectory, "NexS.exe") + ",0";
        return 0;
    }

    public int GetToolTip(IntPtr items, out string? tip) { tip = null; return unchecked((int)0x80004001); }
    public int GetCanonicalName(out Guid name) { name = new Guid(ShellMenu.Clsid); return 0; }
    public int GetState(IntPtr items, bool slowOk, out uint state) { state = 0; return 0; } // ECS_ENABLED
    public int GetFlags(out uint flags) { flags = 0; return 0; }
    public int EnumSubCommands(out IntPtr commands) { commands = IntPtr.Zero; return unchecked((int)0x80004001); }

    public int Invoke(IntPtr items, IntPtr bind)
    {
        ShellMenu.lastUse = DateTime.Now;
        if (items == IntPtr.Zero) return 0;
        var array = (IShellItemArray)Marshal.GetObjectForIUnknown(items);
        array.GetCount(out uint count);
        string exe = Path.Combine(AppContext.BaseDirectory, "NexS.exe");
        for (uint i = 0; i < Math.Min(count, 16u); i++)
        {
            array.GetItemAt(i, out var item);
            item.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out string path);
            Process.Start(new ProcessStartInfo(exe) { ArgumentList = { "--check-open", path }, UseShellExecute = false });
        }
        return 0;
    }
}
