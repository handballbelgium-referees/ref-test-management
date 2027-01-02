using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class EmailTransportTests
{
    [Fact]
    public async Task ConfiguredClientsNeverFollowRedirectsOrTrustAnUnrecognizedCertificate()
    {
        var ct = TestContext.Current.CancellationToken;
        using var key = ECDsa.Create();
        var request = new CertificateRequest("CN=Fixture", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1),
            DateTimeOffset.UtcNow.AddHours(1));

        // Two separate loopback ports exercise the actual client chains, including same-origin
        // redirects. No provider, DNS, installed root, test certificate callback or real key.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrel(options =>
        {
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0);
            options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate));
        });
        await using var app = builder.Build();
        string[] origins = [];
        var first = 0;
        var second = 0;
        app.Run(context =>
        {
            if (context.Request.Path == "/first")
            {
                Interlocked.Increment(ref first);
                var index = context.Request.Query["cross"] == "1" ? 1 : 0;
                context.Response.StatusCode = int.Parse(context.Request.Query["status"].ToString(),
                    System.Globalization.CultureInfo.InvariantCulture);
                context.Response.Headers.Location = origins[index] + "/second";
                context.Response.Headers.SetCookie = "fixture=1";
            }
            else
                Interlocked.Increment(ref second);
            return Task.CompletedTask;
        });
        await app.StartAsync(ct);
        origins = app.Urls.Where(x => x.StartsWith("http://", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, origins.Length);
        var tls = app.Urls.Single(x => x.StartsWith("https://", StringComparison.Ordinal));
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructureServices();
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var sent = 0;
        foreach (var name in new[] { nameof(IEmailService), nameof(ILogoService) })
        {
            using var client = factory.CreateClient(name);
            Assert.Null(client.BaseAddress);
            Assert.False(client.DefaultRequestHeaders.Contains("api-key"));
            var mail = name == nameof(IEmailService);
            if (mail)
                Assert.Equal(TimeSpan.FromSeconds(30), client.Timeout);
            else
                // Allow the logo retry pipeline to finish before the test client times out.
                client.Timeout = TimeSpan.FromSeconds(35);
            foreach (var code in new[] { 301, 302, 303, 307, 308 })
            foreach (var cross in new[] { 0, 1 })
            {
                using var message = new HttpRequestMessage(mail ? HttpMethod.Post : HttpMethod.Get,
                    $"{origins[0]}/first?status={code}&cross={cross}");
                if (mail)
                    message.Headers.Add("api-key", DiagnosticCapture.Marker);
                using var response = await client.SendAsync(message, ct);
                Assert.Equal(code, (int)response.StatusCode);
                Assert.Equal(++sent, first);
                Assert.Equal(0, second);
            }
            var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync(tls + "/second", ct));
            Assert.Equal(HttpRequestError.SecureConnectionError, error.HttpRequestError);
            Assert.Equal(0, second);
        }
        await app.StopAsync(ct);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(304)]
    [InlineData(307)]
    [InlineData(308)]
    [InlineData(399)]
    public async Task RedirectAfterHandoffIsNeverAConfirmedRefusalOrPermissionToResend(int status)
    {
        var ct = TestContext.Current.CancellationToken;
        var wire = new Redirect(status);
        using var client = new HttpClient(wire);
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(b => b.AddProvider(capture));
        var sender = PersonalDataExportEmailTests.CreateService(client, factory.CreateLogger<EmailService>());
        Assert.False(await PersonalDataExportEmailTests.SendResultEmailAsync(sender, _ => Task.FromResult(false)));
        Assert.Equal(0, wire.Calls);
        static Task<bool> Eligible(CancellationToken _) => Task.FromResult(true);
        foreach (var kind in new[] { "score", "export", "withdrawal" })
        {
            var before = wire.Calls;
            var failure = await Assert.ThrowsAsync<EmailException>(() => kind switch
            {
                "score" => PersonalDataExportEmailTests.SendResultEmailAsync(sender, scoreOnly: true),
                "export" => sender.SendPersonalDataExportVerificationAsync(DiagnosticCapture.Mailbox,
                    DiagnosticCapture.Marker, DateTime.UtcNow.AddHours(1), Eligible, ct),
                _ => sender.SendPrivacyWithdrawalVerificationAsync(DiagnosticCapture.Mailbox,
                    DiagnosticCapture.Marker, DateTime.UtcNow.AddHours(1), Eligible, ct)
            });
            Assert.False(failure.ConfirmedRejection);
            // Only a Boolean reaches the assertion, even if a future exception carries private data.
            Assert.True(failure is
            {
                Message: "Email delivery failed.",
                InnerException: null,
                Data.Count: 0,
                StatusCode: null
            });
            Assert.Equal(before + 1, wire.Calls);
            Assert.True(wire.Pinned);
            Assert.False(client.DefaultRequestHeaders.Contains("api-key"));
        }
        Assert.False(capture.Leaked);
        Assert.Equal(["DISPATCH_UNCERTAIN", "MAIL_FAILED", "MAIL_FAILED"],
            capture.Entries.Select(x => x.Fields["Code"] as string));
    }

    private sealed class Redirect(int status) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public bool Pinned { get; private set; } = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Pinned &= request.Method == HttpMethod.Post &&
                request.RequestUri?.AbsoluteUri == "https://api.brevo.com/v3/smtp/email" &&
                request.Headers.Contains("api-key");
            return Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            {
                Headers = { Location = new Uri("http://other.example.invalid/" + DiagnosticCapture.Marker) },
                Content = new StringContent(DiagnosticCapture.Marker)
            });
        }
    }
}
