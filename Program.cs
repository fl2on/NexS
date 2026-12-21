namespace NexS;

static class Program
{
    /// <summary>
    ///  The main entry point for the application.
    /// </summary>
    [STAThread]
    static void Main(string[] args)
    {
        if (args is ["--web", var owner, var localPort, var signal] &&
            int.TryParse(owner, out var pid) && int.TryParse(localPort, out var port))
        {
            try { WindowsProxy.Run(pid, port, signal); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
                or InvalidOperationException or WaitHandleCannotBeOpenedException or System.Net.Sockets.SocketException)
            {
                Environment.ExitCode = 1;
            }
            return;
        }
        // To customize application configuration such as set high DPI settings or default font,
        // see https://aka.ms/applicationconfiguration.
        ApplicationConfiguration.Initialize();
        if (args.Any(a => a.TrimStart('-', '/').Equals("Embedding", StringComparison.OrdinalIgnoreCase)))
        {
            ShellMenu.Serve(); // Explorer asking for «Revisar y abrir con NexS»
            return;
        }
        if (args is ["--setup", var autostart])
        {
            Installer.Setup(autostart == "1");
            return;
        }
        if (args is ["--setup"]) // the box was unticked: Windows Installer passes nothing
        {
            Installer.Setup(false);
            return;
        }
        if (args is ["--remove"])
        {
            Installer.Remove();
            return;
        }
        if (args is ["--safe-doc", var document])
        {
            SafeDoc.Run(document);
            return;
        }
        if (args is ["--check-open", var program])
        {
            SafeOpen.CheckOpen(program);
            return;
        }
        if (args is ["--safe-open", var unsafeFile])
        {
            SafeOpen.Run(unsafeFile);
            return;
        }
        if (args is ["--sandbox", var isolated])
        {
            try { Sandbox.Open(isolated, Path.GetFileName(isolated)); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { Overlay.Show(UiLang.Pick("No se pudo abrir Windows Sandbox: actívalo en «Características de Windows»", "Couldn’t start Windows Sandbox. Enable it in Windows Features"), wait: true); }
            return;
        }
        if (args is ["--clean", .. var files])
        {
            MetadataCleaner.Run(files);
            return;
        }
        if (args is not [.., "--app"]) // the keeper: runs NexS and brings it back if it ever dies
        {
            Keep(args);
            return;
        }
        Application.ThreadException += (_, e) => Crash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Crash(e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception); e.SetObserved(); };
        using var single = new Mutex(true, @"Local\NexS.App", out bool first);
        if (!first) // one NexS per session: show the running one instead
        {
            if (EventWaitHandle.TryOpenExisting(@"Local\NexS.Show", out var show)) using (show) show.Set();
            return;
        }
        WindowsProxy.RestoreLeftover();
        MetadataCleaner.InstallSendTo();
        SafeOpen.Install();
        var form = new UsbLinkForm(firstRun: !Prefs.WizardDone, open: !args.Contains("--tray"));
        Application.Run(form);
    }    

    private static string LogPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS", "errores.log");

    internal static void Log(Exception? error)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            // Never more than 1 MB: past that, keep the newest half.
            if (File.Exists(LogPath) && new FileInfo(LogPath).Length > 1 << 20) File.WriteAllText(LogPath, File.ReadAllText(LogPath)[^(512 * 1024)..]);
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {error}\n\n");
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    /// <summary>Any unexpected error: write it down and exit with a failure code so the keeper restarts NexS.</summary>
    private static void Crash(Exception? error)
    {
        Log(error);
        Environment.Exit(3);
    }

    /// <summary>
    /// Automatic recovery: NexS itself runs as a child of this small process. If it crashes, hangs
    /// up on an error or gets killed, it is started again within seconds (back in the tray, link and
    /// protections reconnect on their own). Quitting from the menu (exit code 0) ends both.
    /// </summary>
    private static void Keep(string[] args)
    {
        using var keeper = new Mutex(true, @"Local\NexS.Keeper", out bool first);
        if (!first)
        {
            if (EventWaitHandle.TryOpenExisting(@"Local\NexS.Show", out var show)) using (show) show.Set();
            return;
        }
        var crashes = new Queue<DateTime>();
        bool again = false;
        while (true)
        {
            var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false };
            foreach (string arg in args) start.ArgumentList.Add(arg);
            if (again && !args.Contains("--tray")) start.ArgumentList.Add("--tray");
            start.ArgumentList.Add("--app");
            using var app = System.Diagnostics.Process.Start(start);
            if (app == null) return;
            app.WaitForExit();
            if (app.ExitCode == 0) return; // the user quit
            crashes.Enqueue(DateTime.Now);
            while (crashes.Peek() < DateTime.Now.AddMinutes(-5)) crashes.Dequeue();
            if (crashes.Count > 5) return; // something is badly wrong: don't loop forever
            Thread.Sleep(1000 * crashes.Count);
            again = true;
        }
    }
}
