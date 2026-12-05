namespace Drop.Pages;

/// <summary>The English text for each audit action (the page translates it), and the filter groups.</summary>
public static class AuditLabels
{
    private static readonly Dictionary<string, string> Labels = new()
    {
        ["login"] = "Signed in",
        ["login.failed"] = "Wrong password at the sign-in",
        ["artifact.create"] = "Uploaded a new artifact",
        ["artifact.version"] = "Uploaded a new version",
        ["artifact.restore"] = "Restored a version",
        ["artifact.update"] = "Changed the settings",
        ["artifact.delete"] = "Deleted an artifact",
        ["share.create"] = "Created a share link",
        ["share.open"] = "Somebody opened a share link",
        ["share.revoke"] = "Revoked a share link",
        ["token.create"] = "Created an API token",
        ["token.revoke"] = "Revoked an API token",
        ["tag.create"] = "Created a tag",
        ["tag.update"] = "Changed a tag",
        ["tag.delete"] = "Deleted a tag",
        ["data.set"] = "Saved site data",
        ["data.delete"] = "Deleted a key of site data",
        ["data.clear"] = "Deleted all site data",
        ["maintenance.run"] = "Started the maintenance",
    };

    /// <summary>The filter groups: the first part of the action and its label.</summary>
    public static readonly (string Group, string Label)[] Groups =
    [
        ("login", "Sign-in"),
        ("artifact", "Artifacts"),
        ("share", "Share links"),
        ("token", "API tokens"),
        ("tag", "Tags"),
        ("data", "Site data"),
        ("maintenance", "Maintenance"),
    ];

    /// <summary>The label, or null for an action without a label (the page then shows the action name).</summary>
    public static string? For(string action) => Labels.GetValueOrDefault(action);

    /// <summary>True if the target is an artifact ID: the page shows a link to the artifact.</summary>
    public static bool TargetIsArtifact(string action) =>
        action.StartsWith("artifact.", StringComparison.Ordinal) || action.StartsWith("share.", StringComparison.Ordinal)
        || action.StartsWith("data.", StringComparison.Ordinal);
}
