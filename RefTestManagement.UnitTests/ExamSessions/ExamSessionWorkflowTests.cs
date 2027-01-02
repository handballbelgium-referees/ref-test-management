using System.Reflection;
using System.Text.Json;
using ClosedXML.Excel;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Services.Reports;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.SessionStartFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the release boundaries with synthetic attempts, a controlled clock and no external delivery.</summary>
public sealed class ExamSessionWorkflowTests
{
    // Data Protection independently checks wall-clock expiry. Anchor the controlled
    // fixture clock once at startup, then advance only the fixture during the scenarios.
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    [Fact]
    public async Task Upgrade_keeps_existing_invitation_and_queued_report_usable_alongside_new_standalone_tests()
    {
        using var clock = new ExamSessionFixture { Now = Now };
        var options = new DbContextOptionsBuilder<RefTestManagementContext>()
            .UseSqlite("Data Source=:memory:", db => db.MigrationsAssembly("RefTestManagement.Migrations.SQLite"))
            .Options;
        await using var db = new RefTestManagementContext(options);
        await db.Database.OpenConnectionAsync(Cancellation);
        var migrations = db.GetService<IMigrator>();
        await migrations.MigrateAsync(cancellationToken: Cancellation);

        var keys = new EphemeralDataProtectionProvider();
        var jobs = Jobs(db, keys, clock);
        var title = RefTestTitle.Create("Legacy");
        RefTest Attempt() => RefTest.Create(title.Id, Participant.FirstName, Participant.LastName,
            Participant.Email, 2, 30, ["Q1", "Q2"], true, false, now: Now.UtcDateTime);
        var pending = Attempt();
        var completed = Attempt();
        completed.AcceptPrivacyNotice("v1", Now.UtcDateTime);
        completed.Start("v1", Now.UtcDateTime);
        completed.Complete(1, 2, 4, 50, [], [], [], now: Now.AddMinutes(2).UtcDateTime);
        clock.Now = Now.AddMinutes(3);
        db.AddRange(title, completed, pending);
        await jobs.EnqueueInvitationEmailAsync(pending, cancellationToken: Cancellation);
        var oldLink = pending.GetIssuedToken();
        var defaults = new ScoringPolicy(new(80, 1, -1, 0, false, false), ScoringOrigin.Upgrade, clock.Now.UtcDateTime, 1);
        await ScoringPolicyUpgrade.InitializeAsync(db, defaults, Cancellation);
        await PublicationUpgrade.InitializeAsync(db, clock.Now.UtcDateTime, Cancellation);
        var reportSettings = new ReportConfiguration { RecipientEmails = ["reports@example.invalid"] };
        var report = new SendRefTestReportHandler(new RefTestReportDataSource(db, clock), new ReportEmailJobQueue(jobs),
            reportSettings, clock, await FeatureCreationTests.Access().ReadAsync(Cancellation));
        var queued = await report.HandleAsync([pending.Id, completed.Id], Cancellation);
        Assert.Equal(SendRefTestReportFailure.None, queued.Failure);
        Assert.Equal(2, queued.RefTestCount);
        var beforeUpgrade = await db.Jobs.SingleAsync(j => j.JobType == JobType.ReportEmail, Cancellation);
        var previousReport = JobPayload.Deserialize<ReportEmailPayload>(beforeUpgrade, NullLogger.Instance) with
        {
            Version = 1, SettingsRevision = null, Formats = null
        };
        db.Entry(beforeUpgrade).Property(j => j.Payload).CurrentValue =
            JsonSerializer.Serialize(previousReport, JsonSerializerOptions.Web);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();

        // Build the populated preceding schema on this disposable connection. At this
        // point the invitation and queued report exist without any session tables.
        await migrations.MigrateAsync("AddDataProtectionKeys", Cancellation);
        Assert.Equal(2, await db.Jobs.CountAsync(Cancellation));
        await migrations.MigrateAsync(cancellationToken: Cancellation);
        await ScoringPolicyUpgrade.InitializeAsync(db, defaults, Cancellation);
        await PublicationUpgrade.InitializeAsync(db, clock.Now.UtcDateTime, Cancellation);
        var sessionTokens = new RefTestSessionTokenService(keys, clock);
        var opened = await RefTestQueries.GetRefTestByTokenAsync(oldLink, db, new RefTestExpirationConfiguration(),
            sessionTokens, jobs, Cancellation);
        Assert.Equal(pending.Id, opened?.Id);
        Assert.Equal(RefTestStatus.Pending, opened?.Status);
        var saved = await db.RefTests.SingleAsync(t => t.Id == pending.Id, Cancellation);
        Assert.True(new RefTestInvitationTokenProtection(keys).Unprotect(saved.ProtectedInvitationToken!) == oldLink);

        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (_, _) => Task.FromResult(new List<string> { "Q1", "Q2" });
        var created = await new CreateRefTestsHandler(questions, Subscriptions(), clock,
            FeatureCreationTests.Reader()).HandleAsync(
            new CreateRefTestsCommand([Participant], title.Id, title.Value, 2, 30, false, null, true, false,
                null, false, "Fixture", "organizer@example.invalid"),
            new EfRefTestUnitOfWork(db, jobs), Cancellation);
        Assert.Empty(created.Failures);
        Assert.Null(Assert.Single(created.Created).ExamSessionEntryId);
        Assert.Equal(3, await db.RefTests.CountAsync(t => t.ExamSessionEntryId == null, Cancellation));
        Assert.False(await db.ExamSessions.AnyAsync(Cancellation));

        // A report queued before upgrade still renders exactly its two original rows.
        var capture = new ReportCapture();
        var job = await db.Jobs.SingleAsync(j => j.JobType == JobType.ReportEmail, Cancellation);
        job.MarkAsProcessing(TimeSpan.FromMinutes(5), clock.Now.UtcDateTime);
        await db.SaveChangesAsync(Cancellation);
        var receipts = new MailDispatchReceiptStore(new ScoringDeliveryTests.SharedConnectionFactory(db), keys, clock);
        await new ReportEmailJobHandler(capture, new RefTestReportDataSource(db, clock),
            NullLogger<ReportEmailJobHandler>.Instance, db, clock, FeatureCreationTests.Access(), receipts, reportSettings)
            .HandleAsync(job, Cancellation);
        Assert.Equal(job.CreatedAt, capture.ReportCreatedAtUtc);
        Assert.Equal(2, capture.Rows.Count);
        Assert.Equal(4, capture.Rows.Sum(row => row.QuestionTotal));
        Assert.Equal(50d, Assert.Single(capture.Rows, row => row.Percentage.HasValue).Percentage);
        Assert.Equal(ScoringOutcome.PolicyUnknown, Assert.Single(capture.Rows, row => row.Percentage.HasValue).Outcome);
        Assert.Equal(ScoringOutcome.Ungraded, Assert.Single(capture.Rows, row => !row.Percentage.HasValue).Outcome);
        var bytes = RefTestReportExcelRenderer.Render(capture.Rows, ["en", "nl", "fr", "de"], new TranslationService());
        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        var sheet = workbook.Worksheet("RefTests");
        Assert.Equal(6, sheet.LastRowUsed()!.RowNumber());
        Assert.Equal(4d, sheet.Range("I5:I6").Cells().Sum(c => c.GetDouble()));
        Assert.Equal(50d, Assert.Single(sheet.Range("L5:L6").CellsUsed()).GetDouble());
    }

