using DocShelf.Util;

namespace DocShelf.Extract;

/// <summary>Legacy Office formats (.doc .xls .ppt .rtf .odt ...) and DXF drawings are converted by LibreOffice.</summary>
public static class OfficeConverter
{
    public static string? SofficePath => Proc.Which("soffice") ?? Proc.Which("libreoffice");

    /// <summary>Converts <paramref name="path"/> to <paramref name="targetExt"/> (docx, xlsx, pptx, pdf) inside <paramref name="workDir"/>.</summary>
    public static async Task<string> ConvertAsync(string path, string targetExt, string workDir, CancellationToken ct = default, int timeoutSeconds = 240)
    {
        var exe = SofficePath ?? throw new UnsupportedException("LibreOffice is needed to read this format (the Docker image includes it).");
        Directory.CreateDirectory(workDir);
        var profile = Path.Combine(Path.GetTempPath(), "docshelf-lo-" + Guid.NewGuid().ToString("N"));
        try
        {
            var result = await Proc.RunAsync(exe,
            [
                "-env:UserInstallation=" + new Uri(profile).AbsoluteUri, "--headless", "--norestore",
                "--convert-to", targetExt, "--outdir", workDir, path,
            ], TimeSpan.FromSeconds(timeoutSeconds), ct);
            if (result.TimedOut) throw new ExtractorException("LibreOffice took too long to convert the file.");
            var output = Path.Combine(workDir, Path.GetFileNameWithoutExtension(path) + "." + targetExt);
            if (result.ExitCode != 0 || !File.Exists(output))
                throw new ExtractorException("LibreOffice could not convert the file: " + Truncate(result.Stderr + result.Stdout));
            return output;
        }
        finally
        {
            try { Directory.Delete(profile, true); } catch (IOException) { }
        }
    }

    private static string Truncate(string s) => s.Length > 300 ? s[..300] : s;
}
