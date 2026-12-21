using System.Collections.Specialized;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NexS;

// Accept a shell drop only over a supported upload client. Forward copies to the
// same window using OLE. No keystrokes, network interception or automatic send.
internal sealed class ShareMonitor : IDisposable
{
    private readonly System.Windows.Forms.Timer poll = new() { Interval = 40 };
    private readonly DropSurface surface = new();
    private static readonly HashSet<string> Clients = new(StringComparer.OrdinalIgnoreCase)
    {
        "Discord","DiscordPTB","DiscordCanary","Vesktop","WhatsApp","Telegram","Slack","Signal","Teams","ms-teams",
        "chrome","msedge","firefox","brave","vivaldi","opera","opera_gx","zen","librewolf","waterfox","Arc","ChatGPT"
    };
    private bool down, fromShell, ignored, forwarding;
    private Point origin;
    private IntPtr target, lastWindow;
    private bool lastSupported;
    private long nextCheck, nextDialog;
    private bool enabled;
    private readonly PickerCleaner picker = new();

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flag);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr h,StringBuilder b,int capacity);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h,out NativeRect rect);
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    private static IntPtr At(Point p) => GetAncestor(WindowFromPoint(p),2);
    internal static string ClassOf(IntPtr h)
    {
        var name = new StringBuilder(128);
        GetClassName(h,name,name.Capacity);
        return name.ToString();
    }

    internal static bool Supported(IntPtr h)
    {
        if (GetWindowThreadProcessId(h,out uint pid)==0) return false;
        try { using var p = Process.GetProcessById((int)pid); return Clients.Contains(p.ProcessName); }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    internal ShareMonitor()
    {
        _ = Task.Run(ShareCopies.Expire);
        surface.DragEnter += (_,e) =>
        {
            try
            {
                if (e.Data?.GetData(DataFormats.FileDrop) is string[] files && files.Length>0 && files.All(ShareCopies.Supports)
                    && e.AllowedEffect.HasFlag(DragDropEffects.Copy))
                {
                    e.Effect = DragDropEffects.Copy;
                    return;
                }
            }
            catch (ExternalException) { }
            ignored = true;
            surface.BeginInvoke(surface.Hide);
        };
        surface.DragOver += (_,e) => e.Effect = ignored ? DragDropEffects.None : e.AllowedEffect & DragDropEffects.Copy;
        surface.DragDrop += (_,e) =>
        {
            e.Effect = DragDropEffects.None;
            if (ignored || forwarding || !Prefs.AutoClean) return;
            try
            {
                if (e.Data?.GetData(DataFormats.FileDrop) is not string[] files || !files.All(ShareCopies.Supports)) return;
                e.Effect = DragDropEffects.Copy;
                forwarding = true;
                var destination = target;
                var at = new Point(e.X,e.Y);
                surface.Hide();
                surface.BeginInvoke(() => Forward(files,destination,at));
            }
            catch (ExternalException) { surface.Hide(); }
        };
        poll.Tick += (_,_) => Tick();
        poll.Start();
    }

    private void Tick()
    {
        if (forwarding) return;
        long now = Environment.TickCount64;
        if (now >= nextCheck)
        {
            enabled = Prefs.AutoClean;
            nextCheck = now+500;
        }
        if (!enabled) { surface.Hide(); down=false; return; }
        var point = Cursor.Position;
        if (GetAsyncKeyState(1)>=0)
        {
            if (down)
            {
                down = false;
                // Give OLE a chance to deliver the release before removing the target.
                if (surface.Visible) surface.BeginInvoke(() => { if (!down && !forwarding) surface.Hide(); });
            }
            if (now >= nextDialog)
            {
                nextDialog = now+150;
                picker.Check();
            }
            return;
        }
        if (!down)
        {
            down = true;
            ignored = false;
            origin = point;
            fromShell = ClassOf(At(point)) is "CabinetWClass" or "ExploreWClass" or "Progman" or "WorkerW";
            lastWindow=IntPtr.Zero;
            return;
        }
        if (ignored || !fromShell || Math.Abs(point.X-origin.X)+Math.Abs(point.Y-origin.Y)<12) return;
        var h=At(point);
        if (surface.Visible && h==surface.Handle) return;
        if (h!=lastWindow) {lastWindow=h;lastSupported=Supported(h);}
        if (!lastSupported || !GetWindowRect(h,out var r)) {surface.Hide();return;}
        target=h;
        var box=Rectangle.Intersect(Rectangle.FromLTRB(r.Left,r.Top,r.Right,r.Bottom),new Rectangle(point.X-120,point.Y-90,240,180));
        if (box.Width<=0||box.Height<=0)return;
        surface.Bounds=box;
        if (!surface.Visible) surface.Show();
    }

    internal static void CopyFiles(string[] paths)
    {
        var collection = new StringCollection();
        collection.AddRange(paths);
        Clipboard.SetFileDropList(collection);
    }

    private async void Forward(string[] paths,IntPtr destination,Point at)
    {
        try
        {
            var copies = await Task.Run(()=>ShareCopies.Prepare(paths));
            if (surface.IsDisposed) return;
            if (!Prefs.AutoClean || !Supported(destination) || !Deliver(surface,copies,destination,at))
                Overlay.Show(UiLang.Pick("No se adjuntaron las fotos · El destino cambió o la app rechazó la copia. Usa Enviar a → NexS y pega con Ctrl+V.", "The photos were not attached · The destination changed or the app rejected the copy. Use Send to → NexS and paste with Ctrl + V."));
        }
        catch (Exception e) { if (!surface.IsDisposed) Overlay.Show((UiLang.English ? $"The photos were not attached · {e.Message}" : $"No se adjuntaron las fotos · {e.Message}")); }
        finally { forwarding=false; down=false; }
    }


    internal static bool Deliver(Control source,string[] copies,IntPtr destination,Point at)
    {
        bool SameTarget() => At(Cursor.Position)==destination && Math.Abs(Cursor.Position.X-at.X)<32 && Math.Abs(Cursor.Position.Y-at.Y)<32;
        if (destination==IntPtr.Zero || !SameTarget() || Control.MouseButtons!=MouseButtons.None) return false;
        var data = new DataObject(DataFormats.FileDrop,copies);
        // OLE waits for mouse input even if the original button was already released.
        // Nudge by one pixel only if the pointer is stationary over the intended target.
        var initial = Cursor.Position;
        var adjacent = new Point(initial.X + 1, initial.Y);
        using var wake = new System.Threading.Timer(_ =>
        {
            if (Cursor.Position.Equals(initial) && At(adjacent)==destination) Cursor.Position=adjacent;
            else if (Cursor.Position.Equals(adjacent) && At(initial)==destination) Cursor.Position=initial;
        },null,45,100);
        long end = Environment.TickCount64+1200;

        void Check(object? _,QueryContinueDragEventArgs args)
        {
            args.Action = args.EscapePressed || Environment.TickCount64>end || !SameTarget() || (args.KeyState & 3)!=0
                ? DragAction.Cancel : DragAction.Drop;
        }
        source.QueryContinueDrag+=Check;

        try {return source.DoDragDrop(data,DragDropEffects.Copy)==DragDropEffects.Copy;}
        finally {source.QueryContinueDrag-=Check;}
    }

    public void Dispose()
    {
        poll.Dispose();
        surface.Dispose();
    }

    private sealed class DropSurface : Form
    {
        protected override bool ShowWithoutActivation => true;
        protected override CreateParams CreateParams
        {
            get {var cp=base.CreateParams;cp.ExStyle|=0x08000000|0x80;return cp;}
        }
        internal DropSurface()
        {
            FormBorderStyle=FormBorderStyle.None;
            StartPosition=FormStartPosition.Manual;
            ShowInTaskbar=false;
            TopMost=true;
            AllowDrop=true;
            Opacity=0.01;
            Text=UiLang.Pick("NexS · Fotos para compartir", "NexS · Photos to share");
        }
    }
}
