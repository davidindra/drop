using System.Reflection;

namespace Drop;

/// <summary>The version of the application, for the footer.</summary>
public static class AppInfo
{
    public const string Repository = "https://github.com/davidindra/drop";

    private static readonly string Informational =
        typeof(AppInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";

    /// <summary>The version without the commit, for example "0.2.0".</summary>
    public static string Version { get; } = Informational.Split('+')[0];

    /// <summary>The full commit hash from the build (SourceRevisionId), or null if the build had no commit.</summary>
    public static string? Commit { get; } = Informational.Split('+') is [_, var sha, ..] && sha.Length >= 7 ? sha : null;
}
