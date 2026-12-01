using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Drop.Content;

/// <summary>
/// Converts Markdown to HTML for the "files" viewer. The page runs on the application origin, thus
/// the conversion must not let the author add active content:
/// raw HTML is disabled, generic attributes are not used, and links get only safe schemes.
/// Relative links and images point to the files of the same artifact.
/// </summary>
public static class MarkdownView
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml()
        .UsePipeTables()
        .UseTaskLists()
        .UseAutoLinks()
        .UseEmphasisExtras()
        .UseListExtras()
        .UseFootnotes()
        .UseAutoIdentifiers()
        .Build();

    private static readonly string[] SafeSchemes = ["http", "https", "mailto"];

    public static bool IsMarkdown(string path) =>
        path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase);

    /// <param name="filePath">The path of the Markdown file in the artifact (for relative links).</param>
    public static string ToHtml(string markdown, string slug, string filePath)
    {
        var doc = Markdown.Parse(markdown, Pipeline);
        var folder = filePath.Contains('/') ? filePath[..filePath.LastIndexOf('/')] : "";
        foreach (var link in doc.Descendants<LinkInline>())
        {
            link.Url = Rewrite(link.Url, link.IsImage, slug, folder);
        }

        return doc.ToHtml(Pipeline);
    }

    private static string? Rewrite(string? url, bool image, string slug, string folder)
    {
        if (string.IsNullOrWhiteSpace(url) || url.StartsWith('#'))
        {
            return url;
        }

        var colon = url.IndexOf(':');
        var slash = url.IndexOf('/');
        if (colon > 0 && (slash < 0 || colon < slash))
        {
            // An absolute URL: permit only the safe schemes. Images from other servers are not
            // shown (the page CSP permits images only from the application).
            var scheme = url[..colon].ToLowerInvariant();
            return SafeSchemes.Contains(scheme) && !image ? url : "#";
        }

        if (url.StartsWith("//", StringComparison.Ordinal))
        {
            return image ? "#" : "https:" + url;
        }

        // A relative path: resolve it in the artifact.
        var hash = url.IndexOf('#');
        var path = hash >= 0 ? url[..hash] : url;
        path = path.Split('?')[0];
        var resolved = Resolve(path.StartsWith('/') ? path.TrimStart('/') : (folder.Length > 0 ? folder + "/" : "") + path);
        if (resolved is null)
        {
            return "#";
        }

        var escaped = ContentUrls.EscapePath(Uri.UnescapeDataString(resolved));
        return image ? $"/v/{slug}/f/{escaped}" : $"/v/{slug}?p=%2F{Uri.EscapeDataString(Uri.UnescapeDataString(resolved))}";
    }

    /// <summary>Remove "." and ".." from a path. Return null if the path goes out of the artifact.</summary>
    private static string? Resolve(string path)
    {
        var parts = new List<string>();
        foreach (var part in path.Split('/'))
        {
            if (part is "" or ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (parts.Count == 0)
                {
                    return null;
                }

                parts.RemoveAt(parts.Count - 1);
                continue;
            }

            parts.Add(part);
        }

        return parts.Count == 0 ? null : string.Join('/', parts);
    }
}
