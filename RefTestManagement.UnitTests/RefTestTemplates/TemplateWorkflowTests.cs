using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.TemplateRequests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplateWorkflowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task AConfirmedSittingKeepsItsDrawPolicyAndRetryAfterReplacementRetirementAndShutdown()
    {
        await using var exams = await ExamSessionMutationHost.StartAsync();
        await using var library = await TemplateApiHost.StartAsync(Ct, exams);
        library.Enable();
        exams.Values = library.Values;
        var saved = await SaveAsync(library);
        var id = saved.GetProperty("id").GetGuid();
        var preview = await PreviewAsync(library, id);
        var defaults = preview.GetProperty("defaults");
        Assert.Empty(preview.GetProperty("problems").EnumerateArray());
        Assert.Equal("1", preview.GetProperty("version").GetString());
        Assert.Equal(0, exams.Draws);

        // Only the reviewed choices cross into the normal session mutation. The creator
        // supplies a new title, rows, request ID and a deliberate duration edit.
        var create = new
        {
            requestId = Guid.NewGuid(), name = "New sitting", title = new { name = "New title" },
            rows = new[] { ExamSessionMutationHost.Row(), ExamSessionMutationHost.Row() },
            selection = preview.GetProperty("selection"),
            numberOfQuestions = preview.GetProperty("numberOfQuestions"),
            specificQuestionNumbers = preview.GetProperty("specificQuestionNumbers"),
            maxTimeInMinutes = preview.GetProperty("maxTimeInMinutes").GetInt32() + 5,
            sendAutomatedInvitations = true, sendAutomatedResults = preview.GetProperty("sendAutomatedResults"),
            schedule = new { mode = preview.GetProperty("invitationMode"), timeZoneId = "Europe/Brussels" },
            expectedCreationMarker = defaults.GetProperty("marker"),
            expectedScoringDefaults = defaults.GetProperty("scoring"), scoringOverride = preview.GetProperty("scoringOverride"),
            expectedPublicationDefaults = defaults.GetProperty("publication"),
            publicationOverride = preview.GetProperty("publicationOverride")
        };
        exams.FailInvitation = 2;
        var receipt = await SubmitAsync(exams, "createExamSession", create);
        var sessionId = receipt.GetProperty("sessionId").GetGuid();
        Assert.Equal(1, receipt.GetProperty("accepted").GetInt32());
        Assert.Equal(1, receipt.GetProperty("failed").GetInt32());
        var failed = receipt.GetProperty("rows")[1];
        Assert.Equal("INVITATION", failed.GetProperty("failure").GetString());
        var entryId = failed.GetProperty("entryId").GetGuid();
        Assert.Equal(1, exams.Draws);

        await using var db = exams.Fixture.CreateDbContext();
        var first = await db.RefTests.AsNoTracking().SingleAsync(Ct);
        var before = await SnapshotAsync(db);
        var replacement = await SaveAsync(library, id, threshold: 94);
        Assert.Equal("2", replacement.GetProperty("version").GetString());
        await PreviewAsync(library, id, expectedError: "TEMPLATE_CONFLICT");
        library.Revoked.Add(Permissions.Templates.View);
        // Revocation before the request is rejected by the live field policy, before the resolver runs.
        await PreviewAsync(library, id, "2", "AUTH_NOT_AUTHORIZED");
        library.Revoked.Clear();
        await RetireAsync(library, id, "2");
        await PreviewAsync(library, id, "2", "TEMPLATE_NOT_FOUND");
        exams.Values = library.Values = library.Values with
        {
            Features = library.Values.Features.With(SettingId.FeatureTemplates, false),
            Scoring = library.Values.Scoring with { PassingPercentage = 62 }
        };
        await PreviewAsync(library, id, "2", "FEATURE_DISABLED");
        var after = await SnapshotAsync(db);
        Assert.True(before.SequenceEqual(after));
        Assert.Equal(3, await db.AuditEvents.CountAsync(a => a.StreamId == id.ToString(), Ct));

        // An unavailable question service cannot invalidate an already resolved fixed draw.
        exams.FailDraw = true;
        var replay = await SubmitAsync(exams, "createExamSession", create);
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(receipt.GetProperty("rows").GetRawText(), replay.GetProperty("rows").GetRawText());
        var added = await SubmitAsync(exams, "addExamSessionEntries", new
        {
            sessionId, requestId = Guid.NewGuid(), expectedVersion = receipt.GetProperty("version").GetInt64(),
            rows = new[] { ExamSessionMutationHost.Row() }
        });
        Assert.Equal(1, added.GetProperty("accepted").GetInt32());
        var retry = new
        {
            sessionId, requestId = Guid.NewGuid(),
            rows = new[] { new { entryId, expectedVersion = 1L, firstName = ExamSessionFixture.Participant.FirstName,
                lastName = ExamSessionFixture.Participant.LastName, email = ExamSessionFixture.Participant.Email } }
        };
        var recovered = await SubmitAsync(exams, "retryExamSessionEntries", retry);
        Assert.Equal(1, recovered.GetProperty("accepted").GetInt32());
        var restored = Assert.Single(recovered.GetProperty("rows").EnumerateArray());
        Assert.Equal(entryId, restored.GetProperty("entryId").GetGuid());
        Assert.Equal(failed.GetProperty("rowKey").GetGuid(), restored.GetProperty("rowKey").GetGuid());
        Assert.True((await SubmitAsync(exams, "retryExamSessionEntries", retry)).GetProperty("replayed").GetBoolean());
        Assert.Equal(1, exams.Draws);
        Assert.Equal(3, await db.ExamSessionSubmissions.CountAsync(Ct));
        Assert.Equal(3, await db.ExamSessionEntries.CountAsync(Ct));
        var attempts = await db.RefTests.AsNoTracking().ToArrayAsync(Ct);
        Assert.Equal(3, attempts.Length);
        Assert.Equal(3, attempts.Select(a => a.ExamSessionEntryId).Distinct().Count());
        Assert.All(attempts, attempt =>
        {
            Assert.Equal(["fixed-02.b", "fixed-01-a"], attempt.QuestionIds);
            Assert.Equal(35, attempt.MaxTimeInMinutes);
            Assert.Equal(81, attempt.ScoringPolicy?.Rules.PassingPercentage);
            Assert.Equal(PublicationMode.Manual, attempt.PublicationPolicy?.Rules.Score);
            Assert.Equal(PublicationMode.Manual, attempt.PublicationPolicy?.Rules.Review);
        });
        Assert.Equal(3, await db.Jobs.CountAsync(j => j.JobType == JobType.InvitationEmail, Ct));
        await DeliverAndExchangeAsync(exams, db, first);
    }

    [Fact]
    public async Task ADetachedCopyCanCreateStandaloneTestsAfterTheSourceDisappears()
    {
        await using var exams = await ExamSessionMutationHost.StartAsync();
        await using var library = await TemplateApiHost.StartAsync(Ct, exams);
        library.Enable();
        var saved = await SaveAsync(library);
        var id = saved.GetProperty("id").GetGuid();
        var preview = await PreviewAsync(library, id, inSession: false);
        await RetireAsync(library, id, "1");
        library.Values = exams.Values;
        await PreviewAsync(library, id, expectedError: "FEATURE_DISABLED");
        var defaults = preview.GetProperty("defaults");
        var person = ExamSessionFixture.Participant;
        var input = new
        {
            title = new { name = "Standalone" }, users = new[] { new { firstName = person.FirstName,
                lastName = person.LastName, email = person.Email } },
            numberOfQuestions = preview.GetProperty("numberOfQuestions"),
            specificQuestionNumbers = preview.GetProperty("specificQuestionNumbers"),
            maxTimeInMinutes = preview.GetProperty("maxTimeInMinutes"), randomQuestionsForEachUser = false,
            sendAutomatedInvitations = true, sendAutomatedResults = preview.GetProperty("sendAutomatedResults"),
            expectedCreationMarker = defaults.GetProperty("marker"),
            expectedScoringDefaults = defaults.GetProperty("scoring"), scoringOverride = preview.GetProperty("scoringOverride"),
            expectedPublicationDefaults = defaults.GetProperty("publication"),
            publicationOverride = preview.GetProperty("publicationOverride")
        };
        using var created = await ExecuteGraphQlWithVariablesAsync(exams.Client, """
            mutation Create($input: CreateRefTestsInput!) {
              createRefTests(input: $input) { createRefTestsResult { successfullyCreated failed } }
            }
            """, new { input }, Ct, Permissions.RefTests.All);
        Assert.Empty(GraphQlErrors(created));
        var result = created.RootElement.GetProperty("data").GetProperty("createRefTests").GetProperty("createRefTestsResult");
        Assert.Equal(1, result.GetProperty("successfullyCreated").GetInt32());
        Assert.Equal(0, result.GetProperty("failed").GetInt32());
        await using var db = exams.Fixture.CreateDbContext();
        var attempt = await db.RefTests.AsNoTracking().SingleAsync(Ct);
        Assert.Null(attempt.ExamSessionEntryId);
        Assert.Equal(["fixed-02.b", "fixed-01-a"], attempt.QuestionIds);
        Assert.Equal(81, attempt.ScoringPolicy?.Rules.PassingPercentage);
        Assert.Equal(PublicationMode.Manual, attempt.PublicationPolicy?.Rules.Score);
        Assert.False(await db.ExamSessions.AnyAsync(Ct));
        Assert.Equal(1, await db.Jobs.CountAsync(Ct));
    }

    private static async Task<JsonElement> SubmitAsync(ExamSessionMutationHost exams, string operation, object input)
    {
        using var response = await exams.SubmitAsync(operation, input, Permissions.RefTests.All);
        Assert.Empty(GraphQlErrors(response));
        return response.RootElement.GetProperty("data").GetProperty(operation).GetProperty("examSessionReceipt").Clone();
    }

    // Compare serialized persisted fields in memory. Assert only the boolean result so an
    // assertion failure cannot print credential bindings, retry state or queued payloads.
    private static async Task<byte[]> SnapshotAsync(RefTestManagementContext db) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            sessions = await db.ExamSessions.AsNoTracking().OrderBy(x => x.Id).Select(x => new
                { x.Id, x.Version, x.TitleId, x.Settings, x.RosterLockedAtUtc, x.PublicationCycle }).ToArrayAsync(Ct),
            entries = await db.ExamSessionEntries.AsNoTracking().OrderBy(x => x.Id).Select(x => new
                { x.Id, x.RowKey, x.SessionId, x.Position, x.Version, x.Failure, x.RetryExpiresAtUtc, x.ProtectedMatch }).ToArrayAsync(Ct),
            submissions = await db.ExamSessionSubmissions.AsNoTracking().OrderBy(x => x.Id).Select(x => new
                { x.Id, x.RequestId, x.CommittedVersion, x.Outcomes }).ToArrayAsync(Ct),
            attempts = await db.RefTests.AsNoTracking().OrderBy(x => x.Id).Select(x => new
            {
                x.Id, x.Version, x.Status, x.ExamSessionEntryId, x.TitleId, x.NumberOfQuestions, x.MaxTimeInMinutes,
                x.QuestionIds, x.ScoringPolicy, x.PublicationPolicy, x.ScheduledAt, x.StartBeforeUtc, x.ScheduleRevision,
                x.Token, x.ProtectedInvitationToken, x.InvitationSentAt, x.CompletedAt, x.Percentage
            }).ToArrayAsync(Ct),
            jobs = await db.Jobs.AsNoTracking().OrderBy(x => x.Id).Select(x => new
                { x.Id, x.Version, x.JobType, x.RefTestId, x.Status, x.ExecuteAfter, x.Payload }).ToArrayAsync(Ct)
        });

    private static async Task DeliverAndExchangeAsync(ExamSessionMutationHost host, RefTestManagementContext db, RefTest first)
    {
        var token = host.InvitationProtection.Unprotect(first.ProtectedInvitationToken!);
        var job = await db.Jobs.SingleAsync(j => j.RefTestId == first.Id && j.JobType == JobType.InvitationEmail, Ct);
        host.Fixture.Now = host.Fixture.Now.AddMinutes(1);
        job.MarkAsProcessing(TimeSpan.FromMinutes(5), host.Fixture.Now.UtcDateTime);
        await db.SaveChangesAsync(Ct);
        var mail = DispatchProxy.Create<IEmailService, InvitationEmailJobHandlerTests.EmailServiceProxy>();
        var capture = (InvitationEmailJobHandlerTests.EmailServiceProxy)(object)mail;
        capture.WasAccepted = true;
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, InvitationEmailJobHandlerTests.NoOpSubscriptionProxy>();
        var receipts = new MailDispatchReceiptStore(host.Fixture, new EphemeralDataProtectionProvider(), host.Fixture);
        var handler = new InvitationEmailJobHandler(mail, db, subscriptions, host.InvitationProtection,
            NullLogger<InvitationEmailJobHandler>.Instance, timeProvider: host.Fixture,
            features: FeatureCreationTests.Access(host.Values), receipts: receipts);
        await handler.HandleAsync(job, Ct);
        await handler.HandleAsync(job, Ct);
        Assert.Equal(1, capture.Submissions);
        var persisted = await db.RefTests.SingleAsync(t => t.Id == first.Id, Ct);
        Assert.NotNull(persisted.InvitationSentAt);
        persisted.AcceptPrivacyNotice("v1", host.Fixture.Now.UtcDateTime);
        await db.SaveChangesAsync(Ct);
        using var exchanged = await ExecuteGraphQlWithVariablesAsync(host.Client, """
            mutation Exchange($input: CreateRefTestSessionInput!) {
              createRefTestSession(input: $input) { participantSessionDto { sessionToken } }
            }
            """, new { input = new { token } }, Ct);
        Assert.Empty(GraphQlErrors(exchanged));
        var credential = exchanged.RootElement.GetProperty("data").GetProperty("createRefTestSession")
            .GetProperty("participantSessionDto").GetProperty("sessionToken").GetString();
        Assert.True(RefTestSessionTokenService.HasSessionTokenFormat(credential));
    }
}
