using ColorCode;
using ColorCode.Common;
using ColorCode.Styling;

namespace Drop.Content;

/// <summary>
/// Syntax highlighting of source code on the server (ColorCode, MIT). The result uses CSS classes;
/// <see cref="Css"/> gives the colors for the light mode and the dark mode.
/// </summary>
public static class CodeHighlight
{
    private static readonly Dictionary<string, string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        [".cs"] = LanguageId.CSharp,
        [".csx"] = LanguageId.CSharp,
        [".js"] = LanguageId.JavaScript,
        [".mjs"] = LanguageId.JavaScript,
        [".cjs"] = LanguageId.JavaScript,
        [".json"] = LanguageId.JavaScript,
        [".jsonl"] = LanguageId.JavaScript,
        [".ndjson"] = LanguageId.JavaScript,
        [".ipynb"] = LanguageId.JavaScript,
        [".ts"] = LanguageId.TypeScript,
        [".tsx"] = LanguageId.TypeScript,
        [".html"] = LanguageId.Html,
        [".htm"] = LanguageId.Html,
        [".cshtml"] = LanguageId.Html,
        [".css"] = LanguageId.Css,
        [".sql"] = LanguageId.Sql,
        [".xml"] = LanguageId.Xml,
        [".csproj"] = LanguageId.Xml,
        [".svg"] = LanguageId.Xml,
        [".py"] = LanguageId.Python,
        [".ps1"] = LanguageId.PowerShell,
        [".psm1"] = LanguageId.PowerShell,
        [".java"] = LanguageId.Java,
        [".php"] = LanguageId.Php,
        [".c"] = LanguageId.Cpp,
        [".h"] = LanguageId.Cpp,
        [".cpp"] = LanguageId.Cpp,
        [".hpp"] = LanguageId.Cpp,
        [".fs"] = LanguageId.FSharp,
        [".vb"] = LanguageId.VbDotNet,
        [".hs"] = LanguageId.Haskell,
    };

    private static readonly HtmlClassFormatter Formatter = new(StyleDictionary.DefaultLight);

    /// <summary>The CSS for the highlight classes: light colors, and dark colors in the dark mode.</summary>
    public static string Css { get; } =
        WithoutBody(new HtmlClassFormatter(StyleDictionary.DefaultLight).GetCSSString())
        + "\n@media (prefers-color-scheme: dark) {\n" + WithoutBody(new HtmlClassFormatter(StyleDictionary.DefaultDark).GetCSSString()) + "\n}\n";

    /// <summary>
    /// Remove the body rule of ColorCode. It writes the color as #AARRGGBB, which a browser reads as #RRGGBBAA,
    /// thus the dark page became red. The page has its own background.
    /// </summary>
    private static string WithoutBody(string css) =>
        System.Text.RegularExpressions.Regex.Replace(css, @"body\s*\{[^}]*\}", "");

    public static bool Supports(string path) => Extensions.ContainsKey(Path.GetExtension(path));

    /// <summary>The highlighted HTML of the code, or null if the language is not known. ColorCode escapes the code.</summary>
    public static string? ToHtml(string code, string path)
    {
        if (!Extensions.TryGetValue(Path.GetExtension(path), out var id) || Languages.FindById(id) is not { } language)
        {
            return null;
        }

        return Formatter.GetHtmlString(code, language);
    }
}
