using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureDispatchTests : TimeProvider
{
    private static readonly DateTime Now = new(2031, 3, 5, 12, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public override DateTimeOffset GetUtcNow() => Now;

    [Fact]
    public async Task EveryJobTypeHasAnExplicitDispatchOrProtectedClassification()
    {
        var optional = new Dictionary<JobType, SettingId>
        {
            [JobType.InvitationEmail] = SettingId.FeatureDispatchInvitations,
            [JobType.ResultEmail] = SettingId.FeatureDispatchResults,
            [JobType.ReportEmail] = SettingId.FeatureDispatchReports,
            [JobType.ApprovalNotificationEmail] = SettingId.FeatureDispatchApproverNotices,
            [JobType.ApprovalDecisionEmail] = SettingId.FeatureDispatchDecisionNotices
        };
        JobType[] essential = [JobType.RefTestExpiration, JobType.PersonalDataExportChallengeEmail,
            JobType.PersonalDataExportDeliveryEmail, JobType.PrivacyWithdrawalChallengeEmail, JobType.PrivacyWithdrawalBatch];
        Assert.Equal(Enum.GetValues<JobType>().Order(), optional.Keys.Concat(essential).Order());
        Assert.Throws<ArgumentOutOfRangeException>(() => FeatureDispatchPolicy.DispatchSetting((JobType)999));
        var store = new LiveStore { Outage = true };
        var access = FeatureCreationTests.Access(store);
        foreach (var type in essential)
        {
            Assert.Null(FeatureDispatchPolicy.DispatchSetting(type));
            Assert.True(await FeatureDispatchPolicy.AllowAsync(Job.Create(type, "{}"), access, Now, Ct));
        }
        Assert.Equal(0, store.Reads);
        Assert.Equal(optional.Keys.Order(), (await FeatureDispatchPolicy.PausedAsync(access, Ct)).Order());
        Assert.Equal(optional.Keys.Order(), (await FeatureDispatchPolicy.PausedAsync(null, Ct)).Order());
        foreach (var (type, setting) in optional)
        {
            Assert.Equal(setting, FeatureDispatchPolicy.DispatchSetting(type));
            var job = Job.Create(type, "{}", now: Now);
            job.MarkAsProcessing(TimeSpan.FromMinutes(5), Now);
            Assert.False(await FeatureDispatchPolicy.AllowAsync(job, access, Now, Ct));
            Assert.Equal(JobDisposition.Held, job.Disposition);
            Assert.Equal(Now.AddMinutes(1), job.HeldUntil);
            Assert.Equal(Now, job.ExecuteAfter);
            Assert.Equal(0, job.Attempts);
        }
    }

    [Theory]
    [InlineData(JobType.InvitationEmail)]
    [InlineData(JobType.ApprovalNotificationEmail)]
    [InlineData(JobType.ApprovalDecisionEmail)]
    [InlineData(JobType.ResultEmail)]
    [InlineData(JobType.ReportEmail)]
    public async Task PauseAfterRenderingReadsAgainBeforeHandoff(JobType type)
    {
        var store = new LiveStore();
        var access = FeatureCreationTests.Access(store);
        var job = Job.Create(type, "{}", now: Now);
        job.MarkAsProcessing(TimeSpan.FromMinutes(5), Now);
        Assert.True(await FeatureDispatchPolicy.AllowAsync(job, access, Now, Ct));
        store.Features = store.Features.With(FeatureDispatchPolicy.DispatchSetting(type)!.Value, false);
        Assert.Equal([type], await FeatureDispatchPolicy.PausedAsync(access, Ct));
        Assert.False(await FeatureDispatchPolicy.AllowAsync(job, access, Now, Ct));
        var report = type == JobType.ReportEmail;
        Assert.Equal(report ? JobStatus.Cancelled : JobStatus.Pending, job.Status);
        Assert.Equal(report ? JobDisposition.ReissueRequired : JobDisposition.Held, job.Disposition);
        Assert.Equal(0, job.Attempts);
        Assert.Null(job.LockedUntil);
    }

    [Fact]
    public async Task APreUpgradeReportCannotSurviveAPauseBetweenPolls()
    {
        var job = Job.Create(JobType.ReportEmail, "{}", now: Now);
        job.MarkAsProcessing(TimeSpan.FromMinutes(5), Now);
        var access = FeatureCreationTests.Access(new LiveStore { PauseRevision = 1 });
        Assert.False(await FeatureDispatchPolicy.AllowAsync(job, access, Now, Ct));
        Assert.Equal(JobDisposition.ReissueRequired, job.Disposition);
        Assert.Empty(job.Payload);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PausedBacklogCannotCrowdOutProtectedWorkOrResultRecovery(bool outage)
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var store = new LiveStore
        {
            Outage = outage,
            Features = FeatureSelection.Defaults.With(SettingId.FeatureDispatchInvitations, false)
                .With(SettingId.FeatureDispatchResults, false)
        };
        for (var index = 0; index < 6; index++)
            db.Jobs.Add(Job.Create(JobType.InvitationEmail, "{}", now: Now.AddMinutes(index - 10)));
        db.Jobs.AddRange(Job.Create(JobType.RefTestExpiration, "{}", now: Now),
            Job.Create(JobType.PrivacyWithdrawalBatch, "{}", now: Now),
            Job.Create(JobType.ResultEmail, "{}", now: Now));
        await db.SaveChangesAsync(Ct);

        var observed = new List<JobType>();
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(this);
        services.AddScoped(_ => database.CreateContext());
        services.AddScoped(_ => FeatureCreationTests.Access(store));
        services.AddScoped<IJobQueueStore>(sp => new EfJobQueueStore(
            sp.GetRequiredService<RefTestManagementContext>(), NullLogger<EfJobQueueStore>.Instance, this));
        services.AddScoped<IPersonalDataExportRequestCleanup, EfPersonalDataExportRequestCleanup>();
        foreach (var type in Enum.GetValues<JobType>())
            services.AddKeyedScoped<IJobHandler>(type, (sp, _) =>
                new Probe(sp.GetRequiredService<FeatureAccess>(), observed));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        using var worker = new BackgroundJobService(provider, NullLogger<BackgroundJobService>.Instance,
            new BackgroundJobConfiguration { BatchSize = 2 });
        await worker.ProcessJobsAsync(Ct);

        Assert.Equal(2, observed.Count);
        Assert.Contains(JobType.PrivacyWithdrawalBatch, observed);
        Assert.Contains(JobType.RefTestExpiration, observed);
        Assert.Equal(2, await db.Jobs.CountAsync(j => j.JobType == JobType.InvitationEmail &&
            j.Disposition == JobDisposition.Held, Ct));
        Assert.True(await db.Jobs.AnyAsync(j => j.JobType == JobType.ResultEmail && j.Status == JobStatus.Completed, Ct));
        Assert.False(await db.Jobs.AnyAsync(j => j.Attempts != 0, Ct));

        // Resume before the next maintenance time. Due order and the ordinary batch limit still apply.
        store.Features = FeatureSelection.Defaults;
        store.Outage = false;
        observed.Clear();
        await worker.ProcessJobsAsync(Ct);
        Assert.Equal([JobType.InvitationEmail, JobType.InvitationEmail], observed);
        Assert.False(await db.Jobs.AnyAsync(j => j.Disposition == JobDisposition.Held, Ct));
        Assert.Equal(4, await db.Jobs.CountAsync(j => j.Status == JobStatus.Pending, Ct));
    }

    private sealed class Probe(FeatureAccess access, List<JobType> observed) : IJobHandler
    {
        public async Task HandleAsync(Job job, CancellationToken cancellationToken)
        {
            // Stand in for a result planning operation, which has no provider handoff.
            if (job.JobType == JobType.ResultEmail)
                return;
            if (await FeatureDispatchPolicy.AllowAsync(job, access, Now, cancellationToken))
                observed.Add(job.JobType);
        }
    }

    private sealed class LiveStore : ISettingsStore
    {
        public bool Outage { get; set; }
        public FeatureSelection Features { get; set; } = FeatureSelection.Defaults;
        public long PauseRevision { get; init; }
        public int Reads { get; private set; }
        public async Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            Reads++;
            if (Outage) throw new InvalidOperationException();
            var current = await FeatureCreationTests.Reader(SettingsBaseline.Default.Values with { Features = Features })
                .ReadAsync(ct);
            return current with { LastReportPauseRevision = PauseRevision };
        }

        public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
