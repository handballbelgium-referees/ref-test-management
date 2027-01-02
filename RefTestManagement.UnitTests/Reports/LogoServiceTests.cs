using System.Net;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class LogoServiceTests
{
    [Fact]
    public async Task GetLogoBytesAsyncUsesConfiguredLogoBaseUrl()
    {
        var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var service = new LogoService(
            NullLogger<LogoService>.Instance,
            Policy("https://logo.invalid/"),
            httpClient);

        var bytes = await service.GetLogoBytesAsync(TestContext.Current.CancellationToken);

        Assert.Equal("https://logo.invalid/RefTest-logo.png", handler.RequestUri?.ToString());
        Assert.Same(bytes, await service.GetLogoBytesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.Calls);
        Assert.Equal(new byte[] { 1, 2, 3 }, bytes);
    }

    [Fact]
    public async Task GetLogoBytesAsyncFallsBackToBaseUrlWhenLogoBaseUrlIsMissing()
    {
        var handler = new RecordingHandler();
        using var httpClient = new HttpClient(handler);
        var service = new LogoService(
            NullLogger<LogoService>.Instance,
            Policy(),
            httpClient);

        await service.GetLogoBytesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(App + "/RefTest-logo.png", handler.RequestUri?.ToString());
    }

    [Fact]
    public async Task MissingLogoKeepsDocumentFallbackWithoutLoggingAddressOrProviderText()
    {
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var handler = new RecordingHandler(HttpStatusCode.NotFound);
        using var httpClient = new HttpClient(handler);
        var service = new LogoService(factory.CreateLogger<LogoService>(),
            Policy(),
            httpClient);

        Assert.Null(await service.GetLogoBytesAsync(TestContext.Current.CancellationToken));
        Assert.Empty(await service.GetLogoAsBase64Async(TestContext.Current.CancellationToken));
        Assert.Equal(2, handler.Calls);
        Assert.False(capture.Leaked);
        Assert.Equal(2, capture.Entries.Length);
        Assert.All(capture.Entries, entry =>
        {
            Assert.Equal(93807, entry.Id.Id);
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.Null(entry.Exception);
            Assert.Equal("LOGO_UNAVAILABLE", entry.Fields["Code"]);
            Assert.Equal("Logo", entry.Fields["Operation"]);
            Assert.Equal(404, entry.Fields["Status"]);
        });
    }

    [Fact]
    public async Task CallerCancellationIsNotLogoUnavailability()
    {
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(builder => builder.AddProvider(capture));
        using var httpClient = new HttpClient(new RecordingHandler());
        var service = new LogoService(factory.CreateLogger<LogoService>(),
            Policy(), httpClient);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.GetLogoBytesAsync(new CancellationToken(canceled: true)));
        Assert.Empty(capture.Entries);
    }

    private const string App = "https://" + DiagnosticCapture.Domain;

    private static EmailDestinationPolicy Policy(string? logo = null) =>
        EmailDestinationPolicy.Validate(App, logo, "https://api.brevo.com/v3", App, "https://logo.invalid");

    [Fact]
    public async Task RedirectDoesNotSupplyAnImage()
    {
        var handler = new RecordingHandler(HttpStatusCode.TemporaryRedirect);
        using var client = new HttpClient(handler);
        var service = new LogoService(NullLogger<LogoService>.Instance, Policy(), client);
        Assert.Null(await service.GetLogoBytesAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, handler.Calls);
        Assert.Throws<MailConfigurationException>(() => Policy("http://logo.invalid"));
    }

    private sealed class RecordingHandler(HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public Uri? RequestUri { get; private set; }
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            RequestUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(status)
            {
                ReasonPhrase = status == HttpStatusCode.OK ? "OK" : DiagnosticCapture.Marker,
                Content = new ByteArrayContent(new byte[] { 1, 2, 3 })
            });
        }
    }
}
