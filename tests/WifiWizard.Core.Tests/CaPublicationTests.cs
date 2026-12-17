using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using WifiWizard.Core.Trust;
using Xunit;

namespace WifiWizard.Core.Tests;

public class CaPublicationTests
{
    private sealed class FakeSource(Func<byte[]> fetch) : ICaPublicationSource
    {
        public Task<byte[]> FetchAsync(CancellationToken ct) => Task.FromResult(fetch());
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public Uri? Requested { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requested = request.RequestUri;
            return Task.FromResult(respond(request));
        }
    }

    private static X509Certificate2 Anchor() => TrustAnchor.LoadUstuCa();

    private static X509Certificate2 OtherCa()
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=Other CA", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
    }

    [Fact]
    public async Task Same_pem_on_site_matches()
    {
        using var a = Anchor();
        var r = await CaPublicationCheck.CheckAsync(new FakeSource(() => Encoding.ASCII.GetBytes(a.ExportCertificatePem())), a);
        Assert.Equal(CaPublicationStatus.Match, r.Status);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(a.RawData)), r.PublishedSha256);
    }

    [Fact]
    public async Task Same_certificate_as_der_matches()
    {
        using var a = Anchor();
        var r = await CaPublicationCheck.CheckAsync(new FakeSource(() => a.RawData), a);
        Assert.Equal(CaPublicationStatus.Match, r.Status);
    }

    [Fact]
    public async Task Different_ca_on_site_is_reported_and_not_adopted()
    {
        using var a = Anchor();
        using var other = OtherCa();
        var r = await CaPublicationCheck.CheckAsync(new FakeSource(() => Encoding.ASCII.GetBytes(other.ExportCertificatePem())), a);
        Assert.Equal(CaPublicationStatus.Mismatch, r.Status);
        Assert.Equal(CaPublicationCheck.MismatchWarning, r.Message);
        // Якорь не подменяется: встроенный сертификат прежний.
        using var again = Anchor();
        Assert.Equal(a.RawData, again.RawData);
    }

    [Fact]
    public async Task Network_error_falls_back_to_embedded_anchor()
    {
        using var a = Anchor();
        var r = await CaPublicationCheck.CheckAsync(new FakeSource(() => throw new HttpRequestException("нет сети")), a);
        Assert.Equal(CaPublicationStatus.Unavailable, r.Status);
        Assert.Contains("встроенному", r.Message);
    }

    [Fact]
    public async Task Timeout_falls_back_to_embedded_anchor()
    {
        using var a = Anchor();
        var r = await CaPublicationCheck.CheckAsync(new FakeSource(() => throw new TaskCanceledException()), a);
        Assert.Equal(CaPublicationStatus.Unavailable, r.Status);
    }

    [Theory]
    [InlineData("<html><body>Страница не найдена</body></html>")]
    [InlineData("-----BEGIN CERTIFICATE-----\nAAAA\n-----END CERTIFICATE-----\n")]
    [InlineData("")]
    public async Task Garbage_instead_of_pem_falls_back(string body)
    {
        using var a = Anchor();
        var r = await CaPublicationCheck.CheckAsync(new FakeSource(() => Encoding.UTF8.GetBytes(body)), a);
        Assert.Equal(CaPublicationStatus.Unavailable, r.Status);
        Assert.Contains("не сертификат", r.Message);
    }

    [Fact]
    public async Task Http_source_requests_fixed_address_and_returns_body()
    {
        using var a = Anchor();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(a.ExportCertificatePem()) });
        var r = await CaPublicationCheck.CheckAsync(new HttpCaPublicationSource(handler), a);
        Assert.Equal(CaPublicationStatus.Match, r.Status);
        Assert.Equal("https://ctc.ulstu.ru/main?cmd=file&object=36", handler.Requested!.AbsoluteUri);
    }

    [Fact]
    public async Task Http_error_status_falls_back()
    {
        using var a = Anchor();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
        var r = await CaPublicationCheck.CheckAsync(new HttpCaPublicationSource(handler), a);
        Assert.Equal(CaPublicationStatus.Unavailable, r.Status);
    }

    /// <summary>Заголовки пришли сразу, а тело не приходит, пока чтение не отменят.</summary>
    private sealed class StallingStream : Stream
    {
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            return 0;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static StubHandler Stalling() =>
        new(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new StallingStream()) });

    [Fact]
    public async Task Stalled_response_body_times_out_and_falls_back()
    {
        using var a = Anchor();
        var source = new HttpCaPublicationSource(Stalling(), TimeSpan.FromMilliseconds(200));
        var check = CaPublicationCheck.CheckAsync(source, a);
        var finished = await Task.WhenAny(check, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.Same(check, finished);
        Assert.Equal(CaPublicationStatus.Unavailable, (await check).Status);
    }

    [Fact]
    public async Task Cancellation_by_caller_is_not_reported_as_unavailable_site()
    {
        using var a = Anchor();
        using var cts = new CancellationTokenSource();
        var source = new HttpCaPublicationSource(Stalling(), TimeSpan.FromMinutes(5));
        var check = CaPublicationCheck.CheckAsync(source, a, cts.Token);
        cts.CancelAfter(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => check);
    }

    [Fact]
    public async Task Oversized_response_falls_back()
    {
        using var a = Anchor();
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[100_000]) });
        var r = await CaPublicationCheck.CheckAsync(new HttpCaPublicationSource(handler), a);
        Assert.Equal(CaPublicationStatus.Unavailable, r.Status);
    }
}
