namespace Drop.Content;

/// <summary>Jak soubor zobrazit v prohlížeči /v/ u artefaktu typu „soubory“.</summary>
public enum FileCategory { Image, Video, Audio, Pdf, Text, Other }

public static class FileKinds
{
    public static FileCategory Of(string contentType, string path)
    {
        var media = contentType.Split(';')[0].Trim().ToLowerInvariant();
        if (media.StartsWith("image/", StringComparison.Ordinal) && media != "image/x-icon" && media != "image/tiff")
        {
            return FileCategory.Image;
        }

        if (media.StartsWith("video/", StringComparison.Ordinal))
        {
            return FileCategory.Video;
        }

        if (media.StartsWith("audio/", StringComparison.Ordinal))
        {
            return FileCategory.Audio;
        }

        if (media == "application/pdf")
        {
            return FileCategory.Pdf;
        }

        if (media.StartsWith("text/", StringComparison.Ordinal)
            || media is "application/json" or "application/xml" or "application/manifest+json" or "application/javascript")
        {
            return FileCategory.Text;
        }

        return FileCategory.Other;
    }

    /// <summary>
    /// Typy, které jde z originu aplikace poslat inline: prohlížeč je jen zobrazí/přehraje.
    /// (SVG přes &lt;img&gt; skripty nespouští, při přímém otevření je zastaví CSP sandbox.)
    /// </summary>
    public static bool IsPassive(FileCategory c) => c is FileCategory.Image or FileCategory.Video or FileCategory.Audio;
}
