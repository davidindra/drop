namespace Drop.Pages;

public sealed record UploadWidget(string Endpoint, string Method, string Mode)
{
    public static UploadWidget New { get; } = new("/api/v1/artifacts", "POST", "new");

    public static UploadWidget Version(string slug) => new($"/api/v1/artifacts/{slug}", "PUT", "version");
}

public sealed record VisibilityPicker(string Value, bool AutoSubmit);

public sealed record SettingsMenu(Data.ArtifactRow A, bool InViewer);
