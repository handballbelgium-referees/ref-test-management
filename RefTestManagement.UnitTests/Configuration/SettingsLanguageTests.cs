using System.Collections.Immutable;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsLanguageTests
{
    private const string Recipient = "fixture@example.invalid";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private static readonly RefTestWindow Window = new(DateTime.UnixEpoch, DateTime.UnixEpoch.AddDays(1), "UTC");

    [Fact]
    public async Task ResultMessagePinsLanguagesAndAChangedSubjectDoesNotRescheduleOrDuplicateTheSameJob()
    {
        var store = new Store { DisableStaffReports = true };
        var sink = new MailSink();
        using var client = new HttpClient(sink);
        var job = Guid.NewGuid();
        var translations = new TranslationService();
        var policy = new ScoringPolicy(SettingsBaseline.Default.Values.Scoring, ScoringOrigin.Deployment, DateTime.UnixEpoch, 1);
        async Task<JsonElement> SendAsync()
        {
            var service = Mail(client, new EffectiveSettingsReader(store), new Logo(store), job);
            Assert.True(await service.SendRefTestResultsAsync(Guid.NewGuid(), "Fixture", Recipient,
                8, 12, 10, 15, 80, [], [], [], [], scheduleEmail: true, Cancellation, ScoringOutcome.Passed, policy,
                static _ => Task.FromResult(true)));
            return sink.Messages[^1];
        }

        var first = await SendAsync();
        Assert.Equal(JsonValueKind.Null, first.GetProperty("scheduledAt").ValueKind);
        Assert.Contains(translations.GetPdfResultsTranslations("de")["resultsTitle"], first.GetProperty("subject").GetString());
        var body = first.GetProperty("htmlContent").GetString();
        Assert.Contains(translations.GetEmailResultsTranslations("de")["score"], body);
        Assert.Contains(translations.GetEmailResultsTranslations("fr")["score"], body);
        Assert.DoesNotContain(translations.GetEmailResultsTranslations("en")["score"], body);
        var attachments = first.GetProperty("attachment").EnumerateArray().ToArray();
        Assert.Equal(["RefTest_Results_DE.pdf", "RefTest_Results_FR.pdf"],
            attachments.Select(item => item.GetProperty("name").GetString()));
        Assert.Equal(["de", "fr"], attachments.Select(item => Encoding.UTF8.GetString(item.GetProperty("content").GetBytesFromBase64())));

        var retry = await SendAsync();
        Assert.Equal(2, store.Reads);
        Assert.Contains(translations.GetPdfResultsTranslations("fr")["resultsTitle"], retry.GetProperty("subject").GetString());
        Assert.Single(retry.GetProperty("attachment").EnumerateArray());
        Assert.Equal(first.GetProperty("headers").GetProperty("idempotencyKey").GetString(),
            retry.GetProperty("headers").GetProperty("idempotencyKey").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DocumentAndMailUseTheSameSnapshotEvenIfTheEnabledListChangesWhileFetchingTheLogo(bool personal)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var store = new Store { DisableStaffReports = personal };
        var reader = new EffectiveSettingsReader(store);
        var sink = new MailSink();
        using var client = new HttpClient(sink);
        var logo = new Logo(store);
        var mail = Mail(client, reader, logo, Guid.NewGuid());
        var translations = DispatchProxy.Create<ITranslationService, TranslationProbe>();
        var probe = (TranslationProbe)translations;
        var deployment = LanguageConfiguration.CreateDefault();
        if (personal)
        {
            var service = new PersonalDataExportPdfService(translations, deployment, logo, settingsReader: reader);
            var row = new PersonalDataExportRefTestData(Guid.NewGuid(), "Test", "Fixture", Recipient,
                1, 10, DateTime.UnixEpoch, null, null, null, null, null, null, null, "nl", null, null, Window);
            var files = await service.GenerateAttachmentsAsync(new(Recipient, [row], []));
            Assert.True(await mail.SendPersonalDataExportAsync(Recipient, files, static _ => Task.FromResult(true), Cancellation));
            Assert.Equal("nl", row.Language);
        }
        else
        {
            var service = new RefTestReportService(NullLogger<RefTestReportService>.Instance, mail, deployment,
                logo, translations, reader);
            await service.SendReportAsync([new("Fixture", "", "", null, null, null, 10, null, null, null,
                    ScoringOutcome.Ungraded, null, null, null)], [Recipient], DateTime.UnixEpoch, Cancellation,
                static _ => Task.FromResult(true));
        }

        var message = Assert.Single(sink.Messages);
        Assert.Equal(1, store.Reads);
        Assert.Equal(["de", "fr"], probe.PdfLanguages.Distinct());
        var filesSent = message.GetProperty("attachment");
        var pdf = filesSent[personal ? 0 : 1].GetProperty("content").GetBytesFromBase64();
        Assert.True(pdf.AsSpan().StartsWith("%PDF-"u8));
        var subject = message.GetProperty("subject").GetString();
        if (personal)
            Assert.Equal(translations.GetEmailPersonalDataExportDeliveryTranslations("de")["subject"], subject);
        else
        {
            Assert.Contains(translations.GetPdfReportTranslations("de")["Report"], subject);
            using var workbook = new XLWorkbook(new MemoryStream(filesSent[0].GetProperty("content").GetBytesFromBase64()));
            var sheet = workbook.Worksheet("Translations");
            Assert.Equal(translations.GetLanguageDisplayName("de"), sheet.Cell(2, 2).GetString());
            Assert.Equal(translations.GetLanguageDisplayName("fr"), sheet.Cell(2, 3).GetString());
            Assert.True(sheet.Cell(2, 4).IsEmpty());
        }
    }

    [Fact]
    public async Task StaffReportsWithoutAttachmentsStopBeforeLanguageOrProviderAccess()
    {
        var store = new Store();
        var sink = new MailSink();
        using var client = new HttpClient(sink);
        var mail = Mail(client, new EffectiveSettingsReader(store), new Logo(store), Guid.NewGuid());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            mail.SendReportEmailAsync(Recipient, null, null, DateTimeOffset.UnixEpoch, 0, Cancellation));
        Assert.Equal(0, store.Reads);
        Assert.Empty(sink.Messages);
    }

    [Theory]
    [InlineData(ReportFormats.Pdf, "pdfAttachmentText")]
    [InlineData(ReportFormats.Excel, "excelAttachmentText")]
    [InlineData(ReportFormats.Both, "attachmentText")]
    public async Task StaffReportMailDescribesOnlyRenderedAttachmentsInEveryLocale(ReportFormats formats, string key)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var store = new Store { Languages = ["en", "nl", "fr", "de"] };
        var locales = store.Languages;
        var reader = new EffectiveSettingsReader(store);
        var logo = new Logo(store);
        var sink = new MailSink();
        using var client = new HttpClient(sink);
        var translations = DispatchProxy.Create<ITranslationService, TranslationProbe>();
        var probe = (TranslationProbe)translations;
        var mail = Mail(client, reader, logo, Guid.NewGuid(), translations);
        var service = new RefTestReportService(NullLogger<RefTestReportService>.Instance, mail,
            LanguageConfiguration.CreateDefault(), logo, translations, reader);
        var instant = new DateTime(2026, 12, 31, 23, 30, 0, DateTimeKind.Utc);
        Assert.True(await service.SendReportAsync(
            [new("Fixture", "", "", null, null, null, 10, null, null, null, ScoringOutcome.Ungraded, null, null, null)],
            [Recipient], instant, Cancellation, static _ => Task.FromResult(true), formats));

        var pdf = formats.HasFlag(ReportFormats.Pdf);
        var excel = formats.HasFlag(ReportFormats.Excel);
        Assert.Equal(1, store.Reads);
        Assert.Equal(pdf, logo.Reads > 0);
        Assert.Equal(pdf, probe.PdfLanguages.Count > 0);
        Assert.Equal(excel, probe.WorkbookRendered);
        var message = Assert.Single(sink.Messages);
        foreach (var field in new[] { "htmlContent", "textContent" })
        {
            var body = message.GetProperty(field).GetString();
            Assert.NotNull(body);
            foreach (var language in locales)
                Assert.Contains(translations.GetEmailReportTranslations(language)[key], body, StringComparison.Ordinal);
            Assert.Equal(pdf, body.Contains("PDF", StringComparison.OrdinalIgnoreCase));
            Assert.Equal(excel, body.Contains(".xlsx", StringComparison.OrdinalIgnoreCase));
        }

        var files = message.GetProperty("attachment").EnumerateArray().ToArray();
        Assert.Equal(formats == ReportFormats.Both ? 2 : 1, files.Length);
        var types = new FileExtensionContentTypeProvider();
        if (excel)
        {
            var name = files[0].GetProperty("name").GetString();
            Assert.Equal("RefTest_Report_20270101_003000.xlsx", name);
            Assert.True(types.TryGetContentType(name!, out var mime));
            Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", mime);
            using var workbook = new XLWorkbook(new MemoryStream(files[0].GetProperty("content").GetBytesFromBase64()));
            Assert.NotNull(workbook.Worksheet("Translations"));
        }
        if (pdf)
        {
            var name = files[^1].GetProperty("name").GetString();
            Assert.Equal("RefTest_Report_20270101_003000.pdf", name);
            Assert.True(types.TryGetContentType(name!, out var mime));
            Assert.Equal("application/pdf", mime);
            Assert.True(files[^1].GetProperty("content").GetBytesFromBase64().AsSpan().StartsWith("%PDF-"u8));
        }
    }

    [Fact]
    public async Task AFailedLanguageReadStopsBeforeProviderHandoff()
    {
        var store = new Store { Unavailable = true };
        var sink = new MailSink();
        using var client = new HttpClient(sink);
        var mail = Mail(client, new EffectiveSettingsReader(store), new Logo(store), Guid.NewGuid());
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() => mail.SendRefTestScoreAsync(Guid.NewGuid(),
            "Fixture", Recipient, 8, 12, 10, 15, 80, Cancellation, ScoringOutcome.PolicyUnknown, null,
            static _ => Task.FromResult(true)));
        Assert.Equal("SETTINGS_UNAVAILABLE", error.Code);
        Assert.DoesNotContain("synthetic-provider-canary", error.ToString());
        Assert.Empty(sink.Messages);
    }

    private static EmailService Mail(HttpClient client, ISettingsReader reader, ILogoService logo, Guid job,
        ITranslationService? translations = null) =>
        new(NullLogger<EmailService>.Instance, new EmailConfiguration
            {
                BrevoApiKey = "synthetic-marker", BaseUrl = "https://app.example.invalid", ScheduledDelayMinutes = int.MaxValue
            },
            EmailLinkTests.Destinations(), LanguageConfiguration.CreateDefault(), new ResultsPdf(), new EmailTemplateService(logo),
            translations ?? new TranslationService(), client, new JobExecutionContext { CurrentJobId = job }, reader);

    private sealed class MailSink : HttpMessageHandler
    {
        internal List<JsonElement> Messages { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Messages.Add(JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync(cancellationToken)));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }

    private sealed class Store : ISettingsStore
    {
        internal int Reads { get; private set; }
        internal bool Unavailable { get; init; }
        internal bool DisableStaffReports { get; init; }
        internal ImmutableArray<string> Languages { get; set; } = ["de", "fr"];

        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            if (Unavailable)
                throw new InvalidOperationException("synthetic-provider-canary");
            var baseline = SettingsBaseline.Default with
            {
                Values = SettingsBaseline.Default.Values with
                {
                    EnabledLanguages = ["en", "de", "fr"],
                    Features = DisableStaffReports
                        ? FeatureSelection.Defaults.With(SettingId.FeatureRequestReports, false)
                            .With(SettingId.FeatureReportExcel, false).With(SettingId.FeatureReportPdf, false)
                        : FeatureSelection.Defaults
                },
                PhraseLanguage = "fr"
            };
            return Task.FromResult(SettingsResolver.Resolve(baseline, ++Reads,
                ImmutableDictionary<SettingId, SettingValue>.Empty.Add(SettingId.EnabledLanguages, new(Languages: Languages))));
        }

        public Task<SettingsSnapshot> CommitAsync(long expectedRevision, IReadOnlyList<SettingsChange> changes,
            CancellationToken ct) => throw new NotSupportedException();
    }

    // Both template and document renderers fetch a logo after selecting their languages.
    private sealed class Logo(Store store) : ILogoService
    {
        internal int Reads { get; private set; }

        public Task<byte[]?> GetLogoBytesAsync(CancellationToken cancellationToken = default)
        {
            Reads++;
            store.Languages = ["fr"];
            return Task.FromResult<byte[]?>(null);
        }

        public Task<string> GetLogoAsBase64Async(CancellationToken cancellationToken = default)
        {
            Reads++;
            store.Languages = ["fr"];
            return Task.FromResult(string.Empty);
        }
    }

    private sealed class ResultsPdf : IRefTestResultsPdfService
    {
        public Task<byte[]> GenerateRefTestResultsPdfAsync(string name, string language, int questionScore,
            int answerScore, int totalQuestions, int answerTotal, double percentage, List<string> selectedAnswerIds,
            List<string> wrongQuestionIds, List<string> wrongAnswerIds, List<Question> questionsWithCorrectAnswers,
            CancellationToken cancellationToken, ScoringOutcome outcome, ScoringPolicy? policy) =>
            Task.FromResult(Encoding.UTF8.GetBytes(language));
    }

    public class TranslationProbe : DispatchProxy
    {
        private readonly TranslationService _translations = new();
        internal List<string> PdfLanguages { get; } = [];
        internal bool WorkbookRendered { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name is nameof(ITranslationService.GetPdfReportTranslations)
                or nameof(ITranslationService.GetPdfPersonalDataExportTranslations))
                PdfLanguages.Add((string)args![0]!);
            if (targetMethod.Name == nameof(ITranslationService.GetReportColumnTranslations))
                WorkbookRendered = true;
            return targetMethod.Invoke(_translations, args);
        }
    }
}
