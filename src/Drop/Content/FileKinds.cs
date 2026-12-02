namespace Drop.Content;

/// <summary>How the viewer /v/ shows a file of a "files" artifact.</summary>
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
            || media is "application/json" or "application/jsonl" or "application/x-ipynb+json" or "application/xml"
                or "application/manifest+json" or "application/javascript")
        {
            return FileCategory.Text;
        }

        return FileCategory.Other;
    }

    /// <summary>
    /// The types that the application origin can send inline: the browser only shows or plays them.
    /// (An SVG in an &lt;img&gt; does not run scripts. If a user opens it directly, the CSP sandbox stops them.)
    /// </summary>
    public static bool IsPassive(FileCategory c) => c is FileCategory.Image or FileCategory.Video or FileCategory.Audio;
}
