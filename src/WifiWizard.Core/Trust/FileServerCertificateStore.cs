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

    /// <summary>Пояснение к выбору, например «сохранённый сертификат старше встроенного и не используется».</summary>
    public string? Note { get; init; }

    /// <summary>
    /// Отпечатки, которые этот пользователь раньше закреплял через мастер (прежние импортированные файлы).
    /// Им не доверяют: профиль с таким отпечатком разрешено только заменить действующим.
    /// </summary>
    public IReadOnlyCollection<string> ReplaceablePins { get; init; } = [];
}

/// <summary>
/// Импортированный сертификат сервера в профиле пользователя. Действует более новый (по началу срока)
/// из встроенного и импортированного; оба проходят полную проверку. Импорт сертификата старше
/// действующего отклоняется, поэтому повторный импорт старого файла не возвращает старый отпечаток.
/// </summary>
public sealed class FileServerCertificateStore : IServerCertificateStore
{
    private const int MaxCertificateBytes = 64 * 1024;
    private const int MaxReplacedPins = 8;
    private readonly string _storagePath;
    private readonly Func<X509Certificate2> _loadRoot;
    private readonly Func<DateTime, CertificateCheck> _checkBuiltin;

    public FileServerCertificateStore(string storagePath)
        : this(storagePath, TrustAnchor.LoadUstuCa, TrustAnchor.CheckConfirmedServer) { }

    /// <summary>Для тестов: другой УЦ и другой встроенный сертификат.</summary>
    internal FileServerCertificateStore(string storagePath, Func<X509Certificate2> loadRoot, Func<DateTime, CertificateCheck> checkBuiltin)
    {
        _storagePath = Path.GetFullPath(storagePath);
        _loadRoot = loadRoot;
        _checkBuiltin = checkBuiltin;
    }
    private string ReplacedPath => Path.Combine(Path.GetDirectoryName(_storagePath)!,
        Path.GetFileNameWithoutExtension(_storagePath) + "-replaced.txt");

    public ServerCertificateSelection ReadCurrent(DateTime now)
    {
        var replaced = ReadReplacedPins();
        var builtin = _checkBuiltin(now);
        byte[] rawData;
        try { rawData = ReadCertificateFile(_storagePath); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(builtin, Imported: false) { ReplaceablePins = replaced };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new(null, Imported: true, Error: "Не удалось прочитать сохранённый сертификат. Импортируйте его заново. " + ex.Message);
        }

        ServerCertificateSelection imported;
        try
        {
            using var certificate = LoadSingleCertificate(rawData);
            imported = VerifyImported(certificate, now, saved: true);
        }
        catch (Exception ex) when (ex is CryptographicException or AsnContentException or FormatException)
        {
            return new(null, Imported: true, Error: "Сохранённый сертификат повреждён. Импортируйте его заново.");
        }

        // После обновления мастера встроенный сертификат может оказаться новее импортированного.
        if (imported.Certificate is { NotBefore: { } importedFrom } saved && builtin is { IsValid: true, NotBefore: { } builtinFrom }
            && importedFrom < builtinFrom)
            return new(builtin, Imported: false)
            {
                Note = $"Импортированный сертификат выпущен {importedFrom:yyyy-MM-dd}, раньше встроенного ({builtinFrom:yyyy-MM-dd}). "
                    + "Мастер использует встроенный.",
                ReplaceablePins = [.. replaced.Append(saved.Thumbprint).Distinct()],
            };
        return imported with { ReplaceablePins = replaced };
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

        // Защита от отката: новый файл не может быть старше действующего сертификата.
        var current = ReadCurrent(now);
        var floor = _checkBuiltin(now);
        var active = current.Error is null && current.Certificate is { } c ? c : floor;
        var candidate = selection.Certificate!;
        if (candidate.Thumbprint != active.Thumbprint && candidate.NotBefore < active.NotBefore)
            return new(candidate, Imported: false,
                Error: $"Выбранный сертификат выпущен {candidate.NotBefore:yyyy-MM-dd}, раньше действующего "
                    + $"({active.NotBefore:yyyy-MM-dd}, отпечаток {active.Thumbprint}). Мастер не возвращается к более старому сертификату.");

        var replaced = current.ReplaceablePins.ToList();
        if (current.Target is { } previous) replaced.Add(previous.ServerThumbprint);
        replaced = replaced.Where(p => p != candidate.Thumbprint).Distinct().TakeLast(MaxReplacedPins).ToList();

        try
        {
            SaveReplacedPins(replaced);
            SaveAtomically(_storagePath, der);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return selection with { Error = "Не удалось сохранить сертификат. " + ex.Message };
        }

        return selection with { Imported = true, ReplaceablePins = replaced };
    }

    private IReadOnlyCollection<string> ReadReplacedPins()
    {
        try
        {
            return File.ReadAllLines(ReplacedPath).Select(Thumbprint.TryNormalize).OfType<string>()
                .Distinct().TakeLast(MaxReplacedPins).ToList();
        }
        // Без списка мастер не заменяет профиль с незнакомым отпечатком: это безопасная сторона.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private void SaveReplacedPins(IReadOnlyCollection<string> pins) =>
        SaveAtomically(ReplacedPath, System.Text.Encoding.ASCII.GetBytes(string.Join("\r\n", pins) + "\r\n"));

    public IDisposable AcquireProfileUpdate()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_storagePath)!);
        return new FileStream(_storagePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private ServerCertificateSelection VerifyImported(X509Certificate2 certificate, DateTime now, bool saved)
    {
        using var root = _loadRoot();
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

    private static void SaveAtomically(string path, byte[] data)
    {
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".certificate-{Guid.NewGuid():N}.tmp");
        var temporaryCreated = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                temporaryCreated = true;
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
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
