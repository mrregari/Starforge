using Starforge.Server.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class AuthenticationRateLimiterTests
{
    [Fact]
    public void AllowsTwentyAttemptsPerMinute_ThenRejectsFurtherAttempts()
    {
        var limiter = new AuthenticationRateLimiter();
        DateTimeOffset start = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        for (int attempt = 0; attempt < 20; attempt++)
            Assert.True(limiter.TryBeginAttempt("192.0.2.10", start));

        Assert.False(limiter.TryBeginAttempt("192.0.2.10", start.AddSeconds(1)));
    }

    [Fact]
    public void LocksAddressAfterFiveFailures_AndResetsAfterOneMinute()
    {
        var limiter = new AuthenticationRateLimiter();
        DateTimeOffset start = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        for (int attempt = 0; attempt < 5; attempt++)
        {
            Assert.True(limiter.TryBeginAttempt("192.0.2.20", start));
            limiter.RecordFailure("192.0.2.20", start);
        }

        Assert.False(limiter.TryBeginAttempt("192.0.2.20", start.AddSeconds(30)));
        Assert.True(limiter.TryBeginAttempt("192.0.2.20", start.AddMinutes(1)));
    }

    [Fact]
    public void KeepsLimitsIndependentBetweenRemoteAddresses()
    {
        var limiter = new AuthenticationRateLimiter();
        DateTimeOffset start = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);

        for (int attempt = 0; attempt < 20; attempt++)
            Assert.True(limiter.TryBeginAttempt("192.0.2.30", start));

        Assert.False(limiter.TryBeginAttempt("192.0.2.30", start));
        Assert.True(limiter.TryBeginAttempt("192.0.2.31", start));
    }
}