    [Fact]
    public async Task Same_title_sittings_isolate_defaults_approval_decisions_failed_draw_and_expiry()
    {
        using var fixture = new ExamSessionFixture { Now = Now, RequiresApproval = true, FailDraw = 2 };
        var morning = await fixture.Handler().HandleAsync(Create(3, ExamQuestionSelection.RandomPerParticipant), Cancellation);
        Assert.Equal(2, morning.Accepted);
        Assert.Equal(ExamEntryFailure.Build, morning.Rows[1].Failure);
        await using var app = await StartApiTestServerAsync(fixture);
        using var client = app.GetTestClient();
        var initial = await ReadAsync(client, morning.SessionId);
        Check(initial, ("pendingApproval", 2), ("uncreatedCount", 1), ("pending", 0));
        await using var context = fixture.CreateDbContext();
        var attempts = await context.RefTests.ToDictionaryAsync(t => t.ExamSessionEntryId!.Value, Cancellation);
        Assert.All(attempts.Values, t => Assert.Null(t.ProtectedInvitationToken));
        Assert.Equal(JobType.ApprovalNotificationEmail, (await context.Jobs.SingleAsync(Cancellation)).JobType);

        var approved = attempts[morning.Rows[0].EntryId];
        var rejected = attempts[morning.Rows[2].EntryId];
        var work = new EfRefTestUnitOfWork(context, Jobs(context, new EphemeralDataProtectionProvider(), fixture));
        var approval = await new ApproveRefTestsHandler(Subscriptions(), fixture)
            .HandleAsync([approved.Id], "Approver", work, Cancellation);
        Assert.Empty(approval.Failures);
        Check(await ReadAsync(client, morning.SessionId), ("pendingApproval", 1), ("pending", 1));
        var rejection = await new RejectRefTestsHandler(Subscriptions(), fixture)
            .HandleAsync([rejected.Id], "Fixture decision", "Approver", work, Cancellation);
        Assert.Empty(rejection.Failures);
        var invitation = await context.Jobs.SingleAsync(j => j.JobType == JobType.InvitationEmail, Cancellation);
        Assert.Equal(approved.Id, invitation.RefTestId);
        Assert.True(invitation.IsReadyToProcess(fixture.Now.UtcDateTime));
        Assert.NotNull(approved.ProtectedInvitationToken);
        Assert.Null(rejected.ProtectedInvitationToken);

        fixture.RequiresApproval = false;
        fixture.FailDraw = 0;
        fixture.Now = Now.AddHours(4);
        var second = Create(1);
        var afternoon = await fixture.Handler().HandleAsync(second with
        {
            Setup = second.Setup with { Name = "Afternoon", NumberOfQuestions = 3, MaxTimeInMinutes = 45 }
        }, Cancellation);
        var firstPage = await ReadAsync(client, morning.SessionId);
        var secondPage = await ReadAsync(client, afternoon.SessionId);
        Assert.Equal(firstPage.GetProperty("titleId").GetString(), secondPage.GetProperty("titleId").GetString());
        Assert.NotEqual(firstPage.GetProperty("id").GetString(), secondPage.GetProperty("id").GetString());
        Assert.NotEqual(firstPage.GetProperty("createdAtUtc").GetString(), secondPage.GetProperty("createdAtUtc").GetString());
        Assert.Equal(2, firstPage.GetProperty("settings").GetProperty("numberOfQuestions").GetInt32());
        Assert.Equal(3, secondPage.GetProperty("settings").GetProperty("numberOfQuestions").GetInt32());
        Assert.Equal(45, secondPage.GetProperty("settings").GetProperty("maxTimeInMinutes").GetInt32());
        Assert.Equal(morning.Rows.Select(r => r.EntryId), Rows(firstPage).Select(Id));
        Assert.Equal(afternoon.Rows.Single().EntryId, Id(Assert.Single(Rows(secondPage))));
        Check(firstPage, ("pendingApproval", 0), ("pending", 1), ("rejected", 1), ("uncreatedCount", 1));
        Check(secondPage, ("pending", 1), ("uncreatedCount", 0), ("rejected", 0));

        fixture.Now = Now.AddDays(7);
        Assert.Equal(1, await PrivacyWithdrawalCleanupService.ClearExpiredExamSessionMatchesAsync(
            context, fixture.Now.UtcDateTime, Cancellation));
        await Error(ExamSessionSubmissionError.RetryUnavailable,
            () => fixture.Handler().HandleAsync(Retry(morning, 1), Cancellation));
        var expired = await context.ExamSessionEntries.AsNoTracking()
            .SingleAsync(e => e.Id == morning.Rows[1].EntryId, Cancellation);
        Assert.Null(expired.EmailLookupKey);
        Assert.Null(expired.ProtectedMatch);
        Check(await ReadAsync(client, morning.SessionId), ("uncreatedCount", 1), ("expired", 0));
        Assert.Equal(1, await context.AuditEvents.CountAsync(e => e.Type == "ExamSessionEntryRetryExpired", Cancellation));
    }

