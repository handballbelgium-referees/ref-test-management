using System.Net;
using System.Net.Http.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class OutboundDiagnosticTests
{
    private const string Origin = "https://" + DiagnosticCapture.Domain + "/" + DiagnosticCapture.Marker;

    [Fact]
    public async Task RealClientsKeepReadResilienceButNeverLogUrlsOrReplayTheMailPost()
    {
        var ct = TestContext.Current.CancellationToken;
        using var capture = new DiagnosticCapture();
        var transport = new Transport();
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            OperationalLogging.Configure(logging, HostRole.Worker, capture.Stdout, capture.Stderr);
            logging.SetMinimumLevel(LogLevel.Trace);
        });
        const string app = "https://" + DiagnosticCapture.Domain;
        services.AddSingleton(EmailDestinationPolicy.Validate(app, app, "https://api.brevo.com/v3", app, null));
        services.AddSingleton(new EmailConfiguration
        {
            BaseUrl = app,
            LogoBaseUrl = app,
            BrevoApiKey = DiagnosticCapture.Marker,
            FromEmail = DiagnosticCapture.Mailbox,
            FromName = DiagnosticCapture.Marker
        });
        services.AddSingleton(LanguageConfiguration.CreateDefault());
        services.AddInfrastructureServices().AddIhfRulesQuestionsHttpClient(Origin + "/rules");
        // Exercise the deployment-language fallback without opening a settings database.
        services.RemoveAll<ISettingsReader>();
        // Outermost filter observes the final handler chain and replaces the wire for every client.
        services.Insert(0, ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter>(transport));
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var sp = scope.ServiceProvider;

        using var operation = DiagnosticReference.Begin();
        var logo = await sp.GetRequiredService<ILogoService>().GetLogoBytesAsync(ct);
        Assert.True(logo is [1, 2, 3]);
        Assert.Equal(2, transport.LogoCalls);
        var questions = sp.GetRequiredService<IIhfRulesQuestionsService>();
        var lookup = await Record.ExceptionAsync(() => questions.GetRandomQuestionIdsAsync(1, ct));
        Assert.True(lookup is InvalidOperationException { InnerException: null });
        Assert.False(DiagnosticCapture.ContainsMarker(lookup.Message));
        Assert.Equal(1, transport.RulesCalls);

        var mail = sp.GetRequiredService<IEmailService>();
        var checks = 0;
        var refusal = await Record.ExceptionAsync(() => mail.SendPersonalDataExportVerificationAsync(
            DiagnosticCapture.Mailbox, DiagnosticCapture.Marker, DateTime.UtcNow.AddHours(1),
            _ => { checks++; return Task.FromResult(true); }, ct));
        Assert.True(refusal is EmailException { ConfirmedRejection: true });
        Assert.False(DiagnosticCapture.ContainsMarker(refusal.Message));
        Assert.Equal(1, checks);
        Assert.Equal(1, transport.MailCalls);
        Assert.True(transport.HasMailHeader);
        Assert.False(transport.MisplacedCredential);
        Assert.Equal(2, transport.Inspected);
        Assert.True(transport.HasLanguageHeader);
        Assert.Equal(0, transport.UnknownCalls);
        Assert.False(transport.HasHttpLoggers);
        Assert.False(capture.Leaked);
        var output = capture.Output + capture.Error;
        Assert.True(output.Contains("code=QUESTIONS_UNAVAILABLE", StringComparison.Ordinal));
        Assert.True(output.Contains("code=MAIL_REJECTED", StringComparison.Ordinal));
        Assert.True(output.Contains("status=429", StringComparison.Ordinal));
        Assert.True(output.Contains("ref=" + DiagnosticReference.Current.Value, StringComparison.Ordinal));
    }

    private sealed class Transport : IHttpMessageHandlerBuilderFilter
    {
        public int LogoCalls;
        public int MailCalls;
        public int RulesCalls;
        public int UnknownCalls;
        public bool HasHttpLoggers;
        public bool HasMailHeader;
        public bool MisplacedCredential;
        public int Inspected;
        public bool HasLanguageHeader;

        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            HasHttpLoggers |= builder.AdditionalHandlers.Any(h =>
                h.GetType().Namespace == "Microsoft.Extensions.Http.Logging");
            if (builder.Name is nameof(IEmailService) or nameof(ILogoService))
            {
                var handler = Assert.IsType<SocketsHttpHandler>(builder.PrimaryHandler);
                Assert.False(handler.AllowAutoRedirect);
                Assert.False(handler.UseCookies);
                Assert.Null(handler.SslOptions.RemoteCertificateValidationCallback);
                Inspected++;
            }
            builder.PrimaryHandler.Dispose();
            builder.PrimaryHandler = new Wire(this);
        };

        private sealed class Wire(Transport calls) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                var path = request.RequestUri?.AbsolutePath;
                if (request.RequestUri?.AbsoluteUri != "https://api.brevo.com/v3/smtp/email")
                    calls.MisplacedCredential |= request.Headers.Contains("api-key");
                if (request.Method == HttpMethod.Get && path?.EndsWith("/RefTest-logo.png", StringComparison.Ordinal) == true)
                {
                    if (Interlocked.Increment(ref calls.LogoCalls) == 1)
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                        { Content = new ByteArrayContent([1, 2, 3]) });
                }
                if (request.Method == HttpMethod.Post && path?.EndsWith("/rules", StringComparison.Ordinal) == true)
                {
                    Interlocked.Increment(ref calls.RulesCalls);
                    calls.HasLanguageHeader = request.Headers.AcceptLanguage.Count > 0;
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { errors = new[] { new { message = DiagnosticCapture.Mailbox } } })
                    });
                }
                if (request.Method == HttpMethod.Post && path?.EndsWith("/smtp/email", StringComparison.Ordinal) == true)
                {
                    Interlocked.Increment(ref calls.MailCalls);
                    calls.HasMailHeader = request.Headers.TryGetValues("api-key", out var values)
                        && values.SequenceEqual([DiagnosticCapture.Marker])
                        && request.Headers.Accept.Any(value => value.MediaType == "application/json")
                        && request.Content?.Headers.ContentType?.MediaType == "application/json";
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                        { Content = new StringContent(DiagnosticCapture.Marker) });
                }
                Interlocked.Increment(ref calls.UnknownCalls);
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            }
        }
    }
}
