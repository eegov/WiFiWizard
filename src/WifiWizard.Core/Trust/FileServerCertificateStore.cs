using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using WifiWizard.Core.Profile;

namespace WifiWizard.Core.Trust;

public interface IServerCertificateStore
{
    ServerCertificateSelection ReadCurrent(DateTime now);
    ServerCertificateSelection Import(string path, DateTime now);

    /// <summary>Сериализует импорт и запись профиля между экземплярами мастера.</summary>
    IDisposable AcquireProfileUpdate();
}

public sealed record ServerCertificateSelection(CertificateCheck? Certificate, bool Imported, string? Error = null)
{
    public ProfileTarget? Target => Error is null && Certificate is { IsValid: true } certificate
        ? ProfileTarget.UstuCorp(certificate.Thumbprint)
        : null;
}

public sealed class FileServerCertificateStore(string storagePath) : IServerCertificateStore
{
    private const int MaxCertificateBytes = 64 * 1024;
    private readonly string _storagePath = Path.GetFullPath(storagePath);

    public ServerCertificateSelection ReadCurrent(DateTime now)
    {
        byte[] rawData;
        try { rawData = ReadCertificateFile(_storagePath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(TrustAnchor.CheckConfirmedServer(now), Imported: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(null, Imported: true, Error: "Не удалось прочитать сохранённый сертификат. Импортируйте его заново. " + ex.Message);
        }

        try
        {
            using var certificate = LoadSingleCertificate(rawData);
            return VerifyImported(certificate, now, saved: true);
        }
        catch (Exception ex) when (ex is CryptographicException or AsnContentException or FormatException)
        {
            return new(null, Imported: true, Error: "Сохранённый сертификат повреждён. Импортируйте его заново.");
        }
    }

    public ServerCertificateSelection Import(string path, DateTime now)
    {
        byte[] rawData;
        try { rawData = ReadCertificateFile(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(null, Imported: false, Error: "Не удалось прочитать выбранный файл. " + ex.Message);
        }

        ServerCertificateSelection selection;
        byte[] der;
        try
        {
            using var certificate = LoadSingleCertificate(rawData);
            selection = VerifyImported(certificate, now, saved: false);
            if (selection.Target is null) return selection;
            der = certificate.RawData;
        }
        catch (Exception ex) when (ex is CryptographicException or AsnContentException or FormatException)
        {
            return new(null, Imported: false, Error: "Выберите файл с одним открытым сертификатом X.509 в формате DER или PEM.");
        }

        try { SaveAtomically(der); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return selection with { Error = "Не удалось сохранить сертификат. " + ex.Message };
        }

        return selection with { Imported = true };
    }

    public IDisposable AcquireProfileUpdate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_storagePath)!);
        return new FileStream(_storagePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private static ServerCertificateSelection VerifyImported(X509Certificate2 certificate, DateTime now, bool saved)
    {
        using var root = TrustAnchor.LoadUstuCa();
        var check = CertificateValidator.Validate(certificate, root, ProfileTarget.UstuServerName, now);
        var errors = new List<string>(check.Problems);
        if (certificate.HasPrivateKey || certificate.Extensions.OfType<X509BasicConstraintsExtension>().Any(ext => ext.CertificateAuthority)
            || certificate.Extensions.OfType<X509KeyUsageExtension>().Any(ext => ext.KeyUsages.HasFlag(X509KeyUsageFlags.KeyCertSign)))
            errors.Add("Нужен открытый сертификат сервера, выданный УЦ УлГТУ.");

        if (!certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>().Any())
            errors.Add("В сертификате отсутствует назначение Server Authentication.");

        if (errors.Count == 0) return new(check, Imported: saved);
        var message = saved ? "Сохранённый сертификат не прошёл проверку. Импортируйте актуальный сертификат."
            : "Выбранный сертификат не прошёл проверку.";
        return new(check with { Problems = errors }, Imported: saved, Error: message);
    }

    private static byte[] ReadCertificateFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (stream.Length is <= 0 or > MaxCertificateBytes)
            throw new InvalidDataException("Допустимый размер файла сертификата: от 1 байта до 64 КБ.");

        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    private static X509Certificate2 LoadSingleCertificate(byte[] rawData)
    {
        var der = rawData;
        // DER-сертификат начинается с ASN.1 SEQUENCE.
        if (der[0] != 0x30)
        {
            var text = Encoding.UTF8.GetString(rawData).TrimStart('\uFEFF').AsSpan().Trim();
            if (!PemEncoding.TryFind(text, out var fields) || fields.Location.GetOffsetAndLength(text.Length) != (0, text.Length)
                || !text[fields.Label].SequenceEqual("CERTIFICATE"))
                throw new CryptographicException("Ожидался один блок CERTIFICATE.");
            der = Convert.FromBase64String(text[fields.Base64Data].ToString());
        }

        var cert = X509CertificateLoader.LoadCertificate(der);
        if (cert.RawData.AsSpan().SequenceEqual(der)) return cert;
        cert.Dispose();
        throw new CryptographicException("Ожидался один сертификат в формате DER.");
    }

    private void SaveAtomically(byte[] der)
    {
        var directory = Path.GetDirectoryName(_storagePath)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".certificate-{Guid.NewGuid():N}.tmp");
        var temporaryCreated = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryCreated = true;
                stream.Write(der);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, _storagePath, overwrite: true);
            temporaryCreated = false;
        }
        finally
        {
            if (temporaryCreated)
            {
                try { File.Delete(temporary); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }
}
