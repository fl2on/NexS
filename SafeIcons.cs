using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace NexS;

/// <summary>
/// Icons for files NexS opens by default: the type's own Windows icon (PDF, Word, photo…) with a small
/// NexS shield in the corner, so you can tell at a glance they open safely. Made once per type, from
/// the icon Windows shows before NexS takes over.
/// </summary>
internal static class SafeIcons
{
    private static readonly string Folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NexS", "iconos");

    /// <summary>The .ico for this extension, or null if Windows wouldn't give its icon.</summary>
    internal static string? For(string ext)
    {
        string ico = Path.Combine(Folder, ext.TrimStart('.') + ".ico");
        if (File.Exists(ico)) return ico;
        try
        {
            Directory.CreateDirectory(Folder);
            using var original = TypeIcon(ext, 256);
            if (original == null) return null;
            var sizes = new[] { 256, 48, 32, 16 };
            var pngs = sizes.Select(size => Png(Badge(original, size))).ToList();
            using var file = new BinaryWriter(File.Create(ico));
            file.Write((short)0); file.Write((short)1); file.Write((short)sizes.Length); // ICONDIR
            int offset = 6 + 16 * sizes.Length;
            for (int i = 0; i < sizes.Length; i++)
            {
                file.Write((byte)(sizes[i] == 256 ? 0 : sizes[i])); file.Write((byte)(sizes[i] == 256 ? 0 : sizes[i]));
                file.Write((byte)0); file.Write((byte)0); file.Write((short)1); file.Write((short)32);
                file.Write(pngs[i].Length); file.Write(offset);
                offset += pngs[i].Length;
            }
            foreach (var png in pngs) file.Write(png);
            return ico;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException or ExternalException or ArgumentException) { return null; }
    }

    private static byte[] Png(Bitmap image)
    {
        using (image)
        using (var memory = new MemoryStream())
        {
            image.Save(memory, ImageFormat.Png);
            return memory.ToArray();
        }
    }

    /// <summary>The type icon scaled to size, a green shield with a check in the bottom-right corner.</summary>
    private static Bitmap Badge(Bitmap original, int size)
    {
        var image = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(image);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(original, 0, 0, size, size);
        float d = Math.Max(9, size * 0.46f), x = size - d, y = size - d;
        using var shield = new GraphicsPath();
        // A shield: flat top with rounded corners, sides curving to a point.
        shield.AddBezier(x + d * 0.5f, y + d * 0.04f, x + d * 0.68f, y + d * 0.14f, x + d * 0.86f, y + d * 0.16f, x + d * 0.96f, y + d * 0.16f);
        shield.AddBezier(x + d * 0.96f, y + d * 0.16f, x + d * 0.98f, y + d * 0.6f, x + d * 0.8f, y + d * 0.84f, x + d * 0.5f, y + d * 0.98f);
        shield.AddBezier(x + d * 0.5f, y + d * 0.98f, x + d * 0.2f, y + d * 0.84f, x + d * 0.02f, y + d * 0.6f, x + d * 0.04f, y + d * 0.16f);
        shield.AddBezier(x + d * 0.04f, y + d * 0.16f, x + d * 0.14f, y + d * 0.16f, x + d * 0.32f, y + d * 0.14f, x + d * 0.5f, y + d * 0.04f);
        shield.CloseFigure();
        using (var outline = new Pen(Color.White, Math.Max(1.2f, d * 0.09f)) { LineJoin = LineJoin.Round })
        using (var fill = new LinearGradientBrush(new RectangleF(x, y, d, d), Color.FromArgb(52, 215, 120), Color.FromArgb(24, 160, 88), 90f))
        {
            g.FillPath(fill, shield);
            g.DrawPath(outline, shield);
        }
        if (size >= 32)
            using (var check = new Pen(Color.White, Math.Max(1.5f, d * 0.11f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round })
                g.DrawLines(check, [new PointF(x + d * 0.3f, y + d * 0.52f), new PointF(x + d * 0.45f, y + d * 0.67f), new PointF(x + d * 0.72f, y + d * 0.38f)]);
        return image;
    }

    // ---- the type's icon, at any size, as Explorer draws it ----

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        void GetImage(SIZE size, int flags, out IntPtr bitmap);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE(int cx, int cy) { public int Cx = cx, Cy = cy; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, IntPtr bind, [MarshalAs(UnmanagedType.LPStruct)] Guid riid, out IShellItemImageFactory item);

    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, int code, ref short input, int inputSize, IntPtr output, int outputSize, out int returned, IntPtr overlapped);

    private static Bitmap? TypeIcon(string ext, int size)
    {
        // An empty file of that type: Explorer gives its type icon (never a thumbnail of real content).
        string sample = Path.Combine(Path.GetTempPath(), "nexs-icono" + ext);
        File.WriteAllBytes(sample, []);
        try
        {
            // A compressed profile folder would add Explorer's blue «compressed» arrows to the icon.
            using (var handle = File.OpenHandle(sample, FileMode.Open, FileAccess.ReadWrite))
            {
                short none = 0;
                DeviceIoControl(handle, 0x9C040 /* FSCTL_SET_COMPRESSION */, ref none, 2, IntPtr.Zero, 0, out _, IntPtr.Zero);
            }
            SHCreateItemFromParsingName(sample, IntPtr.Zero, typeof(IShellItemImageFactory).GUID, out var factory);
            factory.GetImage(new SIZE(size, size), 0x4 /* SIIGBF_ICONONLY */, out var hbitmap);
            try { return Alpha(hbitmap); }
            finally { DeleteObject(hbitmap); Marshal.ReleaseComObject(factory); }
        }
        finally { File.Delete(sample); }
    }

    /// <summary>An HBITMAP with its alpha channel kept (Image.FromHbitmap drops it).</summary>
    private static Bitmap Alpha(IntPtr hbitmap)
    {
        using var source = Image.FromHbitmap(hbitmap);
        var rect = new Rectangle(0, 0, source.Width, source.Height);
        var data = source.LockBits(rect, ImageLockMode.ReadOnly, source.PixelFormat);
        try
        {
            var copy = new Bitmap(source.Width, source.Height, data.Stride, PixelFormat.Format32bppArgb, data.Scan0);
            return new Bitmap(copy); // detach from the locked bits
        }
        finally { source.UnlockBits(data); }
    }
}