    [Fact]
    public async Task Reopened_roster_recovers_one_failure_after_first_start_and_reconciles_every_transition()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var fixture = host.Fixture;
        fixture.Now = Now;
        host.FailInvitation = 2;
        using var created = await host.SubmitAsync("createExamSession", ExamSessionMutationHost.CreateInput(123),
            Permissions.RefTests.All);
        Assert.Empty(GraphQlErrors(created));
        var receipt = created.RootElement.GetProperty("data").GetProperty("createExamSession")
            .GetProperty("examSessionReceipt");
        var id = Guid.Parse(receipt.GetProperty("sessionId").GetString()!);
        Assert.Equal(122, receipt.GetProperty("accepted").GetInt32());
        Assert.Equal(1, receipt.GetProperty("failed").GetInt32());
        var firstPage = await ReadAsync(host.Client, id);
        Check(firstPage, ("pending", 122), ("uncreatedCount", 1));
        await using var db = fixture.CreateDbContext();
        var originals = await db.RefTests.ToListAsync(Cancellation);
        var first = originals.Single(t => t.ExamSessionEntryId == Id(Rows(firstPage)[0]));
        var second = originals.Single(t => t.ExamSessionEntryId == Id(Rows(firstPage)[2]));
        var receipts = new Dictionary<Guid, Guid>();
        foreach (var test in new[] { first, second })
            receipts.Add(test.Id, await PrivacyNoticeTestData.ConfirmAsync(db, test, Now.UtcDateTime));
        var tokens = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), fixture);
        async Task<string> ExchangeAsync(RefTest attempt)
        {
            var link = host.InvitationProtection.Unprotect(attempt.ProtectedInvitationToken!);
            var browser = await RefTestLifecycleMutations.CreateRefTestSessionAsync(link, db, tokens, Cancellation, fixture);
            return browser.SessionToken;
        }
        var firstBrowser = await ExchangeAsync(first);
        var secondBrowser = await ExchangeAsync(second);
        Assert.False(firstBrowser == secondBrowser);
        Assert.Null((await ReadAsync(host.Client, id)).GetProperty("rosterLockedAtUtc").GetString());

        // The real first-start transition wins between the addition's read and save.
        async Task StartBrowserAsync(string browser, Guid expectedId)
        {
            await using var start = fixture.CreateDbContext();
            var view = await RefTestLifecycleMutations.StartRefTestAsync(browser, start,
                new RefTestExpirationConfiguration(),
                tokens, Subscriptions(), Cancellation, fixture, receipts[expectedId]);
            Assert.Equal(expectedId, view.Id);
            Assert.Equal(fixture.Now.UtcDateTime, view.StartedAt);
        }
        fixture.BeforeSave = () => StartBrowserAsync(firstBrowser, first.Id);
        var add = new AddExamSessionEntriesCommand(id, Guid.NewGuid(), 1, [Row()]);
        await Error(ExamSessionSubmissionError.Conflict, () => fixture.Handler().HandleAsync(add, Cancellation));
        Check(await ReadAsync(host.Client, id), ("pending", 121), ("inProgress", 1), ("uncreatedCount", 1));
        fixture.Now = Now.AddMinutes(2);
        await StartBrowserAsync(secondBrowser, second.Id);
        var reopened = await ReadAsync(host.Client, id);
        Check(reopened, ("inProgress", 2), ("uncreatedCount", 1));
        var failed = Assert.Single(Rows(reopened), row => row.GetProperty("failure").GetString() == "INVITATION");
        Assert.Equal(2, failed.GetProperty("position").GetInt32());
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("name").ValueKind);
        Assert.Equal(JsonValueKind.Null, failed.GetProperty("email").ValueKind);

        // A fresh client needs only the public row metadata and details re-entered from the source list.
        var retry = new
        {
            sessionId = id,
            requestId = Guid.NewGuid(),
            rows = new[] { new
            {
                entryId = Id(failed), expectedVersion = failed.GetProperty("version").GetInt64(),
                firstName = Participant.FirstName, lastName = Participant.LastName, email = Participant.Email
            } }
        };
        using var recovered = await host.SubmitAsync("retryExamSessionEntries", retry, Permissions.RefTests.All);
        Assert.Empty(GraphQlErrors(recovered));
        var after = await ReadAsync(host.Client, id);
        Check(after, ("pending", 121), ("inProgress", 2), ("uncreatedCount", 0));
        Assert.Equal(Id(failed), Id(Rows(after)[1]));
        host.Revoked.Add(Permissions.RefTests.RetryExamSessionEntries);
        using var denied = await host.SubmitAsync("retryExamSessionEntries", retry, Permissions.RefTests.All);
        Assert.NotEmpty(GraphQlErrors(denied));
        Assert.DoesNotContain("examSessionReceipt", denied.RootElement.GetRawText());
        var invitations = await db.Jobs.Where(j => j.JobType == JobType.InvitationEmail)
            .Select(j => j.RefTestId).ToListAsync(Cancellation);
        Assert.Equal(123, invitations.Count);
        Assert.Equal(123, invitations.Distinct().Count());
        db.ChangeTracker.Clear();
        var attempts = await db.RefTests.ToDictionaryAsync(t => t.Id, Cancellation);
        Assert.Equal(123, attempts.Count);
        Assert.All(originals, original =>
        {
            var persisted = attempts[original.Id];
            Assert.Equal(original.ExamSessionEntryId, persisted.ExamSessionEntryId);
            Assert.True(original.Token == persisted.Token);
            Assert.Equal(original.QuestionIds, persisted.QuestionIds);
        });
        Assert.Equal(Now.UtcDateTime, attempts[first.Id].StartedAt);
        Assert.Equal(fixture.Now.UtcDateTime, attempts[second.Id].StartedAt);

        attempts[first.Id].Complete(2, 2, 2, 100, [], [], [], now: Now.AddMinutes(4).UtcDateTime);
        await db.SaveChangesAsync(Cancellation);
        var scored = await ReadAsync(host.Client, id);
        Check(scored, ("inProgress", 1), ("completed", 1), ("gradedCount", 1));
        Assert.Equal(100d, Summary(scored).GetProperty("meanPercentage").GetDouble());
        fixture.Now = Now.AddMinutes(5);
        attempts[second.Id].SoftReset();
        await db.SaveChangesAsync(Cancellation);
        Check(await ReadAsync(host.Client, id), ("inProgress", 0), ("pending", 122), ("completed", 1));

        var erasure = new RefTestPrivacyErasureService(db, fixture);
        await erasure.EraseAsync(attempts[first.Id], ErasureInitiator.Participant, Cancellation);
        var withdrawn = await ReadAsync(host.Client, id);
        Check(withdrawn, ("completed", 0), ("withdrawnCount", 1), ("gradedCount", 0));
        Assert.Equal(JsonValueKind.Null, Summary(withdrawn).GetProperty("meanPercentage").ValueKind);
        var excluded = Assert.Single(Rows(withdrawn), row => row.GetProperty("excluded").GetBoolean());
        foreach (var field in new[] { "name", "email", "refTestId", "percentage" })
            Assert.Equal(JsonValueKind.Null, excluded.GetProperty(field).ValueKind);
        db.ChangeTracker.Clear();
        var remove = await db.RefTests.SingleAsync(t => t.Id == second.Id, Cancellation);
        await erasure.EraseAndDeleteAsync(remove, ErasureInitiator.Operator, Cancellation);
        var final = await ReadAsync(host.Client, id);
        Check(final, ("rosterCount", 122), ("confirmedCount", 123), ("pending", 121),
            ("removedCount", 1), ("withdrawnCount", 1));
        await Error(ExamSessionSubmissionError.Locked, () => fixture.Handler().HandleAsync(
            add with { RequestId = Guid.NewGuid(), ExpectedVersion = final.GetProperty("version").GetInt64() }, Cancellation));
        Assert.Equal(firstPage.GetProperty("id").GetString(), final.GetProperty("id").GetString());
        Assert.Equal(reopened.GetProperty("rosterLockedAtUtc").GetString(), final.GetProperty("rosterLockedAtUtc").GetString());
        var events = await db.AuditEvents.Where(e => e.Type.StartsWith("ExamSession")).ToListAsync(Cancellation);
        foreach (var type in new[] { "ExamSessionRosterLocked", "ExamSessionEntryWithdrawn", "ExamSessionEntryRemoved" })
            Assert.Single(events, e => e.Type == type);
        Assert.All(events, e => Assert.False((e.Data ?? "").Contains(Participant.Email, StringComparison.OrdinalIgnoreCase)));
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, Guid id)
    {
        JsonElement first = default;
        var seen = new HashSet<Guid>();
        string? after = null;
        do
        {
            const string query = """
                query Snapshot($id: UUID!, $after: String) {
                  examSession(id: $id) {
                    id titleId version createdAtUtc rosterLockedAtUtc settings { numberOfQuestions maxTimeInMinutes }
                    roster(first: 100, after: $after) {
                      nodes { id version name email refTestId status percentage failure position excluded }
                      pageInfo { hasNextPage endCursor }
                      summary {
                        rosterCount confirmedCount removedCount excludedCount uncreatedCount
                        pendingApproval pending inProgress completed expired rejected
                        meanPercentage gradedCount withdrawnCount
                      }
                    }
                  }
                }
                """;
            using var result = await ExecuteGraphQlWithVariablesAsync(client, query, new { id, after }, Cancellation,
                Permissions.RefTests.ViewExamSession, Permissions.RefTests.ViewList, Permissions.RefTests.ViewDetail);
            Assert.Empty(GraphQlErrors(result));
            var session = result.RootElement.GetProperty("data").GetProperty("examSession");
            if (after == null)
                first = session.Clone();
            else
                Assert.Equal(Summary(first).GetRawText(), Summary(session).GetRawText());
            foreach (var row in Rows(session))
                Assert.True(seen.Add(Id(row)));
            var info = session.GetProperty("roster").GetProperty("pageInfo");
            if (!info.GetProperty("hasNextPage").GetBoolean())
                break;
            after = info.GetProperty("endCursor").GetString();
            Assert.False(string.IsNullOrEmpty(after));
        } while (true);

        var counts = Summary(first);
        Assert.Equal(seen.Count, counts.GetProperty("rosterCount").GetInt32());
        Assert.Equal(seen.Count + counts.GetProperty("removedCount").GetInt32(),
            counts.GetProperty("confirmedCount").GetInt32());
        string[] categories = ["pendingApproval", "pending", "inProgress", "completed",
            "expired", "rejected", "uncreatedCount", "excludedCount"];
        Assert.Equal(seen.Count, categories.Sum(name => counts.GetProperty(name).GetInt32()));
        return first;
    }

    private static Guid Id(JsonElement row) => Guid.Parse(row.GetProperty("id").GetString()!);
    private static JsonElement[] Rows(JsonElement page) =>
        page.GetProperty("roster").GetProperty("nodes").EnumerateArray().ToArray();
    private static JsonElement Summary(JsonElement page) => page.GetProperty("roster").GetProperty("summary");

    private static void Check(JsonElement page, params (string Name, int Count)[] expected)
    {
        foreach (var (name, count) in expected)
            Assert.Equal(count, Summary(page).GetProperty(name).GetInt32());
    }

    private static JobEnqueueService Jobs(RefTestManagementContext context, IDataProtectionProvider keys, TimeProvider clock) =>
        new(context, new RefTestInvitationTokenProtection(keys), NullLogger<JobEnqueueService>.Instance, clock);

    private sealed class ReportCapture : IRefTestReportService
    {
        public List<RefTestReportData> Rows { get; private set; } = [];

        public DateTime ReportCreatedAtUtc { get; private set; }

        public async Task<bool> SendReportAsync(List<RefTestReportData> refTests, string[] recipientEmails,
            DateTime reportCreatedAtUtc, CancellationToken cancellationToken,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck, ReportFormats formats = ReportFormats.Both)
        {
            Assert.Equal(ReportFormats.Both, formats);
            Assert.True(await finalDeliverabilityCheck(cancellationToken));
            ReportCreatedAtUtc = reportCreatedAtUtc;
            Rows = refTests;
            return true;
        }
    }
}
