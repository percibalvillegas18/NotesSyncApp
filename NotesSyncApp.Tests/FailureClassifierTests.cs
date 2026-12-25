using System.Net.Sockets;
using NotesSyncApp;

namespace NotesSyncApp.Tests;

public class FailureClassifierTests
{
    [Fact]
    public void Unauthorized_IsAuth()
    {
        Assert.Equal(SyncFailureKind.Auth, SyncFailureClassifier.Classify(401, "Unauthorized"));
    }

    [Theory]
    [InlineData("userRateLimitExceeded: User rate limit exceeded")]
    [InlineData("quotaExceeded: The request exceeds the daily quota")]
    [InlineData("dailyLimitExceeded")]
    public void ForbiddenRateLimit_IsQuota(string message)
    {
        Assert.Equal(SyncFailureKind.Quota, SyncFailureClassifier.Classify(403, message));
    }

    [Fact]
    public void ForbiddenOther_IsAuth()
    {
        Assert.Equal(SyncFailureKind.Auth, SyncFailureClassifier.Classify(403, "insufficientPermissions for this file"));
    }

    [Fact]
    public void TooManyRequests_IsQuota()
    {
        Assert.Equal(SyncFailureKind.Quota, SyncFailureClassifier.Classify(429, "Too Many Requests"));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    public void ServerError_IsOffline(int status)
    {
        Assert.Equal(SyncFailureKind.Offline, SyncFailureClassifier.Classify(status, "server error"));
    }

    [Fact]
    public void NetworkExceptions_AreOffline()
    {
        Assert.Equal(SyncFailureKind.Offline, SyncFailureClassifier.Classify(null, "", new HttpRequestException("no route")));
        Assert.Equal(SyncFailureKind.Offline, SyncFailureClassifier.Classify(null, "", new SocketException(11001)));
        Assert.Equal(SyncFailureKind.Offline, SyncFailureClassifier.Classify(null, "", new TaskCanceledException("timed out")));
        // Wrapped deeper in the chain.
        Assert.Equal(SyncFailureKind.Offline, SyncFailureClassifier.Classify(null, "", new IOException("outer", new HttpRequestException("inner"))));
    }

    [Fact]
    public void UnknownError_IsUnknown()
    {
        Assert.Equal(SyncFailureKind.Unknown, SyncFailureClassifier.Classify(null, "", new InvalidOperationException("boom")));
        Assert.Equal(SyncFailureKind.Unknown, SyncFailureClassifier.Classify(400, "bad request"));
    }
}
