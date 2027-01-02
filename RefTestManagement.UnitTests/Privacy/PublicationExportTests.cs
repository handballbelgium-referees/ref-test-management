using System.Text;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuestPDF.Infrastructure;
using static Handball.Belgium.RefTestManagement.UnitTests.PersonalDataExportDeliveryTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PublicationExportTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private static readonly DateTime Start = new(2025, 2, 1, 8, 0, 0, DateTimeKind.Utc);
    private const string Email = "fixture@example.invalid";

    [Theory]
    [InlineData(PublicationContent.None)]
    [InlineData(PublicationContent.FullReview)]
    public async Task VerifiedExportKeepsOriginalAndLaterNoticeProofSeparate(PublicationContent content)
    {
        using var database = SqliteTestDatabase.Create();
        var requestId = await SeedAsync(database, content);
        Guid receipt;
        var later = Start.AddDays(1);
        await using (var db = database.CreateContext())
        {
            var attempt = await db.RefTests.SingleAsync(Cancellation);
            var first = Edition(Start, "v1");
            var next = Edition(later, "v2");
            var confirmation = RefTestNoticeEvidence.Record(attempt.Id, first.Id, "nl", NoticePurpose.Confirmation, 1, Start);
            confirmation.BindStart(Start);
            receipt = confirmation.Id;
            db.AddRange(first, next, confirmation,
                RefTestNoticeEvidence.Record(attempt.Id, next.Id, "de", NoticePurpose.Acknowledgement, 5, later),
                new AuditEvent
                {
                    StreamId = attempt.Id.ToString(), Version = 3, Type = "RefTestPrivacyNoticeAccepted",
                    Timestamp = Start, ActorName = "Participant", ActorEmail = "", IsArchived = true,
                    Data = """{"noticeVersion":"v1","language":"nl"}"""
                },
                new AuditEvent
                {
                    StreamId = attempt.Id.ToString(), Version = 4, Type = "RefTestPrivacyNoticeAcknowledged",
                    Timestamp = later, ActorName = "Participant", ActorEmail = "",
                    Data = """{"noticeVersion":"v2","language":"de","details":"held-marker"}"""
                });
            await db.SaveChangesAsync(Cancellation);
        }

        var pdf = new RecordingPdfService();
        var mail = new RecordingEmailService();
        await DeliverAsync(database, requestId, pdf, mail);
        Assert.Single(mail.Recipients);
        var document = Assert.IsType<PersonalDataExportDocumentData>(pdf.Document);
        var row = Assert.Single(document.RefTests);
        Assert.Equal("v1", row.PrivacyNoticeVersion);
        Assert.Equal("fr", row.Language);
        Assert.False(row.NoticeHistoryWithheld);
        Assert.Equal(content == PublicationContent.None, row.Percentage is null);
        var choices = document.AuditEvents.Where(e => e.Notice is not null).ToList();
        Assert.All(choices, e =>
        {
            Assert.Equal(PersonalDataExportActorKind.Participant, e.ActorKind);
            Assert.Empty(e.ActorEmail);
            Assert.Empty(e.ActorName);
            Assert.Null(e.Data);
        });
        Assert.Equal(new PersonalDataExportNotice("v1", "nl", NoticePurpose.Confirmation, Start, Start),
            Assert.Single(choices, e => e.IsArchived).Notice);
        Assert.Equal(new PersonalDataExportNotice("v2", "de", NoticePurpose.Acknowledgement, later, null),
            Assert.Single(choices, e => !e.IsArchived).Notice);
        var output = JsonSerializer.Serialize(document);
        Assert.DoesNotContain(receipt.ToString(), output);
        Assert.DoesNotContain("held-marker", output);
        Assert.DoesNotContain("Synthetic controller", output);
        await RenderAsync(document);
    }

    private static PrivacyNoticeEdition Edition(DateTime date, string version)
    {
        var source = PrivacyNoticeTestData.Create(DateOnly.FromDateTime(date), version);
        return PrivacyNoticeEdition.Publish(version, source.EffectiveDate, source.EffectiveAtUtc,
            source.Document, source.Digest, date);
    }

    [Fact]
    public async Task ChangedNoticeProofRequiresANewSnapshotBeforeHandoff()
    {
        using var database = SqliteTestDatabase.Create();
        var requestId = await SeedAsync(database, PublicationContent.FullReview);
        await using (var db = database.CreateContext())
        {
            var attempt = await db.RefTests.SingleAsync(Cancellation);
            var first = Edition(Start, "v1");
            var confirmation = RefTestNoticeEvidence.Record(attempt.Id, first.Id, "nl", NoticePurpose.Confirmation, 1, Start);
            confirmation.BindStart(Start);
            db.AddRange(first, confirmation, new AuditEvent
            {
                StreamId = attempt.Id.ToString(), Version = 3, Type = "RefTestPrivacyNoticeAccepted",
                Timestamp = Start, ActorName = "Participant", ActorEmail = "",
                Data = """{"noticeVersion":"v1","language":"nl"}"""
            });
            await db.SaveChangesAsync(Cancellation);
        }

        var pdf = new RecordingPdfService();
        var mail = new RecordingEmailService
        {
            PrepareEmailAsync = async ct =>
            {
                await using var update = database.CreateContext();
                update.Remove(await update.RefTestNoticeEvidence.SingleAsync(ct));
                await update.SaveChangesAsync(ct);
            }
        };
        await Assert.ThrowsAsync<PersonalDataExportDeliveryException>(() => DeliverAsync(database, requestId, pdf, mail));
        Assert.Empty(mail.Recipients);
        Assert.Contains(pdf.Document!.AuditEvents, e => e.Notice is not null);
    }

    [Theory]
    [InlineData(PublicationContent.None)]
    [InlineData(PublicationContent.Score)]
    [InlineData(PublicationContent.FullReview)]
    public async Task VerifiedExportRespectsPublicationAndKeepsStaffAudit(PublicationContent content)
    {
        using var database = SqliteTestDatabase.Create();
        var requestId = await SeedAsync(database, content);
        var pdf = new RecordingPdfService();
        var mail = new RecordingEmailService();
        await DeliverAsync(database, requestId, pdf, mail);
        await DeliverAsync(database, requestId, pdf, mail);
        Assert.Equal(Email, Assert.Single(mail.Recipients));

        var document = Assert.IsType<PersonalDataExportDocumentData>(pdf.Document);
        var row = Assert.Single(document.RefTests);
        Assert.Equal(content, row.Published);
        Assert.Equal(Email, row.Email);
        Assert.NotNull(row.CompletedAt);
        Assert.Equal(3, row.NumberOfQuestions);
        Assert.Equal(content != PublicationContent.FullReview, row.RequiresPrivacyFollowUp);
        if (content == PublicationContent.None)
        {
            Assert.Null(row.QuestionScore);
            Assert.Null(row.AnswerScore);
            Assert.Null(row.AnswerTotal);
            Assert.Null(row.Percentage);
            Assert.Null(row.PassingPercentage);
            Assert.Equal(ScoringOutcome.Ungraded, row.Outcome);
        }
        else
        {
            Assert.Equal(2, row.QuestionScore);
            Assert.Equal(3, row.AnswerScore);
            Assert.Equal(4, row.AnswerTotal);
            Assert.Equal(75, row.Percentage);
            Assert.Equal(83, row.PassingPercentage);
            Assert.Equal(ScoringOutcome.Failed, row.Outcome);
        }

        Assert.Contains(document.AuditEvents, e => e.Type == "RefTestCompleted" && e.IsArchived);
        var audit = JsonSerializer.Serialize(document.AuditEvents);
        foreach (var forbidden in new[] { "percentage", "passingPercentage", "passed", "answerScore",
                     "wrongAnswerIds", "correctAnswer", "selectedAnswerIds", "held-marker", "75.00%" })
            Assert.DoesNotContain(forbidden, audit, StringComparison.OrdinalIgnoreCase);
        await using var verify = database.CreateContext();
        var flag = await verify.AuditEvents.SingleOrDefaultAsync(e =>
            e.StreamId == requestId.ToString() && e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent,
            Cancellation);
        if (row.RequiresPrivacyFollowUp)
        {
            Assert.NotNull(flag);
            Assert.Equal("System", flag.ActorName);
            Assert.Empty(flag.ActorEmail);
            Assert.Equal("""{"followUpRequired":true}""", flag.Data);
        }
        else
            Assert.Null(flag);
        Assert.True(await verify.AuditEvents.AnyAsync(e => e.Type == "RefTestCompleted" &&
            e.Data!.Contains("held-marker"), Cancellation));
        Assert.False(await verify.Jobs.AnyAsync(Cancellation));
        await RenderAsync(document);
    }

    [Fact]
    public async Task PublicationChangeAfterRenderingRequiresANewSnapshotAndOneFollowUp()
    {
        using var database = SqliteTestDatabase.Create();
        var requestId = await SeedAsync(database, PublicationContent.None);
        var pdf = new RecordingPdfService();
        var mail = new RecordingEmailService
        {
            PrepareEmailAsync = async ct =>
            {
                await using var update = database.CreateContext();
                var attempt = await update.RefTests.SingleAsync(ct);
                attempt.ApplyPublication(attempt.PublicationState! with
                {
                    Score = new PublicationStamp(Start.AddHours(2), PublicationTrigger.Manual, null)
                });
                await update.SaveChangesAsync(ct);
            }
        };
        await Assert.ThrowsAsync<PersonalDataExportDeliveryException>(() => DeliverAsync(database, requestId, pdf, mail));
        Assert.Empty(mail.Recipients);
        Assert.Null(Assert.Single(pdf.Document!.RefTests).Percentage);

        mail.PrepareEmailAsync = null;
        await DeliverAsync(database, requestId, pdf, mail);
        Assert.Single(mail.Recipients);
        Assert.Equal(75, Assert.Single(pdf.Document!.RefTests).Percentage);
        await using var verify = database.CreateContext();
        Assert.Single(await verify.AuditEvents.Where(e =>
            e.StreamId == requestId.ToString() && e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent)
            .ToListAsync(Cancellation));
    }

    [Fact]
    public async Task CurrentSessionReviewRequiresClosureEvenWhenAStampExists()
    {
        using var database = SqliteTestDatabase.Create();
        var requestId = await SeedAsync(database, PublicationContent.FullReview, inSession: true);
        var pdf = new RecordingPdfService();
        await DeliverAsync(database, requestId, pdf, new RecordingEmailService());
        var row = Assert.Single(pdf.Document!.RefTests);
        Assert.True(row.RequiresPrivacyFollowUp);
        Assert.Null(row.Percentage);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OldCompletionCannotInheritANewerRelease(bool completeAgain, bool missingResetEvent)
    {
        using var database = SqliteTestDatabase.Create();
        var requestId = await SeedAsync(database, PublicationContent.None);
        await using (var reset = database.CreateContext(
                         new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions())))
        {
            var attempt = await reset.RefTests.SingleAsync(Cancellation);
            if (completeAgain)
            {
                attempt.HardReset(Start.AddMinutes(10));
                if (missingResetEvent)
                    attempt.ClearDomainEvents(); // Legacy history retained the grades but lost the reset.
                attempt.AcceptPrivacyNotice("v1", Start.AddMinutes(11));
                attempt.Start("v1", Start.AddMinutes(11));
                attempt.Complete(3, 4, 4, 100, [], [], [], now: Start.AddMinutes(13));
                var stamp = new PublicationStamp(Start.AddMinutes(15), PublicationTrigger.Manual, null);
                attempt.ApplyPublication(new PublicationState(attempt.CompletionId!.Value, stamp, stamp));
            }
            else
                attempt.SoftReset();
            await reset.SaveChangesAsync(Cancellation);
        }

        var pdf = new RecordingPdfService();
        await DeliverAsync(database, requestId, pdf, new RecordingEmailService());
        var document = Assert.IsType<PersonalDataExportDocumentData>(pdf.Document);
        var row = Assert.Single(document.RefTests);
        Assert.True(row.PriorResultWithheld);
        Assert.True(row.RequiresPrivacyFollowUp);
        Assert.Equal(completeAgain ? 100d : (double?)null, row.Percentage);
        var history = JsonSerializer.Serialize(document.AuditEvents);
        Assert.DoesNotContain("held-marker", history, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("percentage", history, StringComparison.OrdinalIgnoreCase);
        await using var verify = database.CreateContext();
        Assert.True(await verify.AuditEvents.AnyAsync(e => e.StreamId == requestId.ToString() &&
            e.Type == PersonalDataExportDeliveryEmailJobHandler.FollowUpEvent, Cancellation));
        if (completeAgain && !missingResetEvent)
            await RenderAsync(document);
    }

    private static async Task<Guid> SeedAsync(SqliteTestDatabase database, PublicationContent content, bool inSession = false)
    {
        await using var db = database.CreateContext();
        var request = CreateVerifiedRequest(Email);
        var title = RefTestTitle.Create("Publication");
        var scoring = new ScoringPolicy(new(83, 1, -1, 0, false, false), ScoringOrigin.Deployment, Start, 1);
        var publication = new PublicationPolicy(new(PublicationMode.Manual, PublicationMode.Manual),
            inSession, PublicationOrigin.Override, Start, 1);
        var schedule = new RefTestSchedule(InvitationMode.Disabled, null, Start, Start.AddHours(1), "UTC");
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", Email, 3, 30, ["q1", "q2", "q3"], false, false,
            now: Start, schedule: schedule, scoringPolicy: scoring);
        db.AddRange(request, title, attempt);
        if (inSession)
        {
            var id = Guid.NewGuid();
            var session = ExamSession.Create(id, "Sitting", title.Id, new ExamSessionSettings(
                3, 30, ExamQuestionSelection.SharedRandom, [], ["q1", "q2", "q3"], false, false, Start,
                schedule, scoringPolicy: scoring, publicationPolicy: publication), Start);
            var entry = session.AddEntry(id, Guid.NewGuid(), 1, Start);
            entry.LinkAttempt(attempt, Start);
            db.AddRange(session, entry, session.ConfirmSubmission(id, ExamSessionOperation.Create, [entry], Start));
            session.LockRoster(Start);
        }
        attempt.FreezePublication(publication);
        attempt.AcceptPrivacyNotice("v1", Start);
        attempt.Start("v1", Start);
        attempt.Complete(2, 3, 4, 75, ["selected"], ["q3"], ["wrong"], "fr", now: Start.AddMinutes(2));
        if (content != PublicationContent.None)
        {
            var stamp = new PublicationStamp(Start.AddMinutes(5), PublicationTrigger.Manual, inSession ? 1 : null);
            attempt.ApplyPublication(new PublicationState(attempt.CompletionId!.Value, stamp,
                content == PublicationContent.FullReview ? stamp : null));
        }
        // Old mail evidence alone does not determine the contents of a verified export.
        attempt.SendResults(Start.AddMinutes(6));
        db.AuditEvents.AddRange(
            new AuditEvent
            {
                StreamId = attempt.Id.ToString(), Version = 1, Type = "RefTestCompleted", IsArchived = true,
                ActorName = "held-marker", ActorEmail = Email,
                Data = """
                    {"percentage":75,"passed":false,"answerScore":3,"scoringPolicy":{"passingPercentage":83},
                     "wrongAnswerIds":["held-marker"],"selectedAnswerIds":["held-marker"],
                     "firstName":{"text":"held-marker"},"custom":[{"details":"75.00% held-marker"}]}
                    """
            },
            new AuditEvent
            {
                StreamId = attempt.Id.ToString(), Version = 2, Type = "Legacy held-marker",
                Data = """{"details":"75.00% held-marker","nested":{"correctAnswer":"held-marker"}}"""
            });
        await db.SaveChangesAsync(Cancellation);
        return request.Id;
    }

    private static async Task DeliverAsync(SqliteTestDatabase database, Guid id, RecordingPdfService pdf, RecordingEmailService mail)
    {
        await using var context = database.CreateContext(
            new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
        await CreateHandler(context, pdf, mail, new BackgroundJobConfiguration { MaxAttempts = 3 }, NullLoggerFactory.Instance)
            .HandleAsync(DeliveryJob(id), Cancellation);
    }

    private static async Task RenderAsync(PersonalDataExportDocumentData document)
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var translations = new TranslationService();
        foreach (var language in new[] { "en", "nl", "fr", "de" })
        {
            var labels = translations.GetPdfPersonalDataExportTranslations(language);
            Assert.NotEqual(labels["reviewWithheld"], labels["resultWithheld"]);
            Assert.NotEqual(labels["historyWithheld"], labels["resultWithheld"]);
            var renderer = new PersonalDataExportPdfService(translations,
                new LanguageConfiguration { DefaultPhraseLanguage = "en", EnabledLanguages = [language] }, new NullLogoService());
            var pdf = Assert.Single(await renderer.GenerateAttachmentsAsync(document)).Content;
            Assert.StartsWith("%PDF-", Encoding.ASCII.GetString(pdf, 0, 5));
        }
    }
}
