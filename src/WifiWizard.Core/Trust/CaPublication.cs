using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace WifiWizard.Core.Trust;

/// <summary>Источник опубликованного сертификата УЦ УлГТУ. Ошибку загрузки передаёт исключением.</summary>
public interface ICaPublicationSource
{
    Task<byte[]> FetchAsync(CancellationToken ct);
}

public enum CaPublicationStatus
{
    /// <summary>Сертификат на сайте совпадает со встроенным.</summary>
    Match,
    /// <summary>На сайте другой сертификат. Корень не подменяется, мастер работает по встроенному.</summary>
    Mismatch,
    /// <summary>Сайт недоступен или прислал не сертификат. Мастер работает по встроенному.</summary>
    Unavailable,
}

public sealed record CaPublicationResult(CaPublicationStatus Status, string Message, string? PublishedSha256 = null);

/// <summary>
/// Сверка встроенного УЦ с файлом на сайте УлГТУ (wifi-development-notes.md, «Обновление доверия», п. 4).
/// Сайт служит только сигналом: при любом исходе якорем остаётся встроенный сертификат.
/// </summary>
public static class CaPublicationCheck
{
    public const string MismatchWarning =
        "УЦ на сайте отличается от встроенного, сверьте с инструкцией УлГТУ или обновите мастер.";

    public static async Task<CaPublicationResult> CheckAsync(ICaPublicationSource source, X509Certificate2 anchor, CancellationToken ct = default)
    {
        byte[] data;
        try { data = await source.FetchAsync(ct).ConfigureAwait(false); }
        // Отмена вызывающим (закрыто окно, новая проверка) пробрасывается; таймаут и ошибки сети дают Unavailable.
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or TimeoutException
            || ex is OperationCanceledException && !ct.IsCancellationRequested)
        {
            return new(CaPublicationStatus.Unavailable, "Сайт УлГТУ недоступен, мастер работает по встроенному сертификату УЦ.");
        }

        X509Certificate2 published;
        try { published = Parse(data); }
        catch (CryptographicException)
        {
            return new(CaPublicationStatus.Unavailable, "Сайт УлГТУ прислал не сертификат, мастер работает по встроенному сертификату УЦ.");
        }

        using (published)
        {
            var sha = Convert.ToHexString(SHA256.HashData(published.RawData));
            return sha == Convert.ToHexString(SHA256.HashData(anchor.RawData))
                ? new(CaPublicationStatus.Match, "УЦ на сайте УлГТУ совпадает со встроенным.", sha)
                : new(CaPublicationStatus.Mismatch, MismatchWarning, sha);
        }
    }

    /// <summary>PEM (первый блок CERTIFICATE) или DER.</summary>
    internal static X509Certificate2 Parse(byte[] data)
    {
        var text = Encoding.ASCII.GetString(data);
        return text.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)
            ? X509Certificate2.CreateFromPem(text)
            : X509CertificateLoader.LoadCertificate(data);
    }
}

/// <summary>
/// Загрузка PEM с фиксированного адреса сайта УлГТУ. HTTPS проверяется штатно (имя и цепочка),
/// адрес не настраивается, размер ответа ограничен. Таймаут общий на запрос и чтение тела:
/// HttpClient.Timeout при ResponseHeadersRead покрывает только получение заголовков.
/// </summary>
public sealed class HttpCaPublicationSource(HttpMessageHandler? handler = null, TimeSpan? timeout = null) : ICaPublicationSource
{
    public static readonly Uri Address = new("https://ctc.ulstu.ru/main?cmd=file&object=36");
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private const int MaxBytes = 64 * 1024;
    private readonly TimeSpan _timeout = timeout ?? Timeout;

    public async Task<byte[]> FetchAsync(CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        try { return await FetchCoreAsync(deadline.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"Сайт УлГТУ не ответил за {_timeout.TotalSeconds:0} с.");
        }
    }

    private async Task<byte[]> FetchCoreAsync(CancellationToken ct)
    {
        using var http = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        http.Timeout = System.Threading.Timeout.InfiniteTimeSpan; // срок задаёт токен выше
        using var resp = await http.GetAsync(Address, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var buf = new MemoryStream();
        var chunk = new byte[8192];
        int n;
        while ((n = await stream.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buf.Length + n > MaxBytes) throw new InvalidDataException("Ответ сайта больше 64 КБ.");
            buf.Write(chunk, 0, n);
        }
        return buf.ToArray();
    }
}
