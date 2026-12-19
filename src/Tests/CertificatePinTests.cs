using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GameShared.Networking;
using Xunit;

namespace Starforge.Tests;

public sealed class CertificatePinTests
{
    [Fact]
    public void ExactPin_AllowsSelfSignedCertificateWithChainError()
    {
        using X509Certificate2 certificate = CreateCertificate();
        string pin = CertificatePin.Compute(certificate);
        Assert.True(CertificatePin.Validate(
            certificate, pin, SslPolicyErrors.RemoteCertificateChainErrors));
    }

    [Fact]
    public void DifferentPin_IsRejected()
    {
        using X509Certificate2 certificate = CreateCertificate();
        using X509Certificate2 other = CreateCertificate();
        Assert.False(CertificatePin.Validate(
            certificate, CertificatePin.Compute(other), SslPolicyErrors.None));
    }

    [Fact]
    public void HostNameMismatch_IsRejectedEvenWhenPinMatches()
    {
        using X509Certificate2 certificate = CreateCertificate();
        Assert.False(CertificatePin.Validate(
            certificate, CertificatePin.Compute(certificate), SslPolicyErrors.RemoteCertificateNameMismatch));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-fingerprint")]
    [InlineData("0011")]
    public void InvalidPin_IsRejected(string pin)
    {
        using X509Certificate2 certificate = CreateCertificate();
        Assert.False(CertificatePin.Validate(certificate, pin, SslPolicyErrors.None));
    }

    private static X509Certificate2 CreateCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        request.CertificateExtensions.Add(names.Build());
        return request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddDays(1));
    }
}
