using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Drop.Content;

/// <summary>
/// Shows a Jupyter notebook (.ipynb) as a page: Markdown cells, code with highlighting and the outputs.
/// The page runs on the application origin, thus HTML and JavaScript outputs are not used.
/// The text output or an image output is shown instead.
/// </summary>
public static partial class Notebook
{
    public static bool IsNotebook(string path) => path.EndsWith(".ipynb", StringComparison.OrdinalIgnoreCase);

    /// <summary>The HTML of the notebook, or null if the file is not a valid notebook.</summary>
    public static string? ToHtml(string json, string slug, string filePath)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return null;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("cells", out var cells) || cells.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var ext = "." + Language(root) switch
            {
                "python" => "py",
                "csharp" or "c#" => "cs",
                "javascript" => "js",
                "typescript" => "ts",
                "sql" => "sql",
                "powershell" => "ps1",
                "java" => "java",
                "fsharp" or "f#" => "fs",
                var other => other,
            };

            var sb = new StringBuilder("<div class=\"nb\">");
            foreach (var cell in cells.EnumerateArray())
            {
                var type = Str(cell, "cell_type");
                var source = cell.TryGetProperty("source", out var s) ? JoinText(s) : "";
                switch (type)
                {
                    case "markdown":
                        sb.Append("<div class=\"nb-md markdown\">").Append(MarkdownView.ToHtml(source, slug, filePath)).Append("</div>");
                        break;
                    case "code":
                        var count = cell.TryGetProperty("execution_count", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32().ToString() : " ";
                        sb.Append("<div class=\"nb-cell\"><div class=\"nb-prompt\">[").Append(count).Append("]</div><div class=\"nb-body\">");
                        sb.Append("<div class=\"code nb-in\">").Append(CodeHighlight.ToHtml(source, "cell" + ext) ?? "<pre>" + Enc(source) + "</pre>").Append("</div>");
                        if (cell.TryGetProperty("outputs", out var outputs) && outputs.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var o in outputs.EnumerateArray())
                            {
                                Output(sb, o, slug, filePath);
                            }
                        }

                        sb.Append("</div></div>");
                        break;
                    default:
                        sb.Append("<pre class=\"nb-raw\">").Append(Enc(source)).Append("</pre>");
                        break;
                }
            }

            return sb.Append("</div>").ToString();
        }
    }

    /// <summary>A notebook text field: a string, or an array of lines.</summary>
    public static string JoinText(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.Array => string.Concat(e.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString())),
        _ => "",
    };

    private static void Output(StringBuilder sb, JsonElement o, string slug, string filePath)
    {
        switch (Str(o, "output_type"))
        {
            case "stream":
                var cls = Str(o, "name") == "stderr" ? "nb-out nb-err" : "nb-out";
                sb.Append("<pre class=\"").Append(cls).Append("\">").Append(Enc(o.TryGetProperty("text", out var t) ? JoinText(t) : "")).Append("</pre>");
                break;
            case "error":
                var trace = o.TryGetProperty("traceback", out var tb) && tb.ValueKind == JsonValueKind.Array
                    ? string.Join('\n', tb.EnumerateArray().Select(x => x.GetString() ?? ""))
                    : $"{Str(o, "ename")}: {Str(o, "evalue")}";
                sb.Append("<pre class=\"nb-out nb-err\">").Append(Enc(Ansi().Replace(trace, ""))).Append("</pre>");
                break;
            case "execute_result" or "display_data":
                if (!o.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                {
                    break;
                }

                // Images first, then Markdown, then the plain text. HTML and scripts are not safe on this origin.
                foreach (var image in new[] { "image/png", "image/jpeg", "image/gif", "image/webp" })
                {
                    if (data.TryGetProperty(image, out var img))
                    {
                        var b64 = Regex.Replace(JoinText(img), @"\s+", "");
                        if (Base64().IsMatch(b64))
                        {
                            sb.Append("<div class=\"nb-img\"><img alt=\"\" src=\"data:").Append(image).Append(";base64,").Append(b64).Append("\"></div>");
                            return;
                        }
                    }
                }

                if (data.TryGetProperty("image/svg+xml", out var svg))
                {
                    var b64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(JoinText(svg)));
                    sb.Append("<div class=\"nb-img\"><img alt=\"\" src=\"data:image/svg+xml;base64,").Append(b64).Append("\"></div>");
                }
                else if (data.TryGetProperty("text/markdown", out var md))
                {
                    sb.Append("<div class=\"nb-out markdown\">").Append(MarkdownView.ToHtml(JoinText(md), slug, filePath)).Append("</div>");
                }
                else if (data.TryGetProperty("text/plain", out var plain))
                {
                    sb.Append("<pre class=\"nb-out\">").Append(Enc(JoinText(plain))).Append("</pre>");
                }

                break;
        }
    }

    private static string Language(JsonElement root)
    {
        if (root.TryGetProperty("metadata", out var m) && m.ValueKind == JsonValueKind.Object)
        {
            if (m.TryGetProperty("language_info", out var li) && Str(li, "name") is { Length: > 0 } name)
            {
                return name.ToLowerInvariant();
            }

            if (m.TryGetProperty("kernelspec", out var ks) && Str(ks, "language") is { Length: > 0 } lang)
            {
                return lang.ToLowerInvariant();
            }
        }

        return "python";
    }

    private static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string Enc(string s) => WebUtility.HtmlEncode(s);

    [GeneratedRegex(@"\x1B\[[0-9;]*[A-Za-z]")]
    private static partial Regex Ansi();

    [GeneratedRegex(@"^[A-Za-z0-9+/]+={0,2}$")]
    private static partial Regex Base64();
}
