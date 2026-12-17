using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using WifiWizard.Core.Profile;

namespace WifiWizard.Core.Trust;

/// <summary>Результат проверки серверного сертификата перед закреплением отпечатка.</summary>
public sealed record CertificateCheck(string Thumbprint, DateTime NotAfter, IReadOnlyList<string> Problems)
{
    /// <summary>Сертификат можно закрепить в профиле.</summary>
    public bool IsValid => Problems.Count == 0;

    /// <summary>Начало срока действия: по нему выбирается действующий сертификат из встроенного и импортированного.</summary>
    public DateTime? NotBefore { get; init; }
}

/// <summary>
/// Проверка серверного сертификата по локальному якорю (ТЗ п. 4.2): цепочка до УЦ УлГТУ,
/// срок действия, назначение «проверка подлинности сервера» и точное DNS-имя в SAN.
/// УЦ используется только внутри приложения: хранилища Windows не читаются и не меняются,
/// сертификаты из сети не загружаются.
/// </summary>
public static class CertificateValidator
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";

    public static CertificateCheck Validate(X509Certificate2 server, X509Certificate2 anchor, string dnsName, DateTime now)
    {
        var problems = new List<string>();
        var thumbprint = Thumbprint.Format(SHA1.HashData(server.RawData));

        if (now < server.NotBefore || now > server.NotAfter)
            problems.Add($"Срок действия сертификата: {server.NotBefore:yyyy-MM-dd} – {server.NotAfter:yyyy-MM-dd}, проверка на {now:yyyy-MM-dd}.");

        using (var chain = new X509Chain())
        {
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(anchor);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.VerificationTime = now;
            chain.ChainPolicy.VerificationTimeIgnored = false;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthOid));

            var built = chain.Build(server);
            var root = chain.ChainElements.Count > 0 ? chain.ChainElements[^1].Certificate : null;
            if (!built)
            {
                // Истёкший срок самого сервера уже сообщён выше. Истёкший УЦ сообщается здесь.
                var issuerExpired = chain.ChainElements.Skip(1)
                    .Any(e => e.ChainElementStatus.Any(st => st.Status == X509ChainStatusFlags.NotTimeValid));
                var statuses = chain.ChainStatus.Select(s => s.Status)
                    .Where(s => issuerExpired || s != X509ChainStatusFlags.NotTimeValid)
                    .Distinct().ToList();
                if (statuses.Count > 0 || problems.Count == 0)
                    problems.Add("Цепочка до УЦ УлГТУ не построена: " + string.Join(", ", statuses.DefaultIfEmpty(X509ChainStatusFlags.NotTimeValid)) + ".");
            }
            if (root is null || !root.RawData.AsSpan().SequenceEqual(anchor.RawData))
                problems.Add("Сертификат выдан не УЦ УлГТУ.");
        }

        var eku = server.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault();
        if (eku is not null && !eku.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == ServerAuthOid))
            problems.Add("Назначение сертификата не включает проверку подлинности сервера.");

        // Сверка SAN выполняется явно: точное совпадение DNS-записи, без шаблонов и CN.
        var san = server.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        var dns = san?.EnumerateDnsNames().ToList() ?? [];
        if (!dns.Any(d => string.Equals(d, dnsName, StringComparison.OrdinalIgnoreCase)))
            problems.Add($"В расширении SAN нет точного имени {dnsName} (есть: {(dns.Count == 0 ? "нет DNS-записей" : string.Join(", ", dns))}).");

        return new(thumbprint, server.NotAfter, problems) { NotBefore = server.NotBefore };
    }
}

/// <summary>Якорь доверия и подтверждённый серверный сертификат, поставляемые вместе с мастером.</summary>
public static class TrustAnchor
{
    /// <summary>Отпечаток, проверенный в кампусе 8 декабря 2026 г. (wifi-development-notes.md).</summary>
    public const string ConfirmedServerThumbprint = "73D0BD937B246218D097D693B2954EE1FDB1919A";

    /// <summary>
    /// Встроенные сертификаты прошлых версий мастера. Им не доверяют: профиль с таким отпечатком
    /// разрешено только заменить действующим. При смене встроенного сертификата добавьте сюда прежний отпечаток.
    /// </summary>
    public static readonly IReadOnlyList<string> RetiredServerThumbprints = [];

    public static X509Certificate2 LoadUstuCa() =>
        X509Certificate2.CreateFromPem(ReadText("ustu-wifi-ca.pem"));

    public static X509Certificate2 LoadConfirmedServer() =>
        X509CertificateLoader.LoadCertificate(ReadBytes("ustu-corp-server.cer"));

    /// <summary>
    /// Проверяет поставленный серверный сертификат по якорю и возвращает результат.
    /// Отпечаток годен для профиля, только если IsValid и он совпадает с подтверждённым.
    /// </summary>
    public static CertificateCheck CheckConfirmedServer(DateTime now)
    {
        using var ca = LoadUstuCa();
        using var server = LoadConfirmedServer();
        var check = CertificateValidator.Validate(server, ca, ProfileTarget.UstuServerName, now);
        if (check.Thumbprint != ConfirmedServerThumbprint)
            check = check with { Problems = [.. check.Problems, "Поставленный сертификат не совпадает с подтверждённым отпечатком."] };
        return check;
    }

    private static Stream Open(string name) =>
        typeof(TrustAnchor).Assembly.GetManifestResourceStream(name)
        ?? throw new InvalidOperationException($"Встроенный ресурс {name} не найден.");

    private static string ReadText(string name) { using var r = new StreamReader(Open(name)); return r.ReadToEnd(); }
    private static byte[] ReadBytes(string name) { using var s = Open(name); using var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }
}
