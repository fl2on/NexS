using System.Drawing.Imaging;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;

namespace NexS;

/// <summary>
/// Safe documents, after Dangerzone's idea: a downloaded PDF or Word file can hide scripts, macros,
/// links and exploits. NexS turns every page into plain pixels and rebuilds a new PDF from those
/// images ("name (seguro NexS).pdf"), so nothing active survives. The original stays untouched.
/// The conversion runs in a separate NexS process; Word files are opened read-only by Word with
/// macros forced off, exported, and then flattened to pixels too.
/// </summary>
internal static class SafeDoc
{
    private static readonly string[] Kinds = [".pdf", ".docx", ".doc", ".rtf", ".odt", ".docm"];

    internal static List<FileSystemWatcher> Watch()
    {
        var watchers = new List<FileSystemWatcher>();
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        foreach (string folder in new[] { Path.Combine(home, "Downloads"), Environment.GetFolderPath(Environment.SpecialFolder.Desktop) })
        {
            if (!Directory.Exists(folder)) continue;
            var watcher = new FileSystemWatcher(folder) { NotifyFilter = NotifyFilters.FileName };
            watcher.Created += (_, e) => Queue(e.FullPath);
            watcher.Renamed += (_, e) => Queue(e.FullPath); // browsers rename .crdownload when done
            watcher.EnableRaisingEvents = Prefs.SafeDocs;
            watchers.Add(watcher);
        }
        return watchers;
    }

