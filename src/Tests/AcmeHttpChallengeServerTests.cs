using Starforge.Server.Security;
using Xunit;

namespace Starforge.Tests;

public sealed class AcmeHttpChallengeServerTests
{
    [Fact]
    public void WebRootChallenge_IsPublishedAndRemovedWithLease()
    {
        string root = Path.Combine(
            Path.GetTempPath(), "starforge-acme-challenge-tests", Guid.NewGuid().ToString("N"));
        string token = "AbCdEf0123456789_xyz";
        string challengePath = Path.Combine(root, ".well-known", "acme-challenge", token);
        try
        {
            using var server = new AcmeHttpChallengeServer("game.example.test", root);
            server.Start();

            using (server.Publish(token, "token.key-authorization"))
            {
                Assert.True(File.Exists(challengePath));
                Assert.Equal("token.key-authorization", File.ReadAllText(challengePath));
            }

            Assert.False(File.Exists(challengePath));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("short")]
    [InlineData("contains/slash0123456789")]
    public void InvalidChallengeToken_IsRejected(string token)
    {
        string root = Path.Combine(
            Path.GetTempPath(), "starforge-acme-challenge-tests", Guid.NewGuid().ToString("N"));
        try
        {
            using var server = new AcmeHttpChallengeServer("game.example.test", root);
            server.Start();
            Assert.Throws<ArgumentException>(() => server.Publish(token, "key-auth"));
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }
}
