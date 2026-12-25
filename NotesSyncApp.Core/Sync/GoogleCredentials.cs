using System.IO;
using System.Text.Json;

namespace NotesSyncApp;

/// <summary>
/// Checks the OAuth "client secret" JSON that Google Cloud Console downloads for an OAuth
/// client ID. The app used to accept any JSON file (including its own NotesSyncApp.deps.json)
/// and then failed deep inside the Google library with a cryptic message.
/// </summary>
public static class GoogleCredentials
{
    /// <summary>How to get a valid file, shown after the error reason.</summary>
    public const string WhereToGetIt =
        "Open Google Cloud Console > APIs & Services > Credentials, select your OAuth 2.0 Client ID " +
        "(type: Desktop app) and click \"Download JSON\". The Google Drive API must be enabled for the project.";

    /// <summary>
    /// Returns null when the text is a usable Google OAuth client secrets file, otherwise a short,
    /// human-readable reason that is safe to show to the user.
    /// </summary>
    public static string? Validate(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "The file is empty.";

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException)
        {
            return "The file is not valid JSON.";
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return "The file is not a Google OAuth client secrets file.";

            if (!root.TryGetProperty("installed", out var client) &&
                !root.TryGetProperty("web", out client))
            {
                return "This JSON is not a Google OAuth client secrets file (it has no \"installed\" or \"web\" section). " +
                       "A build file such as NotesSyncApp.deps.json is not the right file. " + WhereToGetIt;
            }

            if (client.ValueKind != JsonValueKind.Object ||
                !client.TryGetProperty("client_id", out var clientId) ||
                clientId.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(clientId.GetString()))
            {
                return "The Google OAuth client secrets file has no client_id. " + WhereToGetIt;
            }

            return null;
        }
    }

    /// <summary>Reads a credentials file and validates it; returns null when the file is usable.</summary>
    public static string? ValidateFile(string path)
    {
        try
        {
            return Validate(File.ReadAllText(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return $"The file could not be read: {ex.Message}";
        }
    }
}
