using System.Text.RegularExpressions;
using Drop.Content;
using Drop.Data;

namespace Drop.Pages;

/// <summary>
/// The Open Graph data of a link: chat applications (WhatsApp, Slack, Telegram…) show the title,
/// the description and an image instead of the bare URL. drop gives it only for a public artifact
/// and for a share link, because a preview robot has no sign-in.
/// </summary>
/// <param name="Image">The absolute URL of a preview image, or null.</param>
public sealed partial record OpenGraph(string Title, string Description, string Url, string? Image = null)
{
    /// <summary>
    /// True for the robots that make a link preview. They get the preview data and do not open a share
    /// link: thus they do not use the link and do not count as a view.
    /// </summary>
    public static bool IsPreviewBot(HttpRequest request) => Bots().IsMatch(request.Headers.UserAgent.ToString());

    /// <summary>The description: the kind, the number of files, the size and the owner.</summary>
    public static string Describe(ArtifactRow a, Localization.Text t)
    {
        var kind = a.Kind == Kind.Site ? t["Site"] : a.FileCount == 1 ? t["File"] : t.Plural(a.FileCount ?? 0, "{0} file", "{0} files");
        return $"{kind} · {t.Size(a.TotalSize ?? 0)} · {a.OwnerName}";
    }

    /// <summary>The first image of the current version (the entry file first), or null.</summary>
    public static async Task<FileRow?> FirstImageAsync(Store store, ArtifactRow a)
    {
        if (a.CurrentVersionId is null)
        {
            return null;
        }

        var images = (await store.ListFilesAsync(a.CurrentVersionId))
            .Where(f => FileKinds.Of(f.ContentType, f.Path) == FileCategory.Image && !f.ContentType.StartsWith("image/svg", StringComparison.Ordinal))
            .ToList();
        return images.FirstOrDefault(f => f.Path == a.EntryPath) ?? images.FirstOrDefault();
    }

    [GeneratedRegex("facebookexternalhit|Facebot|Twitterbot|Slackbot|Slack-ImgProxy|WhatsApp|TelegramBot|Discordbot|LinkedInBot|SkypeUriPreview|"
        + "Iframely|Embedly|redditbot|Applebot|Pinterest|vkShare|Mattermost|Rocket\\.Chat|Synapse|matrix|Mastodon|Bluesky|Google-PageRenderer|MicrosoftPreview|Teams",
        RegexOptions.IgnoreCase)]
    private static partial Regex Bots();
}
