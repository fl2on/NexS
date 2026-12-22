using System.Buffers.Binary;

namespace NexS;

internal static class ShareCopies
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "NexS-compartir");
    internal static bool IsCopy(string path) => path.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    internal static bool Supports(string path) => Path.GetExtension(path).ToLowerInvariant() is ".jpg" or ".jpeg" or ".jfif" or ".png" or ".webp";

    internal static string[] Prepare(string[] paths)
    {
        if (paths.Length is 0 or > 100 || !paths.All(Supports))
            throw new InvalidDataException(UiLang.Pick("Elige de 1 a 100 fotos JPG, PNG o WebP.", "Choose 1 to 100 JPG, PNG or WebP photos."));
        var folder = Directory.CreateTempSubdirectory("NexS-share-");
        string batch = Guid.NewGuid().ToString("N");
        var files = new List<string>();
        try
        {
            long total = 0;
            foreach (var path in paths)
            {
                using var input = File.OpenRead(path);
                if (input.Length is < 12 or > 67108864 || (total += input.Length) > 268435456)
                    throw new InvalidDataException(UiLang.Pick("Máximo 64 MB por foto y 256 MB por lote.", "Maximum 64 MB per photo and 256 MB per batch."));
                var data = new byte[input.Length];
                input.ReadExactly(data);
                byte[] clean = Path.GetExtension(path).ToLowerInvariant() switch
                {
                    ".png" when data.AsSpan(0,8).SequenceEqual(new byte[]{137,80,78,71,13,10,26,10}) => MetadataCleaner.CleanPng(data),
                    ".webp" when data.AsSpan(0,4).SequenceEqual("RIFF"u8) && data.AsSpan(8,4).SequenceEqual("WEBP"u8) => CleanWebP(data),
                    ".jpg" or ".jpeg" or ".jfif" when data[0]==255 && data[1]==216 => MetadataCleaner.CleanJpeg(data),
                    _ => throw new InvalidDataException(UiLang.Pick("La extensión no coincide con la imagen.", "The extension does not match the image."))
                };
                string name = Path.GetFileName(path);
                string dest = Path.Combine(folder.FullName,name);
                for (int i=2; File.Exists(dest); i++)
                    dest = Path.Combine(folder.FullName,$"{Path.GetFileNameWithoutExtension(name)} ({i}){Path.GetExtension(name)}");
                using var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                output.Write(clean);
                files.Add(Path.GetFileName(dest));
            }
            Directory.CreateDirectory(Root);
            string ready = Path.Combine(Root,batch);
            Directory.Move(folder.FullName,ready);
            return files.Select(n => Path.Combine(ready,n)).ToArray();
        }
        catch
        {
            foreach (var file in files) File.Delete(Path.Combine(folder.FullName,file));
            if (folder.Exists) folder.Delete();
            throw;
        }
    }

    internal static void Expire()
    {
        try
        {
            if (!Directory.Exists(Root) || File.GetAttributes(Root).HasFlag(FileAttributes.ReparsePoint)) return;
            foreach (var folder in new DirectoryInfo(Root).EnumerateDirectories())
            {
                if (!Guid.TryParseExact(folder.Name,"N",out _) || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)
                    || folder.CreationTimeUtc > DateTime.UtcNow.AddDays(-1)) continue;
                foreach (var file in folder.EnumerateFiles())
                    if (Supports(file.Name) && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)) file.Delete();
                folder.Delete();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    internal static byte[] CleanWebP(byte[] data)
    {
        if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4)) != data.Length-8) throw new InvalidDataException();
        using var output = new MemoryStream();
        output.Write(data,0,12);
        bool image = false;
        for (int i=12; i<data.Length;)
        {
            if (data.Length-i<8) throw new InvalidDataException();
            var tag = System.Text.Encoding.ASCII.GetString(data,i,4);
            uint n = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(i+4));
            if (n+(long)(n&1)>data.Length-i-8) throw new InvalidDataException();
            int size = (int)n + ((int)n & 1) + 8;
            if (tag is "VP8 " or "VP8L" or "ANMF") image = true;
            if (tag == "VP8X")
            {
                if (n != 10) throw new InvalidDataException();
                data[i+8] &= 0xf3;
            }
            if (tag is "VP8X" or "VP8 " or "VP8L" or "ICCP" or "ALPH" or "ANIM" or "ANMF") output.Write(data,i,size);
            i+=size;
        }
        if (!image) throw new InvalidDataException();
        var result = output.ToArray();
        BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(4),(uint)result.Length-8);
        return result;
    }
}
