using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using WifiWizard.Core.Profile;
using WifiWizard.Core.Trust;

namespace WifiWizard.Core.Tests;

public sealed class ServerCertificateStoreTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 12, 9, 12, 0, 0, DateTimeKind.Local);
    private readonly string _directory = Directory.CreateTempSubdirectory("WifiWizard-certificate-").FullName;
    private string StoredPath => Path.Combine(_directory, "server.cer");
    private string SelectedPath => Path.Combine(_directory, "selected.cer");

    [Fact]
    public void Missing_external_certificate_uses_the_embedded_certificate()
    {
        var target = new FileServerCertificateStore(StoredPath).ReadCurrent(Now);

        Assert.False(target.Imported);
        Assert.Equal(TrustAnchor.ConfirmedServerThumbprint, target.Target?.ServerThumbprint);
        Assert.False(File.Exists(StoredPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Valid_certificate_is_stored_in_DER_and_revalidated_by_a_new_instance(bool pem)
    {
        using var sample = TrustAnchor.LoadConfirmedServer();
        if (pem) File.WriteAllText(SelectedPath, sample.ExportCertificatePem());
        else File.WriteAllBytes(SelectedPath, sample.RawData);
        var store = new FileServerCertificateStore(StoredPath);

        using (store.AcquireProfileUpdate())
        {
            var imported = store.Import(SelectedPath, Now);
            Assert.True(imported.Imported, imported.Error);
            Assert.Equal(TrustAnchor.ConfirmedServerThumbprint, imported.Target?.ServerThumbprint);
        }

        Assert.Equal(sample.RawData, File.ReadAllBytes(StoredPath));
        var restarted = new FileServerCertificateStore(StoredPath);
        var current = restarted.ReadCurrent(Now);
        Assert.True(current.Imported);
        Assert.Equal(TrustAnchor.ConfirmedServerThumbprint, current.Target?.ServerThumbprint);
        Assert.Null(restarted.ReadCurrent(current.Certificate!.NotAfter.AddDays(1)).Target);
    }

    [Fact]
    public void Foreign_certificate_with_the_expected_name_does_not_replace_the_saved_certificate()
    {
        using var trusted = TrustAnchor.LoadConfirmedServer();
        using var foreign = CreateForeignCertificate();
        File.WriteAllBytes(StoredPath, trusted.RawData);
        File.WriteAllBytes(SelectedPath, foreign.RawData);
        var store = new FileServerCertificateStore(StoredPath);

        using var update = store.AcquireProfileUpdate();
        var result = store.Import(SelectedPath, Now);

        Assert.Null(result.Target);
        Assert.False(result.Imported);
        Assert.Contains(result.Certificate!.Problems, problem => problem.Contains("УЦ УлГТУ"));
        Assert.Equal(trusted.RawData, File.ReadAllBytes(StoredPath));
    }

    [Theory]
    [InlineData("invalid bytes")]
    [InlineData("multiple PEM certificates")]
    [InlineData("PKCS12")]
    [InlineData("oversized")]
    public void Unsupported_file_does_not_replace_the_saved_certificate(string format)
    {
        using var trusted = TrustAnchor.LoadConfirmedServer();
        File.WriteAllBytes(StoredPath, trusted.RawData);
        switch (format)
        {
            case "invalid bytes": File.WriteAllText(SelectedPath, "broken"); break;
            case "multiple PEM certificates":
                File.WriteAllText(SelectedPath, trusted.ExportCertificatePem() + "\n" + trusted.ExportCertificatePem()); break;
            case "PKCS12": File.WriteAllBytes(SelectedPath, trusted.Export(X509ContentType.Pkcs12, "test")); break;
            default: File.WriteAllBytes(SelectedPath, new byte[64 * 1024 + 1]); break;
        }
        var store = new FileServerCertificateStore(StoredPath);

        using var update = store.AcquireProfileUpdate();
        Assert.Null(store.Import(SelectedPath, Now).Target);

        Assert.Equal(trusted.RawData, File.ReadAllBytes(StoredPath));
    }

    [Fact]
    public void Invalid_saved_certificate_blocks_instead_of_falling_back()
    {
        File.WriteAllText(StoredPath, "broken");

        var current = new FileServerCertificateStore(StoredPath).ReadCurrent(Now);

        Assert.True(current.Imported);
        Assert.Null(current.Target);
        Assert.NotNull(current.Error);
    }

    [Fact]
    public void Update_lock_excludes_a_second_instance_until_released()
    {
        var first = new FileServerCertificateStore(StoredPath);
        var second = new FileServerCertificateStore(StoredPath);
        using (first.AcquireProfileUpdate())
            Assert.ThrowsAny<IOException>(() => second.AcquireProfileUpdate());
        using var afterRelease = second.AcquireProfileUpdate();
    }

    private static X509Certificate2 CreateForeignCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Foreign server", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(ProfileTarget.UstuServerName);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        return request.CreateSelfSigned(Now.AddDays(-1), Now.AddYears(1));
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_directory)) File.Delete(file);
        Directory.Delete(_directory);
    }
}