    private static void Queue(string path)
    {
        if (Array.IndexOf(Kinds, Path.GetExtension(path).ToLowerInvariant()) < 0 || path.Contains("(seguro NexS)") || Path.GetFileName(path).StartsWith("~$")) return;
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500); // let the browser finish and release it
            using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Application.ExecutablePath)
            {
                ArgumentList = { "--safe-doc", path },
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        });
    }

    /// <summary>Child process entry point.</summary>
    internal static void Run(string source)
    {
        source = Path.GetFullPath(source); // WinRT wants a normalized Windows path
        string target = Path.Combine(Path.GetDirectoryName(source)!, Path.GetFileNameWithoutExtension(source) + " (seguro NexS).pdf");
        try
        {
            int pages = Convert(source, target);
            Overlay.Show((UiLang.English ? $"Safe document created · {pages} pág. · {Path.GetFileName(target)}" : $"Documento seguro creado · {pages} pág. · {Path.GetFileName(target)}"), wait: true);
        }
        catch (Exception error) // any failure here must end in a clear message, never a crash
        {
            try { File.WriteAllText(Path.Combine(Path.GetTempPath(), "nexs-safedoc.log"), error.ToString()); } catch (IOException) { }
            Overlay.Show((UiLang.English ? $"Could not make a secure copy of {Path.GetFileName(source)}. Only open it if you trust its source." : $"No se pudo hacer una copia segura de {Path.GetFileName(source)}. No lo abras si no confías en él."), wait: true);
        }
    }

    /// <summary>Any document (PDF, Word, PowerPoint, Excel) to a pixels-only PDF. Returns the page count.</summary>
    internal static int Convert(string source, string target)
    {
        string? temp = null;
        try
        {
            string pdf = source;
            string ext = Path.GetExtension(source).ToLowerInvariant();
            if (ext != ".pdf")
            {
                temp = Path.Combine(Path.GetTempPath(), "nexs-" + Guid.NewGuid().ToString("N") + ".pdf");
                if (ext is ".ppt" or ".pptx" or ".pptm" or ".pps" or ".ppsx" or ".odp") PowerPointToPdf(source, temp);
                else if (ext is ".xls" or ".xlsx" or ".xlsm" or ".ods" or ".csv") ExcelToPdf(source, temp);
                else WordToPdf(source, temp);
                pdf = temp;
            }
            return Rasterize(pdf, target);
        }
        finally
        {
            if (temp != null) try { File.Delete(temp); } catch (IOException) { }
        }
    }

    private static void PowerPointToPdf(string source, string pdf)
    {
        var type = Type.GetTypeFromProgID("PowerPoint.Application") ?? throw new InvalidOperationException(UiLang.Pick("PowerPoint no está instalado", "PowerPoint is not installed"));
        dynamic app = Activator.CreateInstance(type)!;
        try
        {
            app.AutomationSecurity = 3; // no macros
            dynamic deck = app.Presentations.Open(source, -1, 0, 0); // read-only, untitled no, no window
            try { deck.SaveAs(pdf, 32); } // ppSaveAsPDF
            finally { deck.Close(); }
        }
        finally { app.Quit(); }
    }

    private static void ExcelToPdf(string source, string pdf)
    {
        var type = Type.GetTypeFromProgID("Excel.Application") ?? throw new InvalidOperationException(UiLang.Pick("Excel no está instalado", "Excel is not installed"));
        dynamic app = Activator.CreateInstance(type)!;
        try
        {
            app.Visible = false;
            app.DisplayAlerts = false;
            app.AutomationSecurity = 3;
            dynamic book = app.Workbooks.Open(source, 0, true); // no link updates, read-only
            try { book.ExportAsFixedFormat(0, pdf); } // xlTypePDF
            finally { book.Close(false); }
        }
        finally { app.Quit(); }
    }

    private static void WordToPdf(string source, string pdf)
    {
        var type = Type.GetTypeFromProgID("Word.Application") ?? throw new InvalidOperationException(UiLang.Pick("Word no está instalado", "Word is not installed"));
        dynamic word = Activator.CreateInstance(type)!;
        try
        {
            word.Visible = false;
            word.DisplayAlerts = 0;
            word.AutomationSecurity = 3; // msoAutomationSecurityForceDisable: no macros, ever
            // Read-only, macros forced off, no links updated. (Protected View can't export, so this is
            // the safest way Word converts; the result is then flattened to pixels like any PDF.)
            dynamic doc = word.Documents.Open(source, false, true, false);
            try { doc.ExportAsFixedFormat(pdf, 17); } // wdExportFormatPDF
            finally { doc.Close(false); }
        }
        finally { word.Quit(false); }
    }

    private const int MaxPages = 300;

    /// <summary>Renders every page to pixels (Windows' own PDF engine) and writes a PDF made only of those images.</summary>
    private static int Rasterize(string source, string target)
    {
        var file = Windows.Storage.StorageFile.GetFileFromPathAsync(source).AsTask().GetAwaiter().GetResult();
        var doc = Windows.Data.Pdf.PdfDocument.LoadFromFileAsync(file).AsTask().GetAwaiter().GetResult();
        int count = (int)Math.Min(doc.PageCount, MaxPages);
        var pages = new List<(byte[] Jpeg, int W, int H, double PtW, double PtH)>();
        for (uint i = 0; i < count; i++)
        {
            using var page = doc.GetPage(i);
            double ptW = page.Size.Width * 0.75, ptH = page.Size.Height * 0.75; // DIPs (1/96 in) to points
            uint width = (uint)Math.Max(1, page.Size.Width * 150 / 96); // 150 dpi: sharp text, small file
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            page.RenderToStreamAsync(stream, new Windows.Data.Pdf.PdfPageRenderOptions { DestinationWidth = width, BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255) })
                .AsTask().GetAwaiter().GetResult();
            using var png = stream.AsStreamForRead();
            using var image = new Bitmap(png);
            using var flat = new Bitmap(image.Width, image.Height, PixelFormat.Format24bppRgb);
            using (var g = Graphics.FromImage(flat)) { g.Clear(Color.White); g.DrawImage(image, 0, 0, image.Width, image.Height); }
            using var jpeg = new MemoryStream();
            var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
            using var quality = new EncoderParameters(1);
            quality.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 85L);
            flat.Save(jpeg, codec, quality);
            pages.Add((jpeg.ToArray(), flat.Width, flat.Height, ptW, ptH));
        }
        File.WriteAllBytes(target, ImagesToPdf(pages));
        return count;
    }

    /// <summary>A minimal PDF: one page per JPEG, nothing else.</summary>
    internal static byte[] ImagesToPdf(List<(byte[] Jpeg, int W, int H, double PtW, double PtH)> pages)
    {
        using var output = new MemoryStream();
        var offsets = new List<long>();
        void Write(string text) { var b = Encoding.Latin1.GetBytes(text); output.Write(b); }
        void Begin(int id) { while (offsets.Count < id) offsets.Add(0); offsets[id - 1] = output.Position; Write($"{id} 0 obj\n"); }
        string F(double v) => v.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        Write("%PDF-1.4\n%\xE2\xE3\xCF\xD3\n");
        int n = pages.Count;
        // 1 catalog, 2 pages, then per page: page, image, content
        Begin(1); Write("<< /Type /Catalog /Pages 2 0 R >>\nendobj\n");
        Begin(2);
        Write("<< /Type /Pages /Count " + n + " /Kids [" + string.Join(" ", Enumerable.Range(0, n).Select(i => $"{3 + i * 3} 0 R")) + "] >>\nendobj\n");
        for (int i = 0; i < n; i++)
        {
            var (jpeg, w, h, ptW, ptH) = pages[i];
            int page = 3 + i * 3, image = page + 1, content = page + 2;
            Begin(page);
            Write($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 {F(ptW)} {F(ptH)}] /Resources << /XObject << /Im0 {image} 0 R >> >> /Contents {content} 0 R >>\nendobj\n");
            Begin(image);
            Write($"<< /Type /XObject /Subtype /Image /Width {w} /Height {h} /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /DCTDecode /Length {jpeg.Length} >>\nstream\n");
            output.Write(jpeg);
            Write("\nendstream\nendobj\n");
            string draw = $"q {F(ptW)} 0 0 {F(ptH)} 0 0 cm /Im0 Do Q";
            Begin(content);
            Write($"<< /Length {draw.Length} >>\nstream\n{draw}\nendstream\nendobj\n");
        }
        long xref = output.Position;
        Write($"xref\n0 {offsets.Count + 1}\n0000000000 65535 f \n");
        foreach (long offset in offsets) Write($"{offset:D10} 00000 n \n");
        Write($"trailer\n<< /Size {offsets.Count + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }
}
