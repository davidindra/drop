using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace Drop.Localization;

/// <summary>
/// Translates the English user interface text to the language of the request.
/// The code contains English text. The Czech translations are in <c>cs.json</c>.
/// </summary>
public sealed class Text(IHttpContextAccessor http, ILogger<Text> logger)
{
    public const string CookieName = "drop-lang";
    private const string ItemKey = "drop.lang";
    private static readonly Catalog Cs = Catalog.Load("cs");
    private static readonly ConcurrentDictionary<string, bool> ReportedMissing = new();

    /// <summary>The language of the current request: "en" or "cs".</summary>
    public string Lang => http.HttpContext?.Items[ItemKey] as string ?? "en";

    /// <summary>The translation of an English text, or the English text if no translation is available.</summary>
    public string this[string en] => Translate(en);

    public string Format(string en, params object?[] args) =>
        string.Format(CultureInfo.InvariantCulture, Translate(en), args);

    /// <summary>
    /// A count with the correct plural form. English has two forms (1, other). Czech has three
    /// forms (1, 2-4, 5 and more). The English singular form is the key in <c>cs.json</c>.
    /// </summary>
    public string Plural(long n, string one, string other)
    {
        if (Lang == "cs")
        {
            if (Cs.Plurals.TryGetValue(one, out var forms))
            {
                var form = n == 1 ? forms[0] : n is >= 2 and <= 4 ? forms[1] : forms[2];
                return string.Format(CultureInfo.InvariantCulture, form, n);
            }

            ReportMissing(one);
        }

        return string.Format(CultureInfo.InvariantCulture, n == 1 ? one : other, n);
    }

    /// <summary>A file size such as "1.5 MB" (Czech: "1,5 MB").</summary>
    public string Size(long bytes) => Drop.Content.Format.Size(bytes, decimalComma: Lang == "cs");

    /// <summary>The translations for the JavaScript code in the page (JSON).</summary>
    public string ClientJson() => Lang == "cs" ? Cs.Json : "{}";

    /// <summary>Find the language of a request and keep it for the duration of the request.</summary>
    public static void Detect(HttpContext ctx)
    {
        var lang = ctx.Request.Cookies[CookieName];
        if (lang is not ("en" or "cs"))
        {
            lang = "en";
            foreach (var part in ctx.Request.Headers.AcceptLanguage.ToString().Split(','))
            {
                var tag = part.Split(';')[0].Trim().ToLowerInvariant();
                if (tag.StartsWith("cs", StringComparison.Ordinal) || tag.StartsWith("sk", StringComparison.Ordinal))
                {
                    lang = "cs";
                    break;
                }

                if (tag.StartsWith("en", StringComparison.Ordinal))
                {
                    break;
                }
            }
        }

        ctx.Items[ItemKey] = lang;
    }

    private string Translate(string en)
    {
        if (Lang != "cs")
        {
            return en;
        }

        if (Cs.Strings.TryGetValue(en, out var t))
        {
            return t;
        }

        ReportMissing(en);
        return en;
    }

    private void ReportMissing(string en)
    {
        if (ReportedMissing.TryAdd(en, true))
        {
            logger.LogWarning("Missing Czech translation in cs.json: {Text}", en);
        }
    }

    /// <summary>The translations of one language, from an embedded JSON file.</summary>
    internal sealed class Catalog
    {
        public Dictionary<string, string> Strings { get; init; } = [];
        public Dictionary<string, string[]> Plurals { get; init; } = [];
        public string Json { get; init; } = "{}";

        public static Catalog Load(string lang)
        {
            using var stream = typeof(Text).Assembly.GetManifestResourceStream($"Drop.Localization.{lang}.json")
                ?? throw new InvalidOperationException($"The translation file {lang}.json is not embedded.");
            using var reader = new StreamReader(stream);
            var json = reader.ReadToEnd();
            var doc = JsonSerializer.Deserialize<CatalogFile>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                ?? throw new InvalidOperationException($"The translation file {lang}.json is empty.");
            return new Catalog
            {
                Strings = doc.Strings ?? [],
                Plurals = doc.Plurals ?? [],
                Json = JsonSerializer.Serialize(new { strings = doc.Strings, plurals = doc.Plurals }),
            };
        }

        private sealed record CatalogFile(Dictionary<string, string>? Strings, Dictionary<string, string[]>? Plurals);
    }
}
