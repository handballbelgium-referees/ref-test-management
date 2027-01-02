using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

[assembly: InternalsVisibleTo("RefTestManagement.UnitTests")]

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

/// <summary>
/// Renders verified memberships, RefTest fields and retained audit events. Oversized documents
/// split at membership, RefTest or event boundaries without truncating records.
/// </summary>
public sealed class PersonalDataExportPdfService(
    ITranslationService translationService,
    LanguageConfiguration languageConfiguration,
    ILogoService logoService,
    int maxPartBytes = 8 * 1024 * 1024,
    ISettingsReader? settingsReader = null) : IPersonalDataExportPdfService
{
    /// <summary>
    /// Brevo's transactional email request limit is 20 MiB. Keep an individual PDF part below
    /// half that size so the base64-encoded attachment and request envelope remain comfortably
    /// below the provider limit.
    /// </summary>
    public const int MaxPartBytes = 8 * 1024 * 1024;

    public async Task<IReadOnlyList<EmailAttachment>> GenerateAttachmentsAsync(
        PersonalDataExportDocumentData document)
    {
        var parts = await ComposePartsAsync(document);
        var attachments = new List<EmailAttachment>(parts.Count);
        for (var index = 0; index < parts.Count; index++)
        {
            var content = parts[index].GeneratePdf();
            if (content.Length > maxPartBytes)
                throw new PersonalDataExportSizeLimitException();

            var fileName = parts.Count == 1
                ? "PersonalDataExport.pdf"
                : $"PersonalDataExport_Part_{index + 1:D3}_of_{parts.Count:D3}.pdf";
            attachments.Add(new EmailAttachment(fileName, content));
        }

        return attachments;
    }

    internal async Task<IReadOnlyList<IDocument>> ComposePartsAsync(PersonalDataExportDocumentData document)
    {
        ArgumentNullException.ThrowIfNull(document);

        if (document.RefTests.Count == 0 && document.Memberships.Count == 0)
            throw new InvalidOperationException("No current records are available for export.");
        if (maxPartBytes <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxPartBytes));

        // Measure and render every part using the same ordered set, including split documents.
        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, CancellationToken.None);
        var logo = await logoService.GetLogoBytesAsync();
        var eventsByStream = document.AuditEvents
            .GroupBy(auditEvent => auditEvent.StreamId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<PersonalDataExportAuditEventData>)group
                .OrderBy(auditEvent => auditEvent.Version)
                .ThenBy(auditEvent => auditEvent.Timestamp)
                .ToList(), StringComparer.Ordinal);

        var sections = new List<PdfSection>(document.RefTests.Count + document.Memberships.Count);
        sections.AddRange(document.RefTests
            .OrderBy(refTest => refTest.CreatedAt)
            .ThenBy(refTest => refTest.Id)
            .Select(refTest => new ExamSection(
                refTest,
                eventsByStream.GetValueOrDefault(refTest.Id.ToString()) ?? [],
                IncludeStoredFields: true,
                IsContinuation: false)));
        sections.AddRange(document.Memberships.OrderBy(m => m.GroupNumber).Select(m => new MembershipSection(m)));

        var pendingSections = new Stack<List<PdfSection>>();
        var generatedSections = new List<List<PdfSection>>();
        pendingSections.Push(sections);

        while (pendingSections.TryPop(out var currentSections))
        {
            // The placeholder uses the longest practical part number so the final numbered
            // heading cannot grow beyond the size measured here.
            var candidate = ComposePart(
                document,
                currentSections,
                int.MaxValue,
                int.MaxValue,
                languages,
                logo).GeneratePdf();

            if (candidate.Length <= maxPartBytes)
            {
                generatedSections.Add(currentSections);
                continue;
            }

            if (!TrySplit(currentSections, out var firstHalf, out var secondHalf))
                throw new PersonalDataExportSizeLimitException();

            // Finish the earlier half before numbering later sections, even if it needs more splits.
            pendingSections.Push(secondHalf);
            pendingSections.Push(firstHalf);
        }

        return generatedSections.Select((part, index) =>
            ComposePart(document, part, index + 1, generatedSections.Count, languages, logo)).ToList();
    }

    internal static bool TrySplit(
        List<PdfSection> sections,
        out List<PdfSection> firstHalf,
        out List<PdfSection> secondHalf)
    {
        if (sections.Count > 1)
        {
            var midpoint = sections.Count / 2;
            firstHalf = sections[..midpoint];
            secondHalf = sections[midpoint..];
            return true;
        }

        if (sections is [ExamSection { AuditEvents.Count: > 1 } section])
        {
            var midpoint = section.AuditEvents.Count / 2;
            firstHalf =
            [
                section with { AuditEvents = section.AuditEvents.Take(midpoint).ToList() }
            ];
            secondHalf =
            [
                section with
                {
                    AuditEvents = section.AuditEvents.Skip(midpoint).ToList(),
                    IncludeStoredFields = false,
                    IsContinuation = true
                }
            ];
            return true;
        }

        firstHalf = [];
        secondHalf = [];
        return false;
    }

    private IDocument ComposePart(
        PersonalDataExportDocumentData document,
        IReadOnlyList<PdfSection> sections,
        int partNumber,
        int partCount,
        IReadOnlyList<string> languages,
        byte[]? logo)
    {
        return Document.Create(container =>
        {
            foreach (var language in languages)
            {
                var translations = translationService.GetPdfPersonalDataExportTranslations(language);
                var culture = GetCulture(language);
                var languageName = translationService.GetLanguageDisplayName(language);

                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(20);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(text => text.FontSize(9));

                    page.Header()
                        .Background(Colors.Red.Darken3)
                        .Border(2)
                        .BorderColor(Colors.Red.Darken4)
                        .Padding(15)
                        .Row(row =>
                        {
                            if (logo is not null)
                            {
                                row.ConstantItem(60).AlignMiddle().Height(50).Image(logo);
                                row.ConstantItem(15);
                            }

                            row.RelativeItem().Column(column =>
                            {
                                column.Item().Text(translations["title"])
                                    .FontSize(20)
                                    .FontColor(Colors.White)
                                    .Bold();
                                column.Item().Text($"{languageName} {translations["version"]}")
                                    .FontSize(10)
                                    .FontColor(Colors.White)
                                    .Light();
                            });
                        });

                    page.Content().PaddingVertical(12).Column(column =>
                    {
                        column.Item().PaddingBottom(8)
                            .Background(Colors.Grey.Lighten4)
                            .Border(1)
                            .BorderColor(Colors.Grey.Lighten2)
                            .Padding(10)
                            .Element(item => AddField(
                                item,
                                translations["recipientEmail"],
                                document.RecipientEmail));

                        if (partCount > 1)
                        {
                            var partText = string.Format(
                                culture,
                                translations["part"],
                                partNumber,
                                partCount);
                            column.Item().PaddingBottom(8)
                                .Background(Colors.Grey.Lighten4)
                                .Border(1)
                                .BorderColor(Colors.Grey.Lighten2)
                                .Padding(8)
                                .Text(partText)
                                .FontColor(Colors.Grey.Darken2)
                                .Italic();
                        }

                        foreach (var section in sections)
                        {
                            var item = column.Item().PaddingBottom(10);
                            if (section is MembershipSection membership)
                                ComposeMembership(item, membership.Contact, translations, culture);
                            else
                                ComposeRefTest(item, (ExamSection)section, translations, culture);
                        }
                    });

                    page.Footer()
                        .BorderTop(1)
                        .BorderColor(Colors.Grey.Lighten2)
                        .PaddingTop(10)
                        .Row(row =>
                        {
                            row.RelativeItem(2).AlignLeft().Text(translations["footer"])
                                .FontSize(8)
                                .FontColor(Colors.Grey.Darken1);
                            row.RelativeItem(2).AlignCenter().Text(text =>
                            {
                                text.DefaultTextStyle(style =>
                                    style.FontSize(8).FontColor(Colors.Grey.Darken1));
                                text.Span($"{translations["page"]} ");
                                text.CurrentPageNumber();
                                text.Span($" {translations["of"]} ");
                                text.TotalPages();
                                text.Span($" ({languageName})");
                            });
                            row.RelativeItem().AlignRight().Text(languageName)
                                .FontSize(8)
                                .FontColor(Colors.Grey.Darken1);
                        });
                });
            }
        });
    }

    private static void ComposeMembership(
        IContainer container,
        PersonalDataExportMembership membership,
        IReadOnlyDictionary<string, string> translations,
        CultureInfo culture)
    {
        container.Border(1).BorderColor(Colors.Grey.Lighten2).Padding(12).Column(column =>
        {
            column.Item().PaddingBottom(6).BorderBottom(1).BorderColor(Colors.Grey.Lighten2)
                .Text(string.Format(culture, translations["participantGroup"], membership.GroupNumber))
                .FontSize(12).FontColor(Colors.Red.Darken3).Bold();
            AddField(column, translations["firstName"], membership.FirstName);
            AddField(column, translations["lastName"], membership.LastName);
            AddField(column, translations["email"], membership.Email);
            AddField(column, translations["membershipConfirmed"],
                FormatDate(membership.ConfirmedAtUtc, culture, translations));
            AddField(column, translations["membershipExpiry"],
                FormatDate(membership.ExpiresAtUtc, culture, translations));
            AddField(column, translations["membershipStatus"],
                translations[membership.Expired ? "membershipExpired" : "membershipActive"]);
        });
    }

    private static void ComposeRefTest(
        IContainer container,
        ExamSection section,
        IReadOnlyDictionary<string, string> translations,
        CultureInfo culture)
    {
        container
            .Border(1)
            .BorderColor(Colors.Grey.Lighten2)
            .Padding(12)
            .Column(column =>
            {
                column.Item().PaddingBottom(6)
                    .BorderBottom(1)
                    .BorderColor(Colors.Grey.Lighten2)
                    .Text(text =>
                    {
                        text.Span(translations["refTest"])
                            .FontSize(12)
                            .FontColor(Colors.Red.Darken3)
                            .Bold();
                        if (section.IsContinuation)
                            text.Span($" — {translations["continued"]}")
                                .FontSize(9)
                                .FontColor(Colors.Grey.Darken1)
                                .Italic();
                    });

                if (section.IncludeStoredFields)
                    AddRefTestFields(column, section.RefTest, translations, culture);

                // Repeat this on continuations so a split audit section also explains its omissions.
                if (section.RefTest.PriorResultWithheld)
                    column.Item().PaddingVertical(6).Text(translations["historyWithheld"]).SemiBold();
                if (section.RefTest.NoticeHistoryWithheld)
                    column.Item().PaddingVertical(6).Text(translations["noticeHistoryWithheld"]).SemiBold();
                if (section.RefTest.CompletedAt.HasValue && section.RefTest.Published != PublicationContent.FullReview)
                    column.Item().PaddingVertical(6).Text(translations[section.RefTest.Published == PublicationContent.Score
                        ? "reviewWithheld" : "resultWithheld"]).SemiBold();

                if (section.AuditEvents.Count == 0)
                    return;

                column.Item().PaddingTop(8).PaddingBottom(4).Text(translations["events"])
                    .FontSize(11)
                    .FontColor(Colors.Grey.Darken3)
                    .Bold();
                foreach (var auditEvent in section.AuditEvents)
                    column.Item().PaddingBottom(6).Element(item =>
                        ComposeAuditEvent(item, auditEvent, translations, culture));
            });
    }

    private static void AddRefTestFields(
        ColumnDescriptor column,
        PersonalDataExportRefTestData refTest,
        IReadOnlyDictionary<string, string> translations,
        CultureInfo culture)
    {
        AddField(column, translations["firstName"], refTest.FirstName);
        AddField(column, translations["lastName"], refTest.LastName);
        AddField(column, translations["email"], refTest.Email);
        AddField(column, translations["numberOfQuestions"], refTest.NumberOfQuestions.ToString(culture));
        AddField(column, translations["maxTimeInMinutes"], refTest.MaxTimeInMinutes.ToString(culture));
        AddField(column, translations["createdAt"], FormatDate(refTest.CreatedAt, culture, translations));
        AddField(column, translations["startedAt"], FormatDate(refTest.StartedAt, culture, translations));
        AddField(column, translations["completedAt"], FormatDate(refTest.CompletedAt, culture, translations));
        AddField(column, translations["expiredAt"], FormatDate(refTest.ExpiredAt, culture, translations));
        if (refTest.Published is PublicationContent.Score or PublicationContent.FullReview)
            AddResultFields(column, refTest, translations, culture);
        AddField(column, translations["language"], refTest.Language ?? translations["notRecorded"]);
        AddField(column, translations["privacyNoticeVersion"],
            refTest.PrivacyNoticeVersion ?? translations["notRecorded"]);
        AddField(column, translations["privacyNoticeAcceptedAt"],
            FormatDate(refTest.PrivacyNoticeAcceptedAt, culture, translations));
        AddField(column, translations["opensAt"], refTest.Window.Format(refTest.Window.OpensAtUtc, culture.Name));
        AddField(column, translations["startBefore"], refTest.Window.Format(refTest.Window.StartBeforeUtc, culture.Name));
    }

    private static void AddResultFields(
        ColumnDescriptor column,
        PersonalDataExportRefTestData refTest,
        IReadOnlyDictionary<string, string> translations,
        CultureInfo culture)
    {
        AddField(column, translations["questionScore"],
            FormatNumber(refTest.QuestionScore, culture, translations));
        AddField(column, translations["answerScore"], FormatNumber(refTest.AnswerScore, culture, translations));
        AddField(column, translations["answerTotal"], FormatNumber(refTest.AnswerTotal, culture, translations));
        AddField(column, translations["percentage"],
            refTest.Percentage?.ToString("F2", culture) ?? translations["notRecorded"]);
        AddField(column, translations["scoringThreshold"], refTest.PassingPercentage is int threshold
            ? (threshold / 100d).ToString("P0", culture)
            : translations["notRecorded"]);
        AddField(column, translations["scoringOutcome"], refTest.Outcome switch
        {
            ScoringOutcome.Passed => translations["scoringPassed"],
            ScoringOutcome.Failed => translations["scoringFailed"],
            ScoringOutcome.PolicyUnknown => translations["scoringUnknown"],
            _ => translations["scoringUngraded"]
        });
    }

    private static void ComposeAuditEvent(
        IContainer container,
        PersonalDataExportAuditEventData auditEvent,
        IReadOnlyDictionary<string, string> translations,
        CultureInfo culture)
    {
        container
            .Background(Colors.Grey.Lighten5)
            .Border(1)
            .BorderColor(Colors.Grey.Lighten3)
            .Padding(8)
            .Column(column =>
            {
                AddField(column, translations["version"], auditEvent.Version.ToString(culture));
                AddField(column, translations["eventType"], LocalizeEventType(auditEvent.Type, translations));
                AddField(column, translations["timestamp"], auditEvent.Notice is { } proof
                    ? BrusselsTime.Format(proof.AcceptedAtUtc, culture, "dd/MM/yyyy HH:mm:ss.fffffff")
                    : FormatDate(auditEvent.Timestamp, culture, translations));
                AddField(column, translations["actor"], LocalizeActor(auditEvent, translations));
                if (!string.IsNullOrEmpty(auditEvent.ActorEmail))
                    AddField(column, translations["actorEmail"], auditEvent.ActorEmail);
                AddField(column, translations["archived"],
                    FormatBoolean(auditEvent.IsArchived, translations));
                AddField(column, translations["redactedAt"],
                    FormatDate(auditEvent.RedactedAt, culture, translations));
                if (auditEvent.Notice is { } notice)
                {
                    // The translated event type identifies confirmation versus later acknowledgement.
                    AddField(column, translations["privacyNoticeVersion"], notice.NoticeVersion);
                    AddField(column, translations["noticeLanguage"], notice.Language);
                    if (notice.StartedAtUtc is { } started)
                        AddField(column, translations["noticeStartedAt"],
                            BrusselsTime.Format(started, culture, "dd/MM/yyyy HH:mm:ss.fffffff"));
                    return;
                }
                column.Item().PaddingTop(4).PaddingBottom(2).Text(translations["details"])
                    .FontColor(Colors.Grey.Darken2)
                    .SemiBold();
                foreach (var (label, value) in FormatAuditDetails(auditEvent.Data, translations))
                {
                    if (label is null)
                        column.Item().PaddingLeft(8).PaddingVertical(2).Text(value);
                    else
                        column.Item().PaddingLeft(8).Element(item => AddField(item, label, value));
                }
            });
    }

    private static void AddField(IContainer container, string label, string value)
    {
        container.PaddingVertical(2).Row(row =>
        {
            row.ConstantItem(165).Text(label)
                .FontColor(Colors.Grey.Darken2)
                .SemiBold();
            row.RelativeItem().Text(value);
        });
    }

    private static void AddField(ColumnDescriptor column, string label, string value) =>
        column.Item().Element(container => AddField(container, label, value));

    private static string LocalizeEventType(
        string eventType,
        IReadOnlyDictionary<string, string> translations) =>
        translations.TryGetValue($"event.{eventType}", out var localizedEventType)
            ? localizedEventType
            : eventType;

    private static string LocalizeActor(
        PersonalDataExportAuditEventData auditEvent,
        IReadOnlyDictionary<string, string> translations) =>
        auditEvent.ActorKind switch
        {
            PersonalDataExportActorKind.Participant => string.IsNullOrEmpty(auditEvent.ActorName)
                ? translations["actorParticipant"] : auditEvent.ActorName,
            PersonalDataExportActorKind.VerifiedParticipant => translations["actorVerifiedParticipant"],
            PersonalDataExportActorKind.System => translations["actorSystem"],
            PersonalDataExportActorKind.Staff => translations["actorStaff"],
            PersonalDataExportActorKind.Redacted => AuditPiiRedactor.RedactedValue,
            _ => translations["actorOther"]
        };

    internal static string FormatDate(
        DateTime? value,
        CultureInfo culture,
        IReadOnlyDictionary<string, string> translations) =>
        value is { } date
            ? BrusselsTime.Format(date, culture, "g")
            : translations["notRecorded"];

    private static string FormatNumber(
        int? value,
        CultureInfo culture,
        IReadOnlyDictionary<string, string> translations) =>
        value?.ToString(culture) ?? translations["notRecorded"];

    private static string FormatBoolean(bool value, IReadOnlyDictionary<string, string> translations) =>
        translations[value ? "yes" : "no"];

    internal static IReadOnlyList<(string? Label, string Value)> FormatAuditDetails(
        string? data,
        IReadOnlyDictionary<string, string> translations)
    {
        if (string.IsNullOrEmpty(data))
            return [(null, translations["noDetails"])];

        try
        {
            using var parsed = JsonDocument.Parse(data);
            var root = parsed.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return [(null, translations["noDetails"])];

            var details = new List<(string? Label, string Value)>();
            foreach (var property in root.EnumerateObject())
                AddJsonDetails(details, null, property.Name, property.Value, translations);

            return details.Count > 0
                ? details
                : [(null, translations["noDetails"])];
        }
        catch (JsonException)
        {
            return [(null, translations["noDetails"])];
        }
    }

    // Only stored RefTest dates have UTC semantics. User text and original zone metadata
    // must survive the export even when a value happens to look like a timestamp.
    private static readonly HashSet<string> AuditDateFields = new(StringComparer.OrdinalIgnoreCase)
    {
        "createdAt", "startedAt", "completedAt", "expiredAt", "scheduledAt", "anonymizedAt",
        "privacyNoticeAcceptedAt", "invitationSentAt", "resultsSentAt", "opensAtUtc",
        "startBeforeUtc", "invitationAtUtc", "frozenAtUtc", "timestamp", "redactedAt"
    };

    private static void AddJsonDetails(
        List<(string? Label, string Value)> details,
        string? parentLabel,
        string key,
        JsonElement value,
        IReadOnlyDictionary<string, string> translations,
        bool dateChange = false)
    {
        var keyLabel = translations.TryGetValue($"detail.{key}", out var localizedKey)
            ? localizedKey
            : string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl)
                ? JsonSerializer.Serialize(key)
                : key;
        var label = parentLabel is null ? keyLabel : $"{parentLabel} — {keyLabel}";

        if (value.ValueKind == JsonValueKind.Object)
        {
            var count = 0;
            foreach (var property in value.EnumerateObject())
            {
                count++;
                var isDateChange = AuditDateFields.Contains(key)
                    && property.Name is "old" or "new" or "oldValue" or "newValue";
                AddJsonDetails(details, label, property.Name, property.Value, translations, isDateChange);
            }

            if (count == 0)
                details.Add((label, value.GetRawText()));
            return;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            details.Add((label, value.GetRawText()));
            return;
        }

        var text = value.GetString() ?? string.Empty;
        // Audit values retain ISO precision, including ticks and the offset of a repeated hour.
        if ((dateChange || AuditDateFields.Contains(key))
            && DateTimeOffset.TryParseExact(text, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK",
                CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var instant))
        {
            text = BrusselsTime.Format(instant, CultureInfo.InvariantCulture, "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF");
        }

        details.Add((label, FormatJsonString(text)));
    }

    private static string FormatJsonString(string value) =>
        string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)
            ? JsonSerializer.Serialize(value)
            : value;

    private static CultureInfo GetCulture(string locale) =>
        locale is "nl" or "fr" or "de" ? CultureInfo.GetCultureInfo(locale) : CultureInfo.GetCultureInfo("en");

    internal abstract record PdfSection;

    internal sealed record MembershipSection(PersonalDataExportMembership Contact) : PdfSection;

    internal sealed record ExamSection(
        PersonalDataExportRefTestData RefTest,
        IReadOnlyList<PersonalDataExportAuditEventData> AuditEvents,
        bool IncludeStoredFields,
        bool IsContinuation) : PdfSection;
}

/// <summary>A fixed, non-sensitive error raised when an export cannot fit provider limits.</summary>
public sealed class PersonalDataExportSizeLimitException()
    : Exception("The personal-data export exceeds the supported PDF attachment limits.");
