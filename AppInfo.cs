using System.Reflection;

namespace NotesSyncApp;

/// <summary>
/// Single source of truth for the application version. The version is set in
/// NotesSyncApp.csproj (&lt;Version&gt;) and can be overridden at publish time
/// (the release workflow passes the git tag).
/// </summary>
public static class AppInfo
{
    public static string Version { get; } = ReadVersion();

    private static string ReadVersion()
    {
        var assembly = typeof(AppInfo).Assembly;

        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(informational))
        {
            // Strip source-revision metadata such as "1.3.0+abc123" if present.
            var plus = informational.IndexOf('+');
            return plus >= 0 ? informational[..plus] : informational;
        }

        return assembly.GetName().Version is { } v ? $"{v.Major}.{v.Minor}.{v.Build}" : "dev";
    }
}
