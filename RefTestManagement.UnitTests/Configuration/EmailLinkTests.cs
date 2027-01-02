using System.Net;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class EmailLinkTests
{
    internal static EmailDestinationPolicy Destinations(string origin = "https://app.example.invalid") =>
        EmailDestinationPolicy.Validate(origin, null, "https://api.brevo.com/v3", origin, null);

    private const string Recipient = "fixture@example.invalid";
    private static readonly RefTestWindow Window = new(DateTime.UnixEpoch, DateTime.UnixEpoch.AddDays(1), "UTC");

    [Theory]
    [InlineData("https://exam.example.invalid:443/", "https://exam.example.invalid")]
    [InlineData("https://exam.example.invalid:8443", "https://exam.example.invalid:8443")]
    public async Task OnlyTheApprovedOriginAndFixedRoutesAppearInRenderedLinks(string source, string expected)
    {
        const string fragment = "a%2Fb+ /#?&'=";
        const string escaped = "a%252Fb%2B%20%2F%23%3F%26%27%3D";
        var policy = Destinations(source);
        var links = new EmailLinks(policy);
        Assert.True(links.Invitation("x&lang=de#", fragment) ==
                    $"{expected}/ref-test?lang=x%26lang%3Dde%23#{escaped}");

        var capture = new Capture();
        using var client = new HttpClient(capture);
        // The raw configuration in this sender fixture deliberately predates the new approval.
        var sender = PersonalDataExportEmailTests.CreateService(client, NullLogger<EmailService>.Instance,
            destinations: policy);
        var ct = TestContext.Current.CancellationToken;
        static Task<bool> Eligible(CancellationToken _) => Task.FromResult(true);

        Assert.True(await sender.SendRefTestInvitationAsync(Guid.NewGuid(), "Fixture", Recipient, fragment,
            10, 30, Window, Eligible, ct));
        CheckParticipant("/ref-test", false);
        Assert.True(await sender.SendPersonalDataExportVerificationAsync(Recipient, fragment,
            DateTime.UtcNow.AddHours(1), Eligible, ct));
        CheckParticipant("/privacy/export-confirmation", true);
        Assert.True(await sender.SendPrivacyWithdrawalVerificationAsync(Recipient, fragment,
            DateTime.UtcNow.AddHours(1), Eligible, ct));
        CheckParticipant("/privacy/withdrawal-confirmation", true);

        Assert.True(await sender.SendApprovalNotificationAsync("Staff", Recipient, "Creator", "Test",
            [("Fixture", Recipient, Window)], "https://untrusted.invalid/?next='", Eligible, ct));
        Assert.False(capture.Message.GetRawText().Contains("untrusted.invalid", StringComparison.Ordinal));
        var review = $"{expected}/ref-tests?status=PENDING_APPROVAL";
        Assert.Equal(4, capture.Html.Split($"href='{review}'").Length - 1);
        Assert.Equal(4, capture.Html.Split("href=").Length - 1);

        foreach (var scoreOnly in new[] { true, false })
        {
            Assert.True(await PersonalDataExportEmailTests.SendResultEmailAsync(sender, scoreOnly: scoreOnly));
            Assert.False(capture.Html.Contains("href=", StringComparison.OrdinalIgnoreCase));
            Assert.False(capture.Message.GetRawText().Contains(expected, StringComparison.Ordinal));
        }
        Assert.Equal(6, capture.Count);

        void CheckParticipant(string path, bool fallback)
        {
            var html = capture.Html;
            Assert.Equal(4, html.Split("href=").Length - 1);
            foreach (var lang in new[] { "en", "nl", "fr", "de" })
            {
                var url = $"{expected}{path}?lang={lang}#{escaped}";
                Assert.True(html.Contains($"href='{url}'", StringComparison.Ordinal));
                if (fallback)
                {
                    Assert.True(html.Contains($">{url}</p>", StringComparison.Ordinal));
                    Assert.True(capture.Message.GetProperty("textContent").GetString()!.Contains(url, StringComparison.Ordinal));
                }
            }
        }
    }

    private sealed class Capture : HttpMessageHandler
    {
        public int Count { get; private set; }
        public JsonElement Message { get; private set; }
        public string Html => WebUtility.HtmlDecode(Message.GetProperty("htmlContent").GetString()!);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Count++;
            Message = await JsonSerializer.DeserializeAsync<JsonElement>(
                await request.Content!.ReadAsStreamAsync(ct), cancellationToken: ct);
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}
