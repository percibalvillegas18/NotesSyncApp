using NotesSyncApp;

public class GoogleCredentialsTests
{
    [Fact]
    public void InstalledClientSecrets_IsAccepted()
    {
        const string json = """
            { "installed": { "client_id": "123.apps.googleusercontent.com", "client_secret": "s" } }
            """;

        Assert.Null(GoogleCredentials.Validate(json));
    }

    [Fact]
    public void WebClientSecrets_IsAccepted()
    {
        const string json = """
            { "web": { "client_id": "123.apps.googleusercontent.com", "client_secret": "s" } }
            """;

        Assert.Null(GoogleCredentials.Validate(json));
    }

    [Fact]
    public void DepsJson_IsRejectedWithAHint()
    {
        // What the app used to accept: its own NotesSyncApp.deps.json build file.
        const string json = """
            { "runtimeTarget": { "name": ".NETCoreApp,Version=v8.0" }, "targets": {} }
            """;

        var reason = GoogleCredentials.Validate(json);

        Assert.NotNull(reason);
        Assert.Contains("not a Google OAuth client secrets file", reason);
        Assert.Contains("deps.json", reason);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyInput_IsRejected(string? json)
    {
        Assert.NotNull(GoogleCredentials.Validate(json));
    }

    [Fact]
    public void InvalidJson_IsRejected()
    {
        Assert.Equal("The file is not valid JSON.", GoogleCredentials.Validate("not json at all"));
    }

    [Fact]
    public void InstalledWithoutClientId_IsRejected()
    {
        const string json = """{ "installed": { "client_secret": "s" } }""";

        var reason = GoogleCredentials.Validate(json);

        Assert.NotNull(reason);
        Assert.Contains("client_id", reason);
    }
}
