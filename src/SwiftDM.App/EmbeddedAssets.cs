using System.IO;
using System.Reflection;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SwiftDM.App;

internal static class EmbeddedAssets
{
    public static string EnsureExtractedFolder(string prefix, string targetRoot)
    {
        var asm = Assembly.GetExecutingAssembly();
        var names = asm.GetManifestResourceNames()
            .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (names.Count == 0)
            return targetRoot;

        if (Directory.Exists(targetRoot))
        {
            try { Directory.Delete(targetRoot, recursive: true); } catch { }
        }
        Directory.CreateDirectory(targetRoot);

        foreach (var resName in names)
        {
            var rel = resName[prefix.Length..].Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
            var outPath = Path.Combine(targetRoot, rel);
            var outDir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            using var stream = asm.GetManifestResourceStream(resName);
            if (stream is null) continue;

            using var fs = File.Create(outPath);
            stream.CopyTo(fs);
        }

        return targetRoot;
    }

    public static ImageSource? LoadWindowIcon()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("assets/swiftdm.ico");
            if (stream is null) return null;

            var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;

            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            return decoder.Frames.OrderByDescending(f => f.PixelWidth).FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    public static System.Drawing.Icon? LoadTrayIcon()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = asm.GetManifestResourceStream("assets/swiftdm.ico");
            if (stream is null) return null;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;
            return new System.Drawing.Icon(ms, 32, 32);
        }
        catch
        {
            return null;
        }
    }
}
