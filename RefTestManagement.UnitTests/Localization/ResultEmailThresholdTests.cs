using System.Net;
using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Hosting.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ResultEmailThresholdTests
{
    [Theory]
    [InlineData(25, 70, false)]
    [InlineData(69, 70, false)]
    [InlineData(70, 70, true)]
    [InlineData(79, 70, true)]
    [InlineData(80, 70, true)]
    [InlineData(69, 80, false)]
    [InlineData(70, 80, false)]
    [InlineData(79, 80, false)]
    [InlineData(80, 80, true)]
    [InlineData(0, 0, true)]
    [InlineData(99, 100, false)]
    [InlineData(100, 100, true)]
    [InlineData(72.99, 73, false)]
    public async Task DeliveredSectionsUseTheDecisionThreshold(double percentage, int minimum, bool passes)
    {
        var languages = LanguageConfiguration.CreateDefault();
        var translations = new TranslationService();
        var mail = await Render(percentage, minimum, languages);
        var html = mail.GetProperty("htmlContent").GetString()!;
        var text = mail.GetProperty("textContent").GetString()!;
        Assert.DoesNotContain("{0}", html);
        Assert.DoesNotContain("%%", html);
        Assert.Equal(4, mail.GetProperty("attachment").GetArrayLength());
        foreach (var lang in languages.EnabledLanguages)
        {
            var labels = translations.GetEmailResultsTranslations(lang);
            var heading = $">{labels["displayName"]}</h2>";
            var section = html.Split(heading)[1].Split("<h2")[0];
            Assert.Contains($"{percentage:F2} %", section);
            Assert.Contains(passes ? $"✓ {labels["passed"]}" : $"✗ {labels["notPassed"]}", section);
            var expected = lang is "de" or "fr" ? $"{minimum} %" : $"{minimum}%";
            if (passes)
            {
                Assert.Contains(labels["passedText"], section);
                Assert.DoesNotContain(labels["failedMessage"], section);
            }
            else
            {
                Assert.Contains(expected, section);
                Assert.Contains(expected, text);
                if (minimum != 80) Assert.DoesNotContain("80%", section);
            }
        }
    }

    [Fact]
    public async Task DispatchUsesCurrentSettingsForTheEnabledSubset()
    {
        var languages = new LanguageConfiguration { DefaultPhraseLanguage = "nl", EnabledLanguages = ["nl"] };
        foreach (var scheduled in new[] { false, true })
        {
            var original = await Render(72, 70, languages, scheduled);
            var changed = await Render(72, 73, languages, scheduled);
            Assert.Contains("✓ GESLAAGD", original.GetProperty("htmlContent").GetString());
            var html = changed.GetProperty("htmlContent").GetString();
            Assert.Contains("73%", html);
            Assert.DoesNotContain("English</h2>", html);
            Assert.Equal(1, changed.GetProperty("attachment").GetArrayLength());
        }
    }

    [Fact]
    public async Task ResultMessageIncludesOnePdfPerLanguage()
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var languages = LanguageConfiguration.CreateDefault();
        var mail = await Render(25, 70, languages, realPdf: true);
        var attachments = mail.GetProperty("attachment").EnumerateArray().ToArray();
        Assert.Equal(languages.EnabledLanguages.Length, attachments.Length);
        foreach (var language in languages.EnabledLanguages)
        {
            var name = $"RefTest_Results_{language.ToUpperInvariant()}.pdf";
            var attachment = Assert.Single(attachments, a => a.GetProperty("name").GetString() == name);
            var bytes = attachment.GetProperty("content").GetBytesFromBase64();
            Assert.True(bytes.AsSpan().StartsWith("%PDF-"u8));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("70")]
    public async Task ResultMailReadsTheValidatedAppSettingsAndHonorsOverrides(string? configured)
    {
        const string key = "ScoreConfiguration:PassingPercentage";
        var builder = new ConfigurationBuilder().SetBasePath(AppContext.BaseDirectory).AddJsonFile("appsettings.json");
        if (configured != null)
            builder.AddInMemoryCollection(new Dictionary<string, string?> { [key] = configured });
        var settings = builder.Build();
        var services = new ServiceCollection();
        services.AddValidatedConfiguration<ScoreConfiguration>(settings, "ScoreConfiguration");
        using var provider = services.BuildServiceProvider();
        var score = provider.GetRequiredService<ScoreConfiguration>();
        var expected = settings.GetValue<int?>(key);
        Assert.NotNull(expected);
        Assert.Equal(expected, score.PassingPercentage);
        var mail = await Render(0, score, LanguageConfiguration.CreateDefault());
        var html = mail.GetProperty("htmlContent").GetString();
        if (expected == 0) Assert.Contains("✓ PASSED", html);
        else Assert.Contains($"A score of {expected}% or higher", html);
    }

    private static Task<JsonElement> Render(double score, int minimum, LanguageConfiguration languages,
        bool scheduled = false, bool realPdf = false) =>
        Render(score, new ScoreConfiguration { PassingPercentage = minimum }, languages, scheduled, realPdf);

    private static async Task<JsonElement> Render(double score, ScoreConfiguration configuration, LanguageConfiguration languages,
        bool scheduled = false, bool realPdf = false)
    {
        var transport = new Capture();
        using var http = new HttpClient(transport);
        var service = new EmailService(NullLogger<EmailService>.Instance,
            new EmailConfiguration { BrevoApiKey = "fixture", BrevoApiUrl = "https://mail.example.invalid" },
            languages, configuration, new RefTestExpirationConfiguration(),
            realPdf ? new RefTestResultsPdfService(new NoLogo(), new TranslationService()) :
                DispatchProxy.Create<IRefTestResultsPdfService, MailDispatchErasureTests.Preparation>(),
            new EmailTemplateService(new NoLogo()), new TranslationService(), http);
        Assert.True(await service.SendRefTestResultsAsync(Guid.NewGuid(), "Fixture", "test@example.invalid",
            1, 1, 2, 4, score, [], [], [], [], scheduled, _ => Task.FromResult(true), TestContext.Current.CancellationToken));
        return transport.Payload;
    }

    private sealed class Capture : HttpMessageHandler
    {
        internal JsonElement Payload { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Payload = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class NoLogo : ILogoService
    {
        public Task<byte[]?> GetLogoBytesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<byte[]?>(null);
        public Task<string> GetLogoAsBase64Async(CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Empty);
    }
}
