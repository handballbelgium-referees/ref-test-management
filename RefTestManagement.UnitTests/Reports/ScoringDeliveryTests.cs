using System.Reflection;
using System.Text.Json;
using ClosedXML.Excel;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Interceptors;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using QuestPDF.Infrastructure;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ScoringDeliveryTests
{
    private static readonly DateTime Now = new(2026, 8, 1, 10, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("repeat", false)]
    [InlineData("repeat", true)]
    [InlineData("withdraw", false)]
    [InlineData("withdraw", true)]
    [InlineData("delete", false)]
    [InlineData("delete", true)]
    public async Task A_single_stale_attempt_holds_the_entire_batch(string change, bool duringRendering)
    {
        using var database = SqliteTestDatabase.Create();
        await using var worker = database.CreateContext();
        var title = RefTestTitle.Create("Fixture");
        var first = Attempt(title.Id, 70);
        var second = Attempt(title.Id, 80);
        worker.AddRange(title, first, second);
        await worker.SaveChangesAsync(Cancellation);
        var source = new RefTestReportDataSource(worker);
        var snapshots = await source.GetAsync([first.Id, second.Id], Cancellation);
        var job = Queued(snapshots.Select(s => s.Capture()).ToList());
        await ClaimAsync(worker, job);

        async Task Invalidate()
        {
            await using var other = database.CreateContext();
            var stale = await other.RefTests.SingleAsync(t => t.Id == second.Id, Cancellation);
            switch (change)
            {
                case "repeat":
                    // Simulate a replaced historical completion. A normal reset now preserves published attempts.
                    other.Entry(stale).Property(t => t.CompletionId).CurrentValue = Guid.NewGuid();
                    other.Entry(stale).Property(t => t.PublicationKey).CurrentValue = stale.CompletionId;
                    Assert.NotEqual(second.CompletionId, stale.CompletionId);
                    break;
                case "withdraw":
                    stale.Anonymize(Now.AddDays(1));
                    break;
                case "delete":
                    other.Remove(stale);
                    break;
            }
            await other.SaveChangesAsync(Cancellation);
        }

        var capture = new Capture();
        if (duringRendering)
            capture.DuringRendering = Invalidate;
        else
            await Invalidate();

        await Assert.ThrowsAsync<LegacyReportPayloadException>(() => Handler(capture, worker).HandleAsync(job, Cancellation));
        Assert.Equal(duringRendering, capture.Rendered);
        Assert.Empty(capture.Delivered);
    }

    [Theory]
    [InlineData("expired", false)]
    [InlineData("expired", true)]
    [InlineData("cancelled", false)]
    [InlineData("cancelled", true)]
    [InlineData("reclaimed", false)]
    [InlineData("reclaimed", true)]
    public async Task A_lost_report_claim_stops_delivery_without_quarantining_the_next_claim(
        string reason, bool duringRendering)
    {
        using var database = SqliteTestDatabase.Create();
        await using var worker = database.CreateContext();
        var title = RefTestTitle.Create("Fixture");
        var attempt = Attempt(title.Id, 80);
        worker.AddRange(title, attempt);
        await worker.SaveChangesAsync(Cancellation);
        var snapshot = Assert.Single(await new RefTestReportDataSource(worker).GetAsync([attempt.Id], Cancellation));
        var job = Queued([snapshot.Capture()]);
        var clock = new ReportClock();
        job.MarkAsProcessing(TimeSpan.FromMinutes(5), Now);
        worker.Add(job);
        await worker.SaveChangesAsync(Cancellation);

        async Task LoseClaim()
        {
            if (reason == "expired")
            {
                clock.UtcNow = Now.AddMinutes(5);
                return;
            }

            await using var other = database.CreateContext();
            var changed = await other.Jobs.SingleAsync(j => j.Id == job.Id, Cancellation);
            if (reason == "cancelled")
                changed.Cancel("Cancelled", Now);
            else
                changed.MarkAsProcessing(TimeSpan.FromMinutes(5), Now.AddMinutes(5));
            await other.SaveChangesAsync(Cancellation);
        }

        var capture = new Capture();
        if (duringRendering)
            capture.DuringRendering = LoseClaim;
        else
            await LoseClaim();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler(capture, worker, clock).HandleAsync(job, Cancellation));
        Assert.Equal(duringRendering, capture.Rendered);
        Assert.Empty(capture.Delivered);
    }

    [Fact]
    public async Task A_terminal_job_does_not_render_even_when_its_payload_is_unreadable()
    {
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var job = Queued([]);
        job.Cancel("Cancelled");
        var capture = new Capture();
        await Handler(capture, context).HandleAsync(job, Cancellation);
        Assert.False(capture.Rendered);
    }

    [Fact]
    public async Task Historical_reports_require_an_original_completion_and_ignore_the_old_verdict()
    {
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var title = RefTestTitle.Create("Fixture");
        var attempt = Attempt(title.Id, null);
        context.AddRange(title, attempt);
        await context.SaveChangesAsync(Cancellation);
        var source = new RefTestReportDataSource(context);
        var row = Assert.Single(await source.GetAsync([attempt.Id], Cancellation)).Capture() with { Status = null, Passed = true };
        var capture = new Capture();
        var historical = Queued([row], 0);
        await ClaimAsync(context, historical);
        await Handler(capture, context).HandleAsync(historical, Cancellation);
        var delivered = Assert.Single(capture.Delivered);
        Assert.Equal(ScoringOutcome.PolicyUnknown, delivered.Outcome);
        Assert.Equal(75, delivered.Percentage);
        Assert.Null(delivered.PassingPercentage);

        foreach (var malformed in new[]
                 {
                     Queued([row with { CompletedAt = null }], 0),
                     Queued([row with { CompletedAt = Now }], 0),
                     Queued([row with { Percentage = 0 }], 0),
                     Queued([row with { Percentage = null }], 0),
                     Queued([row with { RefTestId = Guid.Empty }], 0),
                     Queued([row, row], 0),
                     Queued([row], 99),
                     Queued([null!], 0)
                 })
        {
            var rejected = new Capture();
            await Assert.ThrowsAsync<LegacyReportPayloadException>(() => Handler(rejected, context).HandleAsync(malformed, Cancellation));
            Assert.False(rejected.Rendered);
        }
    }

    [Fact]
    public async Task A_transient_send_failure_preserves_frozen_grades_in_both_attachments_on_retry()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var title = RefTestTitle.Create("Fixture");
        var attempts = new[] { Attempt(title.Id, 70), Attempt(title.Id, 75), Attempt(title.Id, 80) };
        context.Add(title);
        context.AddRange(attempts);
        await context.SaveChangesAsync(Cancellation);
        var source = new RefTestReportDataSource(context);
        var snapshots = await source.GetAsync(attempts.Select(t => t.Id).ToArray(), Cancellation);
        var job = Queued(snapshots.OrderBy(s => s.ScoringPolicy!.Rules.PassingPercentage).Select(s => s.Capture()).ToList());
        await ClaimAsync(context, job);

        var transport = DispatchProxy.Create<IEmailService, ExamSessionFixture.ServiceProxy>();
        var logo = DispatchProxy.Create<ILogoService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)logo).Call = (_, _) => Task.FromResult<byte[]?>(null);
        var sends = 0;
        async Task<bool> SendAsync(object?[] args)
        {
            var reportDate = Assert.IsType<DateTimeOffset>(args[3]);
            var expectedDate = BrusselsTime.ToLocal(job.CreatedAt);
            Assert.Equal(expectedDate, reportDate);
            Assert.Equal(expectedDate.Offset, reportDate.Offset);
            var check = Assert.IsType<Func<CancellationToken, Task<bool>>>(args[^1]);
            Assert.True(await check(Cancellation));
            if (++sends == 1)
                throw new EmailException("staff@example.invalid") { ConfirmedRejection = true };
            using var workbook = new XLWorkbook(new MemoryStream(Assert.IsType<byte[]>(args[1])));
            var sheet = workbook.Worksheet("RefTests");
            Assert.Equal([70d, 75d, 80d], sheet.Range("N5:N7").Cells().Select(c => c.GetDouble()));
            Assert.Equal(["Passed", "Passed", "Failed"], sheet.Range("M5:M7").Cells().Select(c => c.GetString()));
            Assert.Equal("%PDF"u8.ToArray(), Assert.IsType<byte[]>(args[2])[..4]);
            return true;
        }

        ((ExamSessionFixture.ServiceProxy)(object)transport).Call = (name, args) =>
            name == nameof(IEmailService.SendReportEmailAsync) ? SendAsync(args) : throw new NotSupportedException();
        var service = new RefTestReportService(NullLogger<RefTestReportService>.Instance, transport,
            LanguageConfiguration.CreateDefault(), logo, new TranslationService());
        var handler = Handler(service, context);
        await Assert.ThrowsAsync<EmailException>(() => handler.HandleAsync(job, Cancellation));
        await handler.HandleAsync(job, Cancellation);
        Assert.Equal(2, sends);
    }

    [Fact]
    public async Task WithdrawalAfterFirstRecipientStopsSecondReportHandoff()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var title = RefTestTitle.Create("Fixture");
        var attempt = Attempt(title.Id, 80);
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Cancellation);
        var row = Assert.Single(await new RefTestReportDataSource(db).GetAsync([attempt.Id], Cancellation));
        var job = Job.Create(JobType.ReportEmail, JsonSerializer.Serialize(new ReportEmailPayload(
            ["first@example.invalid", "second@example.invalid"], [row.Capture()], "2026-08-01 10:03:00", 1),
            JsonSerializerOptions.Web));
        await ClaimAsync(db, job);
        var transport = DispatchProxy.Create<IEmailService, ExamSessionFixture.ServiceProxy>();
        var logo = DispatchProxy.Create<ILogoService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)logo).Call = (_, _) => Task.FromResult<byte[]?>(null);
        var sent = 0;
        async Task<bool> Deliver(object?[] args)
        {
            if (!await Assert.IsType<Func<CancellationToken, Task<bool>>>(args[^1])(Cancellation))
                return false;
            Assert.Equal(1, ++sent);
            await using var withdrawal = database.CreateContext();
            (await withdrawal.RefTests.SingleAsync(Cancellation)).Anonymize(Now.AddDays(1));
            await withdrawal.SaveChangesAsync(Cancellation);
            return true;
        }
        ((ExamSessionFixture.ServiceProxy)(object)transport).Call = (_, args) => Deliver(args);
        var service = new RefTestReportService(NullLogger<RefTestReportService>.Instance, transport,
            LanguageConfiguration.CreateDefault(), logo, new TranslationService());
        await Assert.ThrowsAsync<LegacyReportPayloadException>(() => Handler(service, db).HandleAsync(job, Cancellation));
        Assert.Equal(1, sent);
    }

    internal static RefTest Attempt(Guid titleId, int? threshold)
    {
        var policy = threshold is int passMark
            ? new ScoringPolicy(new(passMark, 1, -1, 0, false, false), ScoringOrigin.Override, Now, 1)
            : null;
        var attempt = RefTest.Create(titleId, "Test", "Fixture", "test@example.invalid", 2, 30, ["Q1", "Q2"],
            false, false, now: Now, scoringPolicy: policy);
        attempt.AcceptPrivacyNotice("v1", Now);
        Finish(attempt);
        var cutover = Now.AddMinutes(2);
        attempt.AdoptPublication(new(new(PublicationMode.Immediate, PublicationMode.Manual), false,
            PublicationOrigin.Upgrade, cutover, 1), new(attempt.CompletionId ?? Guid.NewGuid(),
            new(cutover, PublicationTrigger.Adoption, null)), false);
        return attempt;
    }

    private static void Finish(RefTest attempt)
    {
        attempt.Start("v1", Now);
        attempt.Complete(1, 3, 4, 75, [], [], [], now: Now.AddMinutes(2));
    }

    private static Job Queued(List<RefTestReportPayloadData> rows, int version = 1) =>
        Job.Create(JobType.ReportEmail, JsonSerializer.Serialize(
            new ReportEmailPayload(["staff@example.invalid"], rows, "2026-08-01 10:03:00", version),
            JsonSerializerOptions.Web));

    private static ReportEmailJobHandler Handler(IRefTestReportService service, RefTestManagementContext context,
        TimeProvider? clock = null) =>
        new(service, new RefTestReportDataSource(context), NullLogger<ReportEmailJobHandler>.Instance, context, clock,
            FeatureCreationTests.Access(), new MailDispatchReceiptStore(new SharedConnectionFactory(context),
                new EphemeralDataProtectionProvider(), clock),
            new ReportConfiguration { RecipientEmails = ["staff@example.invalid", "first@example.invalid", "second@example.invalid"] });

    internal sealed class SharedConnectionFactory(RefTestManagementContext context)
        : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => new(new DbContextOptionsBuilder<RefTestManagementContext>()
            .UseSqlite(context.Database.GetDbConnection()).AddInterceptors(new ConcurrencyTokenInterceptor()).Options);
    }

    private static async Task ClaimAsync(RefTestManagementContext db, Job job)
    {
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Cancellation);
    }

    private sealed class ReportClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = Now;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class Capture : IRefTestReportService
    {
        public bool Rendered { get; private set; }
        public Func<Task>? DuringRendering { get; set; }
        public List<RefTestReportData> Delivered { get; private set; } = [];

        public async Task<bool> SendReportAsync(List<RefTestReportData> refTests, string[] recipientEmails,
            DateTime reportCreatedAtUtc, CancellationToken cancellationToken,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck, ReportFormats formats = ReportFormats.Both)
        {
            Assert.Equal(ReportFormats.Both, formats);
            Rendered = true;
            if (DuringRendering != null)
                await DuringRendering();
            if (!await finalDeliverabilityCheck(cancellationToken))
                return false;
            Delivered = refTests;
            return true;
        }
    }
}
