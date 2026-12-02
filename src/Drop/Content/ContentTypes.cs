using Microsoft.AspNetCore.StaticFiles;

namespace Drop.Content;

public static class ContentTypes
{
    private static readonly FileExtensionContentTypeProvider Provider = CreateProvider();

    private static FileExtensionContentTypeProvider CreateProvider()
    {
        var p = new FileExtensionContentTypeProvider();
        p.Mappings[".mjs"] = "text/javascript";
        p.Mappings[".js"] = "text/javascript";
        p.Mappings[".wasm"] = "application/wasm";
        p.Mappings[".webmanifest"] = "application/manifest+json";
        p.Mappings[".md"] = "text/markdown";
        p.Mappings[".markdown"] = "text/markdown";
        p.Mappings[".avif"] = "image/avif";
        p.Mappings[".webp"] = "image/webp";
        p.Mappings[".map"] = "application/json";
        p.Mappings[".yaml"] = "text/yaml";
        p.Mappings[".yml"] = "text/yaml";
        p.Mappings[".toml"] = "text/plain";
        p.Mappings[".log"] = "text/plain";
        p.Mappings[".cs"] = "text/plain";
        p.Mappings[".py"] = "text/plain";
        p.Mappings[".ts"] = "text/plain";
        p.Mappings[".sh"] = "text/plain";
        p.Mappings[".ipynb"] = "application/x-ipynb+json";
        p.Mappings[".jsonl"] = "application/jsonl";
        p.Mappings[".ndjson"] = "application/jsonl";
        p.Mappings[".mmd"] = "text/plain";
        p.Mappings[".mermaid"] = "text/plain";
        p.Mappings[".tsv"] = "text/tab-separated-values";
        return p;
    }

    public static string For(string path)
    {
        if (!Provider.TryGetContentType(path, out var type))
        {
            return "application/octet-stream";
        }

        var needsCharset = type.StartsWith("text/", StringComparison.Ordinal)
            || type is "application/json" or "application/jsonl" or "application/x-ipynb+json" or "application/xml" or "image/svg+xml" or "application/manifest+json";
        return needsCharset ? type + "; charset=utf-8" : type;
    }

    /// <summary>The types that a browser shows as a document that can run scripts (HTML, SVG, XML).</summary>
    public static bool IsActiveDocument(string contentType)
    {
        var media = contentType.Split(';')[0].Trim();
        return media is "text/html" or "application/xhtml+xml" or "image/svg+xml" or "text/xml" or "application/xml";
    }

    public static bool IsHtml(string path) =>
        path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
}
