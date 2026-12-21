using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace NexS;

// Only change the filename field of an Open dialog in a supported client, and
// only while the same dialog, folder and selection are still active.
internal sealed class PickerCleaner
{
    private delegate bool ChildCallback(IntPtr child,IntPtr state);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr h,ChildCallback callback,IntPtr state);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr h);
    [DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr h);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr h,StringBuilder buffer,int capacity);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageTimeoutW")]
    private static extern IntPtr ReadText(IntPtr h,uint msg,IntPtr size,StringBuilder text,uint flags,uint timeout,out IntPtr result);
    [DllImport("user32.dll",CharSet=CharSet.Unicode,EntryPoint="SendMessageTimeoutW")]
    private static extern IntPtr SetText(IntPtr h,uint msg,IntPtr size,string text,uint flags,uint timeout,out IntPtr result);
    private static string TextOf(IntPtr h)
    {
        var b=new StringBuilder(8192);
        return ReadText(h,13,b.Capacity,b,2,80,out _)==IntPtr.Zero?"":b.ToString();
    }

    private static (IntPtr edit,string folder,string value) Selection(IntPtr h)
    {
        IntPtr edit=IntPtr.Zero;
        string folder="";
        EnumChildWindows(h,(child,_)=>{
            var tag=ShareMonitor.ClassOf(child);
            if (tag=="Edit")
            {
                for(var parent=child;parent!=IntPtr.Zero && parent!=h;parent=GetParent(parent))
                    if (GetDlgCtrlID(parent) is 1148 or 1152) {edit=child;break;}
            }
            if(tag=="ToolbarWindow32")
            {
                var label=new StringBuilder(2048);
                GetWindowText(child,label,label.Capacity);
                string text=label.ToString();
                int separator=text.IndexOf(": ",StringComparison.Ordinal);
                if(separator>=0 && Path.IsPathFullyQualified(text[(separator+2)..])) folder=text[(separator+2)..];
            }
            return true;
        },IntPtr.Zero);
        return (edit,folder,edit==IntPtr.Zero?"":TextOf(edit));
    }

    private bool busy;
    private (IntPtr,string,string) last;
    internal async void Check()
    {
        if (busy) return;
        var h=ShareMonitor.GetForegroundWindow();
        if (ShareMonitor.ClassOf(h)!="#32770") {last=default;return;}
        if (!ShareMonitor.Supported(h)) return;
        var caption=new StringBuilder(256);
        GetWindowText(h,caption,caption.Capacity);
        if (!Regex.IsMatch(caption.ToString(),@"^(Abrir|Open|Seleccionar (archivos?|fotos?)|Elegir archivos?|Subir archivos?|File Upload|Choose Files?|Select Files?|Upload Files?|Adjuntar archivos?)$",RegexOptions.IgnoreCase)) return;
        var choice=Selection(h);
        if (choice==last || string.IsNullOrWhiteSpace(choice.value)) return;
        last=choice;
        busy=true;
        try
        {
            var names=choice.value.Trim().StartsWith('"') ? choice.value.Split('"',StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries) : [choice.value];
            if (names.Length is 0 or >100 || names.Any(n=>n.IndexOfAny(['*','?'])>=0)) return;
            if (choice.folder.Length==0 && names.Any(n=>!Path.IsPathFullyQualified(n))) return;
            var paths=names.Select(n=>Path.GetFullPath(Path.Combine(choice.folder,n))).ToArray();
            if (paths.Any(ShareCopies.IsCopy) || paths.Any(p=>p.StartsWith(@"\\"))) return;
            var copies=await Task.Run(()=>
            {
                var selected=new List<string>();
                foreach (string path in paths)
                {
                    var actual=path;
                    if (!File.Exists(actual))
                    {
                        // The shell may omit known extensions. Never guess between matches.
                        var dir=Path.GetDirectoryName(path);
                        if (!Directory.Exists(dir)) return null;
                        var matches=Directory.EnumerateFiles(dir,Path.GetFileName(path)+".*")
                            .Where(f=>string.Equals(Path.GetFileNameWithoutExtension(f),Path.GetFileName(path),StringComparison.OrdinalIgnoreCase))
                            .Take(2).ToArray();
                        if (matches.Length!=1) return null;
                        actual=matches[0];
                    }
                    if (!ShareCopies.Supports(actual)) return null;
                    selected.Add(actual);
                }
                return ShareCopies.Prepare(selected.ToArray());
            });
            if (copies==null || !Prefs.AutoClean || ShareMonitor.GetForegroundWindow()!=h || Selection(h)!=choice) return;
            string value=copies.Length==1?copies[0]:string.Join(" ",copies.Select(p=>"\""+p+"\""));
            if (SetText(choice.edit,12,IntPtr.Zero,value,2,150,out var ok)==IntPtr.Zero || ok==IntPtr.Zero)
                Overlay.Show(UiLang.Pick("No se pudo sustituir la selección · La aplicación conserva los originales.", "Could not replace selection · The application retains the originals."));
        }
        catch (Exception e) {Overlay.Show((UiLang.English ? $"Copies not prepared · {e.Message}" : $"No se prepararon las copias · {e.Message}"));}
        finally {busy=false;}
    }
}
