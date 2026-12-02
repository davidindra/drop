using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Drop.Content;

/// <summary>A rendered preview of a text file. <paramref name="Class"/> is the CSS class of the container.</summary>
/// <param name="Note">A short English text below the preview (for example, only a part is shown), or null.</param>
public sealed record Preview(string Html, string Class, string? Note = null, int? NoteCount = null);

/// <summary>
/// Previews of text formats in the "files" viewer: Markdown, Jupyter notebooks, CSV and TSV as a table,
/// Mermaid diagrams, and JSON with indentation. All text is HTML-encoded: the page runs on the application origin.
/// </summary>
public static class Previews
{
    public const string MermaidVersion = "11.17.2";
    public const string MermaidUrl = "/vendor/mermaid-" + MermaidVersion + ".js";

    private const int MaxRows = 1000;
    private const int MaxColumns = 100;

    /// <summary>The text that the viewer must read for a preview: a notebook contains images, thus it can be large.</summary>
    public static long ReadLimit(string path) => Notebook.IsNotebook(path) ? 20 * 1024 * 1024 : 200 * 1024;

    public static bool IsCsv(string path) => Ext(path) is ".csv" or ".tsv";

    public static bool IsMermaid(string path) => Ext(path) is ".mmd" or ".mermaid";

    /// <summary>A rendered preview, or null if the file has no special preview (then the viewer shows the text or the code).</summary>
    public static Preview? For(string text, string path, string slug, bool truncated)
    {
        if (MarkdownView.IsMarkdown(path))
        {
            return new Preview(MarkdownView.ToHtml(text, slug, path), "markdown");
        }

        if (Notebook.IsNotebook(path) && !truncated && Notebook.ToHtml(text, slug, path) is { } nb)
        {
            return new Preview(nb, "nb");
        }

        if (IsMermaid(path))
        {
            return new Preview($"<pre><code class=\"language-mermaid\">{WebUtility.HtmlEncode(text)}</code></pre>", "markdown");
        }

        return IsCsv(path) ? Table(text, path, truncated) : null;
    }

    /// <summary>True if the HTML contains a Mermaid block: the page then loads the Mermaid script.</summary>
    public static bool HasMermaid(string? html) => html?.Contains("class=\"language-mermaid\"", StringComparison.Ordinal) == true;

    /// <summary>
    /// JSON with indentation if the file is one long line (a typical output of a program), else null.
    /// JSON Lines: each record with indentation, with an empty line between the records.
    /// </summary>
    public static string? PrettyJson(string text, string path, bool truncated)
    {
        var ext = Ext(path);
        if (ext is ".jsonl" or ".ndjson")
        {
            var lines = text.Split('\n');
            if (truncated && lines.Length > 1)
            {
                lines = lines[..^1]; // the last line is not complete
            }

            var sb = new StringBuilder();
            foreach (var line in lines.Where(l => l.Trim().Length > 0))
            {
                sb.Append(Indent(line) ?? line.TrimEnd()).Append("\n\n");
            }

            return sb.ToString().TrimEnd();
        }

        if (ext != ".json" || truncated)
        {
            return null;
        }

        var newlines = text.Count(ch => ch == '\n');
        return text.Length / (newlines + 1) > 200 ? Indent(text) : null;
    }

    private static string? Indent(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            return JsonSerializer.Serialize(doc.RootElement, new JsonSerializerOptions
            {
                WriteIndented = true,
                // Only for the display: the text goes through the HTML encoder later.
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>CSV or TSV as an HTML table. The first row is the header. The separator is found from the first line.</summary>
    private static Preview? Table(string text, string path, bool truncated)
    {
        var first = text.Split('\n', 2)[0];
        var sep = Ext(path) == ".tsv" ? '\t' : new[] { ',', ';', '\t', '|' }.MaxBy(c => first.Count(x => x == c));
        var rows = Parse(text, sep, MaxRows + 2);
        if (truncated && rows.Count > 1)
        {
            rows.RemoveAt(rows.Count - 1); // the last row is not complete
        }

        if (rows.Count == 0 || rows.All(r => r.Count < 2))
        {
            return null; // not a table: show the text
        }

        var more = rows.Count > MaxRows + 1 || truncated;
        var body = rows.Skip(1).Take(MaxRows).ToList();
        var columns = Math.Min(MaxColumns, rows.Max(r => r.Count));
        var sb = new StringBuilder("<table><thead><tr>");
        foreach (var cell in Pad(rows[0], columns))
        {
            sb.Append("<th>").Append(WebUtility.HtmlEncode(cell)).Append("</th>");
        }

        sb.Append("</tr></thead><tbody>");
        foreach (var row in body)
        {
            sb.Append("<tr>");
            foreach (var cell in Pad(row, columns))
            {
                // numbers align to the right, as in a spreadsheet
                var num = double.TryParse(cell.Replace(',', '.'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _);
                sb.Append(num ? "<td class=\"n\">" : "<td>").Append(WebUtility.HtmlEncode(cell)).Append("</td>");
            }

            sb.Append("</tr>");
        }

        sb.Append("</tbody></table>");
        return more
            ? new Preview(sb.ToString(), "table", "Only the first {0} rows are shown.", body.Count)
            : new Preview(sb.ToString(), "table");
    }

    private static IEnumerable<string> Pad(List<string> row, int columns) =>
        row.Take(columns).Concat(Enumerable.Repeat("", Math.Max(0, columns - row.Count)));

    /// <summary>A CSV parser (RFC 4180): quotes, double quotes in a quoted field, and line breaks in a quoted field.</summary>
    public static List<List<string>> Parse(string text, char sep, int maxRows)
    {
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length && rows.Count < maxRows; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"')
                {
                    field.Append('"');
                    i++;
                }
                else if (ch == '"')
                {
                    quoted = false;
                }
                else
                {
                    field.Append(ch);
                }
            }
            else if (ch == '"' && field.Length == 0)
            {
                quoted = true;
            }
            else if (ch == sep)
            {
                row.Add(field.ToString());
                field.Clear();
            }
            else if (ch == '\n')
            {
                row.Add(field.ToString().TrimEnd('\r'));
                field.Clear();
                rows.Add(row);
                row = [];
            }
            else
            {
                field.Append(ch);
            }
        }

        if (field.Length > 0 || row.Count > 0)
        {
            row.Add(field.ToString().TrimEnd('\r'));
            rows.Add(row);
        }

        return rows;
    }

    private static string Ext(string path) => Path.GetExtension(path).ToLowerInvariant();

    /// <summary>Send the Mermaid script (MIT license) from the embedded gzip file. The URL contains the version, thus the browser keeps it.</summary>
    public static IResult MermaidScript(HttpContext ctx)
    {
        ctx.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
        ctx.Response.Headers.Vary = "Accept-Encoding";
        if (ctx.Request.Headers.AcceptEncoding.ToString().Contains("gzip", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.Headers.ContentEncoding = "gzip";
            return Results.Bytes(MermaidGzip.Value, "text/javascript; charset=utf-8");
        }

        using var unzip = new GZipStream(new MemoryStream(MermaidGzip.Value), CompressionMode.Decompress);
        var ms = new MemoryStream();
        unzip.CopyTo(ms);
        return Results.Bytes(ms.ToArray(), "text/javascript; charset=utf-8");
    }

    private static readonly Lazy<byte[]> MermaidGzip = new(() =>
    {
        using var s = typeof(Previews).Assembly.GetManifestResourceStream("Drop.vendor.mermaid.js.gz")!;
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    });
}
