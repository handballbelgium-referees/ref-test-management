using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureReportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static ReportConfiguration Destinations => new()
    {
        RecipientEmails = ["first@example.invalid", "second@example.invalid"]
    };

    private sealed class ReportAccess : ILivePermissionVerifier, IReportEmailJobQueue
    {
        public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(requiredPermission == Permissions.RefTests.SendReport);

        public Task EnqueueAsync(ReportEmailPayload payload, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No jobs expected for a stale or empty selection.");
    }

    [Fact]
    public async Task GraphQlAcceptsOptionalFormatConfirmationAndReturnsTheStaleCode()
    {
        using var fixture = new ExamSessionFixture();
        await using var app = await StartApiTestServerAsync(fixture, services =>
        {
            services.AddSingleton<ILivePermissionVerifier, ReportAccess>();
            services.AddSingleton<TimeProvider>(fixture);
            services.AddSingleton<IReportEmailJobQueue, ReportAccess>();
            services.AddSingleton(Destinations);
            services.AddScoped(_ => fixture.CreateDbContext());
            services.AddScoped<IRefTestReportDataSource, RefTestReportDataSource>();
        });
        using var client = app.GetTestClient();
        const string query = """
            mutation($input: SendReportInput!) {
              sendReport(input: $input) { sendReportResult { success errorCode refTestCount } }
            }
            """;
        async Task<string?> IssueAsync(object input)
        {
            using var response = await ExecuteGraphQlWithVariablesAsync(client, query, new { input }, Ct,
                Permissions.RefTests.SendReport);
            Assert.Empty(GraphQlErrors(response));
            var result = response.RootElement.GetProperty("data").GetProperty("sendReport").GetProperty("sendReportResult");
            Assert.False(result.GetProperty("success").GetBoolean());
            return result.GetProperty("errorCode").GetString();
        }
        var ids = Array.Empty<string>();
        Assert.Equal("REPORT_FORMATS_STALE", await IssueAsync(new { ids, expectedFormats = new[] { "PDF" } }));
        Assert.Null(await IssueAsync(new { ids }));
        Assert.Null(await IssueAsync(new { ids, expectedFormats = new[] { "PDF", "XLSX" } }));
    }

    private sealed class Controls : ISettingsStore
    {
        public FeatureSelection Selection { get; set; } = FeatureSelection.Defaults;
        public long Pause { get; set; }

        public async Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            var snapshot = await FeatureCreationTests.Access(SettingsBaseline.Default.Values with { Features = Selection })
                .ReadAsync(ct);
            return snapshot with { Revision = 8, LastReportPauseRevision = Pause };
        }

        public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private sealed class Provider : IRefTestReportService
    {
        public List<ReportFormats> Sent { get; } = [];
        public Action<int>? BeforeSend { get; init; }
        public Action? AfterSend { get; init; }
        public int Renders { get; private set; }

        public async Task<bool> SendReportAsync(List<RefTestReportData> refTests, string[] recipientEmails,
            DateTime reportCreatedAtUtc, CancellationToken cancellationToken,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck, ReportFormats formats = ReportFormats.Both)
        {
            Assert.Single(recipientEmails);
            Assert.Single(refTests);
            Renders++;
            BeforeSend?.Invoke(Sent.Count);
            if (!await finalDeliverabilityCheck(cancellationToken)) return false;
            Sent.Add(formats);
            AfterSend?.Invoke();
            return true;
        }
    }

    private static async Task<Job> QueueAsync(RefTestManagementContext db, ReportFormats? formats,
        long? revision = 5, int version = 2)
    {
        var title = RefTestTitle.Create("Fixture");
        var attempt = ScoringDeliveryTests.Attempt(title.Id, 80);
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Ct);
        var row = Assert.Single(await new RefTestReportDataSource(db).GetAsync([attempt.Id], Ct));
        var payload = new ReportEmailPayload(Destinations.RecipientEmails, [row.Capture()], "2026-08-01 10:03:00",
            version, revision, formats);
        var job = Job.Create(JobType.ReportEmail, JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job;
    }

    private static ReportEmailJobHandler Worker(SqliteTestDatabase database, RefTestManagementContext db,
        Provider provider, Controls controls, ReportConfiguration? recipients = null) =>
        new(provider, new RefTestReportDataSource(db), NullLogger<ReportEmailJobHandler>.Instance, db,
            features: FeatureCreationTests.Access(controls), receipts: FeatureDeliveryTests.Receipts(database),
            configuration: recipients ?? Destinations);

    [Theory]
    [InlineData(ReportFormats.Pdf)]
    [InlineData(ReportFormats.Excel)]
    [InlineData(ReportFormats.Both)]
    public async Task LaterChangesCannotExpandTheReviewedAttachmentsOrRecipients(ReportFormats formats)
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var job = await QueueAsync(db, formats);
        var provider = new Provider();
        var controls = new Controls { Pause = 4 };
        var current = new ReportConfiguration
        {
            RecipientEmails = [.. Destinations.RecipientEmails, "new@example.invalid"]
        };
        await Worker(database, db, provider, controls, current).HandleAsync(job, Ct);
        Assert.Equal([formats, formats], provider.Sent);
        Assert.Equal(2, await db.MailDispatchReceipts.CountAsync(r => r.State == DispatchState.Accepted, Ct));
    }

    [Fact]
    public async Task RemovingPdfDuringTheFirstHandoffPreventsEvenRenderingItAgain()
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var job = await QueueAsync(db, ReportFormats.Both);
        var controls = new Controls();
        var provider = new Provider
        {
            AfterSend = () => controls.Selection = controls.Selection.With(SettingId.FeatureReportPdf, false)
        };
        await Worker(database, db, provider, controls).HandleAsync(job, Ct);
        Assert.Equal(1, provider.Renders);
        Assert.Single(provider.Sent);
        Assert.Equal(JobDisposition.ReissueRequired, job.Disposition);
    }

    [Theory]
    [InlineData(false, "pause")]
    [InlineData(true, "pause")]
    [InlineData(false, "recipient")]
    [InlineData(true, "recipient")]
    [InlineData(false, "format")]
    [InlineData(true, "format")]
    public async Task InvalidationDuringRenderingStopsRemainingRecipientsAcrossRestart(bool partial, string reason)
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var job = await QueueAsync(db, ReportFormats.Both);
        var controls = new Controls();
        var current = Destinations;
        var provider = new Provider
        {
            BeforeSend = count =>
            {
                if (count != (partial ? 1 : 0)) return;
                switch (reason)
                {
                    case "pause":
                        // Dispatch is already back on when the worker observes the change.
                        controls.Pause = 6;
                        break;
                    case "format":
                        controls.Selection = controls.Selection.With(SettingId.FeatureReportExcel, false);
                        break;
                    case "recipient":
                        current.RecipientEmails[1] = "replacement@example.invalid";
                        break;
                }
            }
        };
        await Worker(database, db, provider, controls, current).HandleAsync(job, Ct);
        await new EfJobQueueStore(db, NullLogger<EfJobQueueStore>.Instance).SaveChangesAsync(Ct);
        Assert.Equal(JobDisposition.ReissueRequired, job.Disposition);
        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(partial ? 1 : 0, provider.Sent.Count);
        await using var restarted = database.CreateContext();
        var reloaded = await restarted.Jobs.SingleAsync(Ct);
        Assert.Null(reloaded.ProtectedRecipientKey);
        Assert.Equal(partial ? 1 : 0,
            await restarted.MailDispatchReceipts.CountAsync(r => r.State == DispatchState.Accepted, Ct));
        await Worker(database, restarted, provider, new Controls()).HandleAsync(reloaded, Ct);
        Assert.Equal(partial ? 1 : 0, provider.Sent.Count);
    }

    [Theory]
    [InlineData(1, null, null)]
    [InlineData(2, 5L, ReportFormats.Both)]
    [InlineData(2, 9L, ReportFormats.Pdf)]
    public async Task RequestRacingAPauseOrRestoredFutureRevisionRequiresReissue(
        int version, long? revision, ReportFormats? formats)
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var job = await QueueAsync(db, formats, revision, version);
        var provider = new Provider();
        await Worker(database, db, provider, new Controls { Pause = 6 }).HandleAsync(job, Ct);
        Assert.Equal(JobDisposition.ReissueRequired, job.Disposition);
        Assert.Empty(provider.Sent);
        Assert.False(await db.MailDispatchReceipts.AnyAsync(Ct));
    }

    [Theory]
    [InlineData(2, null, ReportFormats.Both)]
    [InlineData(2, -1L, ReportFormats.Both)]
    [InlineData(2, 5L, null)]
    [InlineData(2, 5L, ReportFormats.None)]
    [InlineData(2, 5L, (ReportFormats)4)]
    [InlineData(1, 5L, ReportFormats.Both)]
    [InlineData(3, 5L, ReportFormats.Pdf)]
    public async Task InvalidFormatBindingsAreQuarantined(int version, long? revision, ReportFormats? formats)
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var job = await QueueAsync(db, formats, revision, version);
        var provider = new Provider();
        await Assert.ThrowsAsync<LegacyReportPayloadException>(() =>
            Worker(database, db, provider, new Controls()).HandleAsync(job, Ct));
        Assert.Empty(provider.Sent);
    }
}
