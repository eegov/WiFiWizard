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

    /// <summary>Тестовый УЦ: у настоящего УЦ УлГТУ нет закрытого ключа, поэтому выбор по дате проверяется на своём.</summary>
    private sealed class TestPki : IDisposable
    {
        private readonly RSA _key = RSA.Create(2048);
        public X509Certificate2 Ca { get; }

        public TestPki(DateTime notBefore, DateTime notAfter)
        {
            var request = new CertificateRequest("CN=Test USTU WIFI CA", _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            Ca = request.CreateSelfSigned(notBefore, notAfter);
        }

        /// <summary>Тот же УЦ (тот же ключ и имя) с другим сроком действия.</summary>
        public X509Certificate2 Reissue(DateTime notBefore, DateTime notAfter)
        {
            var request = new CertificateRequest(Ca.SubjectName, _key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            using var withKey = request.CreateSelfSigned(notBefore, notAfter);
            return X509CertificateLoader.LoadCertificate(withKey.RawData);
        }

        public X509Certificate2 Server(DateTime notBefore, DateTime notAfter)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=" + ProfileTarget.UstuServerName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var san = new SubjectAlternativeNameBuilder();
            san.AddDnsName(ProfileTarget.UstuServerName);
            request.CertificateExtensions.Add(san.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            return request.Create(Ca, notBefore, notAfter, RandomNumberGenerator.GetBytes(8));
        }

        public X509Certificate2 PublicCa() => X509CertificateLoader.LoadCertificate(Ca.RawData);

        public void Dispose() { Ca.Dispose(); _key.Dispose(); }
    }

    private FileServerCertificateStore Store(TestPki pki, X509Certificate2 builtin) => new(StoredPath, pki.PublicCa, now =>
    {
        using var ca = pki.PublicCa();
        return CertificateValidator.Validate(builtin, ca, ProfileTarget.UstuServerName, now);
    });

    private static string Sha1Of(X509Certificate2 c) => Thumbprint.Format(SHA1.HashData(c.RawData));

    [Theory]
    [InlineData(-60, -30, false)] // импортированный старше встроенного: действует встроенный
    [InlineData(-10, -30, true)]  // импортированный новее: действует он
    [InlineData(-30, -30, true)]  // одинаковое начало срока: сохраняется выбор пользователя
    public void Newer_of_builtin_and_imported_certificate_is_active(int importedDays, int builtinDays, bool importedActive)
    {
        using var pki = new TestPki(Now.AddYears(-2), Now.AddYears(3));
        using var builtin = pki.Server(Now.AddDays(builtinDays), Now.AddYears(1));
        using var imported = pki.Server(Now.AddDays(importedDays), Now.AddYears(1));
        File.WriteAllBytes(StoredPath, imported.RawData);

        var current = Store(pki, builtin).ReadCurrent(Now);

        Assert.Equal(importedActive ? Sha1Of(imported) : Sha1Of(builtin), current.Target?.ServerThumbprint);
        Assert.Equal(importedActive, current.Imported);
        if (importedActive) Assert.Null(current.Note);
        else
        {
            Assert.Contains("Мастер использует встроенный", current.Note);
            // Старый импортированный отпечаток не получает доверия: его разрешено только заменить.
            Assert.Contains(Sha1Of(imported), current.ReplaceablePins);
        }
    }

    [Fact]
    public void Newer_imported_certificate_that_is_expired_blocks_instead_of_falling_back()
    {
        using var pki = new TestPki(Now.AddYears(-2), Now.AddYears(3));
        using var builtin = pki.Server(Now.AddDays(-60), Now.AddYears(1));
        using var imported = pki.Server(Now.AddDays(-10), Now.AddDays(-1));
        File.WriteAllBytes(StoredPath, imported.RawData);

        var current = Store(pki, builtin).ReadCurrent(Now);

        Assert.Null(current.Target);
        Assert.NotNull(current.Error);
    }

    [Fact]
    public void Import_of_an_older_certificate_is_rejected_and_keeps_the_active_one()
    {
        using var pki = new TestPki(Now.AddYears(-2), Now.AddYears(3));
        using var builtin = pki.Server(Now.AddDays(-30), Now.AddYears(1));
        using var active = pki.Server(Now.AddDays(-10), Now.AddYears(1));
        using var older = pki.Server(Now.AddDays(-20), Now.AddYears(1));
        File.WriteAllBytes(StoredPath, active.RawData);
        File.WriteAllBytes(SelectedPath, older.RawData);
        var store = Store(pki, builtin);

        using var update = store.AcquireProfileUpdate();
        var result = store.Import(SelectedPath, Now);

        Assert.Null(result.Target);
        Assert.Contains("не возвращается к более старому сертификату", result.Error);
        Assert.Equal(active.RawData, File.ReadAllBytes(StoredPath));
    }

    [Fact]
    public void Import_older_than_builtin_is_rejected_even_without_a_saved_file()
    {
        using var pki = new TestPki(Now.AddYears(-2), Now.AddYears(3));
        using var builtin = pki.Server(Now.AddDays(-30), Now.AddYears(1));
        using var older = pki.Server(Now.AddDays(-40), Now.AddYears(1));
        File.WriteAllBytes(SelectedPath, older.RawData);
        var store = Store(pki, builtin);

        using var update = store.AcquireProfileUpdate();
        Assert.Null(store.Import(SelectedPath, Now).Target);
        Assert.False(File.Exists(StoredPath));
    }

    [Fact]
    public void Newer_import_records_the_previous_pin_as_replaceable_only()
    {
        using var pki = new TestPki(Now.AddYears(-2), Now.AddYears(3));
        using var builtin = pki.Server(Now.AddDays(-30), Now.AddYears(1));
        using var first = pki.Server(Now.AddDays(-20), Now.AddYears(1));
        using var second = pki.Server(Now.AddDays(-10), Now.AddYears(1));
        var store = Store(pki, builtin);

        using (store.AcquireProfileUpdate())
        {
            File.WriteAllBytes(SelectedPath, first.RawData);
            Assert.True(store.Import(SelectedPath, Now).Imported);
            File.WriteAllBytes(SelectedPath, second.RawData);
            var result = store.Import(SelectedPath, Now);
            Assert.True(result.Imported, result.Error);
            Assert.Equal(Sha1Of(second), result.Target?.ServerThumbprint);
        }

        var restarted = Store(pki, builtin).ReadCurrent(Now);
        Assert.Equal(Sha1Of(second), restarted.Target?.ServerThumbprint);
        Assert.Equal(new[] { Sha1Of(builtin), Sha1Of(first) }.Order(), restarted.ReplaceablePins.Order());
        Assert.DoesNotContain(Sha1Of(second), restarted.ReplaceablePins);
        Assert.Equal(second.RawData, File.ReadAllBytes(StoredPath));
    }

    [Fact]
    public void Expired_ca_is_reported_even_when_the_server_certificate_is_current()
    {
        using var pki = new TestPki(Now.AddYears(-2), Now.AddYears(3));
        using var server = pki.Server(Now.AddDays(-30), Now.AddYears(1));
        using var expiredCa = pki.Reissue(Now.AddYears(-2), Now.AddDays(-1));

        var check = CertificateValidator.Validate(server, expiredCa, ProfileTarget.UstuServerName, Now);

        Assert.False(check.IsValid);
        Assert.Contains(check.Problems, p => p.Contains("NotTimeValid"));
        Assert.DoesNotContain(check.Problems, p => p.StartsWith("Срок действия сертификата"));
    }

    [Fact]
    public void Expired_server_certificate_has_no_second_chain_error()
    {
        using var pki = new TestPki(Now.AddYears(-2), Now.AddYears(3));
        using var server = pki.Server(Now.AddDays(-30), Now.AddDays(-1));
        using var ca = pki.PublicCa();

        var check = CertificateValidator.Validate(server, ca, ProfileTarget.UstuServerName, Now);

        Assert.Single(check.Problems);
        Assert.StartsWith("Срок действия сертификата", check.Problems[0]);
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
