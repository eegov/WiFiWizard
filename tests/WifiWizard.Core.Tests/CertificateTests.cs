using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using WifiWizard.Core.Trust;
using Xunit;

namespace WifiWizard.Core.Tests;

public class CertificateTests
{
    private static readonly DateTime Now = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Local);

    [Fact]
    public void Confirmed_campus_certificate_passes_against_ustu_ca()
    {
        var c = TrustAnchor.CheckConfirmedServer(Now);
        Assert.True(c.IsValid, string.Join("\n", c.Problems));
        Assert.Equal("73D0BD937B246218D097D693B2954EE1FDB1919A", c.Thumbprint);
        Assert.Equal(2120, c.NotAfter.Year);
    }

    [Theory]
    [InlineData("evil.ulstu.ru")]
    [InlineData("ulstu.ru")]
    [InlineData("wifi.ulstu.ru.evil.example")]
    public void Other_dns_name_fails(string name)
    {
        using var ca = TrustAnchor.LoadUstuCa();
        using var server = TrustAnchor.LoadConfirmedServer();
        var c = CertificateValidator.Validate(server, ca, name, Now);
        Assert.Contains(c.Problems, p => p.Contains("SAN"));
    }

    [Theory]
    [InlineData(2022, 1, 1)]
    [InlineData(2121, 1, 1)]
    public void Outside_validity_period_fails(int y, int m, int d)
    {
        using var ca = TrustAnchor.LoadUstuCa();
        using var server = TrustAnchor.LoadConfirmedServer();
        var c = CertificateValidator.Validate(server, ca, "wifi.ulstu.ru", new DateTime(y, m, d));
        Assert.Contains(c.Problems, p => p.Contains("Срок действия"));
    }

    [Fact]
    public void Same_name_certificate_from_another_ca_fails()
    {
        // Поддельный УЦ выдаёт сертификат с тем же именем wifi.ulstu.ru (ТЗ п. 10.2).
        using var fakeCa = MakeCa("CN=USTU WIFI CA");
        using var fake = MakeServer(fakeCa, ["wifi.ulstu.ru"], serverAuth: true);
        using var ustuCa = TrustAnchor.LoadUstuCa();
        var c = CertificateValidator.Validate(fake, ustuCa, "wifi.ulstu.ru", Now);
        Assert.False(c.IsValid);
        Assert.Contains(c.Problems, p => p.Contains("не УЦ УлГТУ") || p.Contains("Цепочка"));
    }

    [Fact]
    public void Generated_chain_passes_with_its_own_anchor()
    {
        // Контроль самого валидатора: правильная цепочка с собственным якорем проходит.
        using var ca = MakeCa("CN=Test CA");
        using var server = MakeServer(ca, ["wifi.ulstu.ru"], serverAuth: true);
        var c = CertificateValidator.Validate(server, ca, "wifi.ulstu.ru", Now);
        Assert.True(c.IsValid, string.Join("\n", c.Problems));
    }

    [Fact]
    public void Client_auth_only_certificate_fails()
    {
        using var ca = MakeCa("CN=Test CA");
        using var server = MakeServer(ca, ["wifi.ulstu.ru"], serverAuth: false);
        var c = CertificateValidator.Validate(server, ca, "wifi.ulstu.ru", Now);
        Assert.Contains(c.Problems, p => p.Contains("Назначение"));
    }

    [Fact]
    public void Certificate_without_san_fails_even_if_cn_matches()
    {
        using var ca = MakeCa("CN=Test CA");
        using var server = MakeServer(ca, [], serverAuth: true, subject: "CN=wifi.ulstu.ru");
        var c = CertificateValidator.Validate(server, ca, "wifi.ulstu.ru", Now);
        Assert.Contains(c.Problems, p => p.Contains("SAN"));
    }

    [Fact]
    public void Wildcard_san_is_not_an_exact_match()
    {
        using var ca = MakeCa("CN=Test CA");
        using var server = MakeServer(ca, ["*.ulstu.ru"], serverAuth: true);
        var c = CertificateValidator.Validate(server, ca, "wifi.ulstu.ru", Now);
        Assert.Contains(c.Problems, p => p.Contains("SAN"));
    }

    private static X509Certificate2 MakeCa(string subject)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        return req.CreateSelfSigned(Now.AddYears(-1), Now.AddYears(10));
    }

    private static X509Certificate2 MakeServer(X509Certificate2 ca, string[] dns, bool serverAuth, string subject = "CN=USTU WIFI SERVER")
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            new OidCollection { new Oid(serverAuth ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") }, false));
        if (dns.Length > 0)
        {
            var san = new SubjectAlternativeNameBuilder();
            foreach (var d in dns) san.AddDnsName(d);
            req.CertificateExtensions.Add(san.Build());
        }
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));
        return req.Create(ca, Now.AddMonths(-1), Now.AddYears(1), RandomNumberGenerator.GetBytes(8));
    }
}
