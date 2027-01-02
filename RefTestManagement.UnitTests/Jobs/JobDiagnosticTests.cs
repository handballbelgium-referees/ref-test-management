using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the persisted decision, independently of the worker's tracked copy.</summary>
public sealed class JobDiagnosticTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BulkStartupRetirementWritesTheExactReportCodeOnce()
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        db.Jobs.Add(Job.Create(JobType.ReportEmail, "{}"));
        await db.SaveChangesAsync(Cancellation);
        var baseline = SettingsBaseline.Default with
        {
            Values = SettingsBaseline.Default.Values with
            {
                Features = FeatureSelection.Defaults.With(SettingId.FeatureDispatchReports, false)
            }
        };
        var factory = new SettingsTestFactory(() => database.CreateContext());
        await using var services = new ServiceCollection()
            .AddSingleton<IDbContextFactory<RefTestManagementContext>>(factory)
            .AddSingleton<ISettingsStore>(new EfSettingsStore(factory, baseline))
            .AddScoped<ISettingsReader, EffectiveSettingsReader>().BuildServiceProvider();
        var startup = new SettingsStartup(services.GetRequiredService<IServiceScopeFactory>(), HostingMode.Worker);
        await startup.InitializeAsync(Cancellation);
        await startup.InitializeAsync(Cancellation);
        var stored = await ReadAsync(db);
        Assert.Equal(JobDiagnosticCode.ReportReissueRequired, stored.ErrorMessage);
        Assert.Equal(JobStatus.Cancelled, stored.Status);
        Assert.Equal(JobDisposition.ReissueRequired, stored.Disposition);
        Assert.Empty(stored.Payload);
        Assert.Equal(2, stored.Version);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NewerDecisionWinsWithoutLoggingTheStaleFailure(bool cancel)
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var job = await ClaimAsync(db);
        using var capture = new DiagnosticCapture();
        await ProcessAsync(db, job, capture, async () =>
        {
            await using var other = database.CreateContext();
            if (cancel)
            {
                var current = await other.Jobs.SingleAsync(Cancellation);
                current.Cancel(JobDiagnosticCode.DeliveryObsolete);
                await other.SaveChangesAsync(Cancellation);
            }
            else
            {
                await other.Jobs.ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Version, x => x.Version + 1)
                    .SetProperty(x => x.LockedUntil, DateTime.UtcNow.AddHours(1)), Cancellation);
            }
            throw new TimeoutException(DiagnosticCapture.Mailbox);
        });
        var winner = await ReadAsync(db);
        Assert.Equal(cancel ? JobStatus.Cancelled : JobStatus.Processing, winner.Status);
        Assert.Equal(cancel ? JobDiagnosticCode.DeliveryObsolete : null, winner.ErrorMessage);
        Assert.Equal(0, winner.Attempts);
        AssertSummary(capture, JobDiagnosticCode.JobSuperseded, "Superseded");
        Assert.DoesNotContain(capture.Entries, x => x.Rendered.Contains(JobDiagnosticCode.DependencyTimeout));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnconfirmedWriteIsNotASecondAttemptOrASuccess(bool handlerFails)
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var job = await ClaimAsync(db);
        using var capture = new DiagnosticCapture();
        var calls = 0;
        var saves = 0;
        db.SavingChanges += (_, _) =>
        {
            saves++;
            throw new InvalidOperationException(DiagnosticCapture.Marker);
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => ProcessAsync(db, job, capture, () =>
        {
            calls++;
            return handlerFails ? Task.FromException(new TimeoutException(DiagnosticCapture.Marker)) : Task.CompletedTask;
        }));
        Assert.Equal(1, calls);
        Assert.Equal(1, saves);
        var stored = await ReadAsync(db);
        Assert.Equal(JobStatus.Processing, stored.Status);
        Assert.Equal(0, stored.Attempts);
        Assert.Null(stored.ErrorMessage);
        AssertSummary(capture, JobDiagnosticCode.WriteUnconfirmed, "Unconfirmed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SinkFailureCannotReplayOrLoseTheOutcome(bool fails)
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var job = await ClaimAsync(db);
        var calls = 0;
        var saves = 0;
        db.SavingChanges += (_, _) => saves++;
        await ProcessAsync(db, job, new BrokenLogger(), () =>
        {
            calls++;
            return fails ? Task.FromException(new UnreadableFailure()) : Task.CompletedTask;
        });
        Assert.Equal(1, calls);
        Assert.Equal(1, saves);
        var stored = await ReadAsync(db);
        Assert.Equal(fails ? JobStatus.Pending : JobStatus.Completed, stored.Status);
        Assert.Equal(fails ? JobDiagnosticCode.JobFailed : null, stored.ErrorMessage);
        Assert.Equal(fails ? 1 : 0, stored.Attempts);
    }

    [Fact]
    public async Task EachAttemptPreservesItsOwnReferenceAcrossHandlerCleanup()
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var job = await ClaimAsync(db);
        var references = new HashSet<string>();
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            using var capture = new DiagnosticCapture();
            string? reference = null;
            var execution = new JobExecutionContext();
            await ProcessAsync(db, job, capture, async () =>
            {
                await Task.Yield();
                Assert.Equal(job.Id, execution.CurrentJobId);
                reference = DiagnosticReference.Current.Value;
                throw new TimeoutException(DiagnosticCapture.Mailbox);
            }, execution);
            Assert.Null(execution.CurrentJobId);
            Assert.NotNull(reference);
            Assert.True(references.Add(reference));
            Assert.NotEqual(reference, DiagnosticReference.Current.Value);
            AssertSummary(capture, JobDiagnosticCode.DependencyTimeout, "RetryPending");
            var summary = Summary(capture);
            Assert.Equal(reference, summary.Fields["Reference"]);
            Assert.Equal(attempt, summary.Fields["Attempt"]);
            Assert.DoesNotContain(capture.Entries, e => e.Rendered.Contains(job.Id.ToString()));
            job = await ReadAsync(db);
            Assert.Equal(attempt, job.Attempts);
            Assert.Equal(JobDiagnosticCode.DependencyTimeout, job.ErrorMessage);
            if (attempt == 1)
                job.MarkAsProcessing(TimeSpan.FromMinutes(5), DateTime.UtcNow.AddHours(1));
        }
    }

    private static DiagnosticCapture.Entry Summary(DiagnosticCapture capture) =>
        Assert.Single(capture.Entries, e => e.Id.Id is >= 93801 and <= 93807);

    private static void AssertSummary(DiagnosticCapture capture, string code, string outcome)
    {
        Assert.False(capture.Leaked);
        var entry = Summary(capture);
        Assert.Equal(code, entry.Fields["Code"]);
        Assert.Equal(outcome, entry.Fields["Outcome"]);
        Assert.Null(entry.Exception);
    }

    private static async Task<Job> ClaimAsync(RefTestManagementContext db)
    {
        var job = Job.Create(JobType.InvitationEmail, "{}");
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Cancellation);
        return job;
    }

    private static Task<Job> ReadAsync(RefTestManagementContext db)
    {
        db.ChangeTracker.Clear();
        return db.Jobs.SingleAsync(Cancellation);
    }

    private static async Task ProcessAsync(RefTestManagementContext db, Job job, ILogger logger, Func<Task> work,
        JobExecutionContext? execution = null)
    {
        await using var services = new ServiceCollection()
            .AddSingleton(execution ?? new JobExecutionContext())
            .AddKeyedSingleton<IJobHandler>(job.JobType, new Handler(work)).BuildServiceProvider();
        var queue = new EfJobQueueStore(db, NullLogger<EfJobQueueStore>.Instance);
        await BackgroundJobService.ProcessJobAsync(job, services, queue, logger, 3, Cancellation);
    }

    private sealed class Handler(Func<Task> work) : IJobHandler
    {
        public Task HandleAsync(Job job, CancellationToken cancellationToken) => work();
    }

    private sealed class UnreadableFailure : Exception
    {
        public override string Message => throw new InvalidOperationException();
    }

    private sealed class BrokenLogger : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => throw new InvalidOperationException(DiagnosticCapture.Marker);
    }
}
