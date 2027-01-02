using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Covers <c>BackgroundJobService.ProcessJobAsync</c>: what the queue does with a job once a
/// handler has had its turn.
/// </summary>
/// <remarks>
/// This is the failure policy, and until the handlers were split out behind
/// <see cref="IJobHandler"/> it could only be reached by sending a real email. Now a test can
/// register a handler that throws exactly what it wants to ask about, which is the point of the
/// refactor: the branch that decides retry-versus-give-up is the branch most likely to strand a
/// job or spam a participant, and it was the one branch with no coverage.
/// </remarks>
public class BackgroundJobProcessingTests
{
    private const int MaxAttempts = 3;

    private sealed class LeaseContextFactory(SqliteTestDatabase database) : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => database.CreateContext();
    }

    [Theory]
    [InlineData(ResultDeliveryStatus.Queued, ResultDeliveryStatus.Canceled)]
    [InlineData(ResultDeliveryStatus.InFlight, ResultDeliveryStatus.Reconciliation)]
    [InlineData(ResultDeliveryStatus.Reconciliation, ResultDeliveryStatus.Reconciliation)]
    [InlineData(ResultDeliveryStatus.Accepted, ResultDeliveryStatus.Accepted)]
    public async Task ExpiredResultLeaseLogsTheCommittedHandoffOutcomeOnce(
        ResultDeliveryStatus before, ResultDeliveryStatus after)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var started = DateTime.UtcNow.AddMinutes(-10);
        var intent = new ResultDeliveryIntent(Guid.NewGuid(), Guid.NewGuid(), PublicationContent.Score, started, started);
        if (before != ResultDeliveryStatus.Queued)
            intent.StartDispatch(started);
        if (before == ResultDeliveryStatus.Accepted)
            intent.Accept(started);
        if (before == ResultDeliveryStatus.Reconciliation)
            intent.MarkForReconciliation(started);
        var job = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(ResultEmailPayloadFactory.For(intent)),
            now: started, refTestId: intent.RefTestId);
        job.MarkAsProcessing(TimeSpan.FromMinutes(5), started);
        db.ResultDeliveryIntents.Add(intent);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        using var capture = new DiagnosticCapture();
        using var loggers = LoggerFactory.Create(builder => builder.AddProvider(capture));
        var queue = new EfJobQueueStore(db, loggers.CreateLogger<EfJobQueueStore>());
        var failed = await BackgroundJobService.FailExpiredFinalAttemptJobsAsync(
            queue, new EfPersonalDataExportRequestCleanup(db), capture, 1, 10, ct,
            factory: new LeaseContextFactory(database));

        Assert.Equal(1, failed);
        await using var verification = database.CreateContext();
        var storedJob = await verification.Jobs.SingleAsync(ct);
        var storedIntent = await verification.ResultDeliveryIntents.SingleAsync(ct);
        var uncertain = after == ResultDeliveryStatus.Reconciliation;
        var code = uncertain ? JobDiagnosticCode.DispatchUncertain : JobDiagnosticCode.LeaseExhausted;
        Assert.Equal(JobStatus.Failed, storedJob.Status);
        Assert.Equal(code, storedJob.ErrorMessage);
        Assert.Equal(after, storedIntent.Status);
        Assert.Equal(intent.AcceptedAtUtc, storedIntent.AcceptedAtUtc);
        Assert.False(capture.Leaked);
        var entry = Assert.Single(capture.Entries);
        Assert.Null(entry.Exception);
        Assert.Equal(code, entry.Fields["Code"]);
        Assert.Equal(uncertain ? "ReviewRequired" : "Terminal", entry.Fields["Outcome"]);
        Assert.Equal("ResultEmail", entry.Fields["Kind"]);
    }

    [Fact]
    public async Task WorkerPinsBothStartupValuesEvenWhenConstructedBeforeReadiness()
    {
        var reads = 0;
        var services = new ServiceCollection();
        services.AddSingleton(sp => new SettingsStartup(sp.GetRequiredService<IServiceScopeFactory>(), HostingMode.Worker));
        services.AddScoped<ISettingsReader>(_ => new StartupReader(++reads));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        var deployment = new BackgroundJobConfiguration { PollingIntervalSeconds = 13, BatchSize = 14 };
        using var worker = new BackgroundJobService(provider, NullLogger<BackgroundJobService>.Instance, deployment);
        var startup = provider.GetRequiredService<SettingsStartup>();
        Assert.Equal(0, reads);
        Assert.Throws<InvalidOperationException>(() => worker.ActiveBatchSize);

        await startup.InitializeAsync(TestContext.Current.CancellationToken);
        await startup.InitializeAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, reads);
        Assert.Equal(21, worker.ActiveBatchSize);
        Assert.Equal(TimeSpan.FromSeconds(4), worker.ActivePollingInterval);
        Assert.Equal(14, deployment.BatchSize);
        Assert.Equal(13, deployment.PollingIntervalSeconds);

        await using var scope = provider.CreateAsyncScope();
        var newer = await scope.ServiceProvider.GetRequiredService<ISettingsReader>()
            .ReadAsync(TestContext.Current.CancellationToken);
        Assert.Equal(22, newer.Values.BatchSize);
        Assert.Equal(21, worker.ActiveBatchSize);
        Assert.Equal(TimeSpan.FromSeconds(4), worker.ActivePollingInterval);
    }

    [Fact]
    public async Task EditBetweenTwoJobsInOnePollOnlyChangesTheNextJob()
    {
        using var database = SqliteTestDatabase.Create();
        var ct = TestContext.Current.CancellationToken;
        await using var db = database.CreateContext();
        db.Jobs.AddRange(Job.Create(JobType.InvitationEmail, "{}"), Job.Create(JobType.InvitationEmail, "{}"));
        await db.SaveChangesAsync(ct);

        var revision = 1;
        var seen = new List<long>();
        var services = new ServiceCollection();
        services.AddScoped(_ => database.CreateContext());
        services.AddScoped<IJobQueueStore>(sp => new EfJobQueueStore(
            sp.GetRequiredService<RefTestManagementContext>(), NullLogger<EfJobQueueStore>.Instance));
        services.AddScoped<IPersonalDataExportRequestCleanup, EfPersonalDataExportRequestCleanup>();
        services.AddScoped<ISettingsReader>(_ => new StartupReader(revision));
        services.AddScoped(_ => FeatureCreationTests.Access());
        services.AddKeyedScoped<IJobHandler>(JobType.InvitationEmail, (sp, _) => new StubHandler(async job =>
        {
            var reader = sp.GetRequiredService<ISettingsReader>();
            seen.Add((await reader.ReadAsync(ct)).Revision);
            revision++;
            Assert.Same(reader, sp.GetRequiredService<ISettingsReader>());
            Assert.Same(job, await sp.GetRequiredService<RefTestManagementContext>().Jobs.FindAsync([job.Id], ct));
        }));
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        using var worker = new BackgroundJobService(provider, NullLogger<BackgroundJobService>.Instance);
        await worker.ProcessJobsAsync(ct);

        Assert.Equal([1L, 2L], seen);
        Assert.Equal(2, await db.Jobs.AsNoTracking().CountAsync(j => j.Status == JobStatus.Completed, ct));
    }

    private sealed class StartupReader(int revision) : ISettingsReader
    {
        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) => Task.FromResult(
            SettingsResolver.Resolve(SettingsBaseline.Default, revision,
                System.Collections.Immutable.ImmutableDictionary<SettingId, SettingValue>.Empty
                    .Add(SettingId.BatchSize, new SettingValue(20 + revision))
                    .Add(SettingId.PollingIntervalSeconds, new SettingValue(3 + revision))));
    }

    /// <summary>A handler that does whatever the test tells it to.</summary>
    private sealed class StubHandler(Func<Job, Task> behaviour) : IJobHandler
    {
        public bool WasCalled { get; private set; }

        public Task HandleAsync(Job job, CancellationToken cancellationToken)
        {
            WasCalled = true;
            return behaviour(job);
        }
    }

    private static IServiceProvider ProviderFor(JobType jobType, IJobHandler handler)
    {
        var services = new ServiceCollection();
        services.AddKeyedSingleton(jobType, handler);
        return services.BuildServiceProvider();
    }

    private static IServiceProvider ProviderWithNoHandlers() =>
        new ServiceCollection().BuildServiceProvider();

    /// <summary>
    /// Seeds a job that has already been claimed, which is the only state ProcessJobAsync is ever
    /// handed one in.
    /// </summary>
    private static async Task<Guid> SeedClaimedJobAsync(
        SqliteTestDatabase database,
        JobType jobType = JobType.InvitationEmail)
    {
        await using var context = database.CreateContext();
        var job = Job.Create(jobType, "{}");
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        context.Jobs.Add(job);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return job.Id;
    }

    private static async Task<Job> RunAsync(
        SqliteTestDatabase database,
        Guid jobId,
        IServiceProvider serviceProvider)
    {
        await using var context = database.CreateContext();
        var job = await context.Jobs.FindAsync([jobId], TestContext.Current.CancellationToken);
        var queueStore = new EfJobQueueStore(context, NullLogger<EfJobQueueStore>.Instance);

        await BackgroundJobService.ProcessJobAsync(
            job!,
            serviceProvider,
            queueStore,
            NullLogger.Instance,
            MaxAttempts,
            TestContext.Current.CancellationToken);

        await using var verificationContext = database.CreateContext();
        return (await verificationContext.Jobs.FindAsync([jobId], TestContext.Current.CancellationToken))!;
    }

    [Fact]
    public async Task TheRunningJobIsVisibleToItsSideEffectsOnlyWhileItsHandlerRuns()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database);
        var jobExecution = new JobExecutionContext();
        Guid? seenByHandler = null;
        var services = new ServiceCollection();
        services.AddKeyedSingleton<IJobHandler>(JobType.InvitationEmail,
            new StubHandler(_ =>
            {
                seenByHandler = jobExecution.CurrentJobId;
                throw new InvalidOperationException("SMTP timed out");
            }));
        services.AddSingleton(jobExecution);

        await RunAsync(database, jobId, services.BuildServiceProvider());

        Assert.Equal(jobId, seenByHandler);
        Assert.Null(jobExecution.CurrentJobId);
    }

    [Fact]
    public async Task DeferralReleasesTheSameClaimWithoutSpendingAnAttempt()
    {
        using var database = SqliteTestDatabase.Create();
        var id = await SeedClaimedJobAsync(database);
        var dispatch = new DateTime(2030, 2, 1, 8, 0, 0, DateTimeKind.Utc);
        var handler = new StubHandler(job =>
        {
            job.DeferUntil(dispatch);
            return Task.CompletedTask;
        });

        var stored = await RunAsync(database, id, ProviderFor(JobType.InvitationEmail, handler));

        Assert.Equal(id, stored.Id);
        Assert.Equal(JobStatus.Pending, stored.Status);
        Assert.Equal(dispatch, stored.ExecuteAfter);
        Assert.Equal(0, stored.Attempts);
        Assert.Null(stored.CompletedAt);
        Assert.Null(stored.LockedUntil);
        Assert.Null(stored.ErrorMessage);
    }

    [Fact]
    public async Task CancellationByAnotherContextDuringHandlingWinsOverWorkerCompletion()
    {
        using var database = SqliteTestDatabase.Create();
        var id = await SeedClaimedJobAsync(database);
        var handler = new StubHandler(async _ =>
        {
            var ct = TestContext.Current.CancellationToken;
            await using var other = database.CreateContext();
            var current = await other.Jobs.SingleAsync(ct);
            current.Cancel("Cancelled");
            await other.SaveChangesAsync(ct);
        });

        var stored = await RunAsync(database, id, ProviderFor(JobType.InvitationEmail, handler));
        Assert.Equal(JobStatus.Cancelled, stored.Status);
        Assert.Empty(stored.Payload);
        Assert.Equal(0, stored.Attempts);
    }

    [Fact]
    public async Task AHandlerThatReturnsMarksTheJobCompleted()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database);
        var handler = new StubHandler(_ => Task.CompletedTask);

        var job = await RunAsync(database, jobId, ProviderFor(JobType.InvitationEmail, handler));

        Assert.True(handler.WasCalled);
        Assert.Equal(JobStatus.Completed, job.Status);
        Assert.NotNull(job.CompletedAt);
        Assert.Null(job.LockedUntil);
    }

    /// <summary>
    /// The retry path. A transient failure must return the job to Pending with its lock released,
    /// or the next poll will skip it until the lease expires.
    /// </summary>
    [Fact]
    public async Task ATransientFailureReturnsTheJobToThePendingQueue()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database);
        var handler = new StubHandler(_ => throw new InvalidOperationException("SMTP timed out"));

        var job = await RunAsync(database, jobId, ProviderFor(JobType.InvitationEmail, handler));

        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(1, job.Attempts);
        Assert.Null(job.LockedUntil);
        Assert.Equal(JobDiagnosticCode.JobFailed, job.ErrorMessage);
    }

    [Fact]
    public async Task HostShutdownLeavesTheJobProcessingWithoutUsingAnAttempt()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database);
        using var shutdown = new CancellationTokenSource();
        var handler = new StubHandler(async _ =>
        {
            await shutdown.CancelAsync();
            shutdown.Token.ThrowIfCancellationRequested();
        });

        await using (var context = database.CreateContext())
        {
            var job = await context.Jobs.FindAsync([jobId], TestContext.Current.CancellationToken);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => BackgroundJobService.ProcessJobAsync(
                job!,
                ProviderFor(JobType.InvitationEmail, handler),
                new EfJobQueueStore(context, NullLogger<EfJobQueueStore>.Instance),
                NullLogger.Instance,
                MaxAttempts,
                shutdown.Token));
        }

        await using var verification = database.CreateContext();
        var stored = await verification.Jobs.FindAsync([jobId], TestContext.Current.CancellationToken);
        Assert.Equal(JobStatus.Processing, stored!.Status);
        Assert.Equal(0, stored.Attempts);
    }

    /// <summary>
    /// A handler exception must never escape. If it did, the polling loop would abandon the rest of
    /// the batch and the job would be stranded at Processing until its lease ran out.
    /// </summary>
    [Fact]
    public async Task AHandlerExceptionDoesNotEscapeToTheCaller()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database);
        var handler = new StubHandler(_ => throw new InvalidOperationException("boom"));

        var job = await RunAsync(database, jobId, ProviderFor(JobType.InvitationEmail, handler));

        Assert.NotEqual(JobStatus.Processing, job.Status);
    }

    [Fact]
    public async Task RepeatedFailuresStopAtTheAttemptLimit()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database);
        var provider = ProviderFor(
            JobType.InvitationEmail,
            new StubHandler(_ => throw new InvalidOperationException("still broken")));

        Job job = null!;
        for (var attempt = 0; attempt < MaxAttempts; attempt++)
        {
            // Re-claim between passes the way the polling loop would.
            await using (var context = database.CreateContext())
            {
                var pending = await context.Jobs.FindAsync([jobId], TestContext.Current.CancellationToken);
                if (pending!.Status == JobStatus.Pending)
                {
                    pending.MarkAsProcessing(TimeSpan.FromMinutes(5));
                    await context.SaveChangesAsync(TestContext.Current.CancellationToken);
                }
            }

            job = await RunAsync(database, jobId, provider);
        }

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(MaxAttempts, job.Attempts);
        Assert.NotNull(job.CompletedAt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExpiredFinalAttemptLeaseFailsAndClearsExportRequestAsUnknown(bool handedOff)
    {
        using var database = SqliteTestDatabase.Create();
        var now = DateTime.UtcNow;
        var key = new string('K', 43);
        var request = PersonalDataExportRequest.Create(
            "ada@example.org",
            key,
            $"protected:{key}",
            now.AddMinutes(-1),
            now.AddHours(1));
        Assert.True(request.TryConfirm(key, now));
        if (handedOff)
            Assert.True(request.TryStartPersonalDataExportDelivery(now.AddHours(-2), TimeSpan.FromMinutes(5), false));
        var payload = JsonSerializer.Serialize(
            new PersonalDataExportDeliveryEmailPayload(request.Id),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var job = Job.Create(JobType.PersonalDataExportDeliveryEmail, payload);
        job.MarkAsProcessing(TimeSpan.FromMinutes(-1));

        await using (var seed = database.CreateContext())
        {
            seed.PersonalDataExportRequests.Add(request);
            seed.Jobs.Add(job);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        PersonalDataExportRequest finalizedRequest;
        await using (var context = database.CreateContext())
        {
            var jobQueueStore = new EfJobQueueStore(context, NullLogger<EfJobQueueStore>.Instance);
            var exportRequestCleanup = new EfPersonalDataExportRequestCleanup(context);
            var reclaimed = await jobQueueStore.ClaimJobAsync(
                job.Id,
                maxAttempts: 1,
                TimeSpan.FromMinutes(5),
                TestContext.Current.CancellationToken);
            Assert.Null(reclaimed);

            var failed = await BackgroundJobService.FailExpiredFinalAttemptJobsAsync(
                jobQueueStore,
                exportRequestCleanup,
                NullLogger.Instance,
                maxAttempts: 1,
                batchSize: 10,
                TestContext.Current.CancellationToken);
            Assert.Equal(1, failed);
            finalizedRequest = await context.PersonalDataExportRequests.SingleAsync(
                candidate => candidate.Id == request.Id,
                TestContext.Current.CancellationToken);
        }

        await using var verification = database.CreateContext();
        var failedJob = await verification.Jobs.SingleAsync(
            candidate => candidate.Id == job.Id,
            TestContext.Current.CancellationToken);
        var clearedRequest = await verification.PersonalDataExportRequests.SingleAsync(
            candidate => candidate.Id == request.Id,
            TestContext.Current.CancellationToken);
        Assert.Equal(JobStatus.Failed, failedJob.Status);
        Assert.Equal(1, failedJob.Attempts);
        Assert.NotNull(failedJob.CompletedAt);
        Assert.Equal(handedOff ? JobDiagnosticCode.DispatchUncertain : JobDiagnosticCode.LeaseExhausted,
            failedJob.ErrorMessage);
        Assert.DoesNotContain("ada@example.org", failedJob.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, clearedRequest.Email);
        Assert.Null(clearedRequest.KeyHash);
        Assert.Null(clearedRequest.ProtectedDeliveryKey);
        var terminalFailure = Assert.IsType<PersonalDataExportDeliveryFailedEvent>(
            Assert.Single(finalizedRequest.DomainEvents.OfType<PersonalDataExportDeliveryFailedEvent>()));
        Assert.Equal(PersonalDataExportDeliveryFailureCode.DeliveryOutcomeUnknown, terminalFailure.FailureCode);
    }

    [Theory]
    [InlineData(JobStatus.Pending)]
    [InlineData(JobStatus.Processing)]
    public async Task ExpiredFinalAttemptLeasePreservesRequestUntilActiveDuplicateFinishes(
        JobStatus duplicateStatus)
    {
        using var database = SqliteTestDatabase.Create();
        var now = DateTime.UtcNow;
        var key = new string('K', 43);
        var request = PersonalDataExportRequest.Create(
            "ada@example.org",
            key,
            $"protected:{key}",
            now.AddMinutes(-1),
            now.AddHours(1));
        Assert.True(request.TryConfirm(key, now));
        var payload = JsonSerializer.Serialize(
            new PersonalDataExportDeliveryEmailPayload(request.Id),
            new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        var expiredJob = Job.Create(JobType.PersonalDataExportDeliveryEmail, payload);
        expiredJob.MarkAsProcessing(TimeSpan.FromMinutes(-1));
        var duplicateJob = Job.Create(JobType.PersonalDataExportDeliveryEmail, payload);
        if (duplicateStatus == JobStatus.Processing)
            duplicateJob.MarkAsProcessing(TimeSpan.FromMinutes(5));

        await using (var seed = database.CreateContext())
        {
            seed.PersonalDataExportRequests.Add(request);
            seed.Jobs.AddRange(expiredJob, duplicateJob);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using (var context = database.CreateContext())
        {
            var jobQueueStore = new EfJobQueueStore(context, NullLogger<EfJobQueueStore>.Instance);
            var failed = await BackgroundJobService.FailExpiredFinalAttemptJobsAsync(
                jobQueueStore,
                new EfPersonalDataExportRequestCleanup(context),
                NullLogger.Instance,
                maxAttempts: 1,
                batchSize: 10,
                TestContext.Current.CancellationToken);
            Assert.Equal(1, failed);
        }

        await using (var verification = database.CreateContext())
        {
            var preserved = await verification.PersonalDataExportRequests.SingleAsync(
                candidate => candidate.Id == request.Id,
                TestContext.Current.CancellationToken);
            var activeDuplicate = await verification.Jobs.SingleAsync(
                candidate => candidate.Id == duplicateJob.Id,
                TestContext.Current.CancellationToken);
            Assert.Equal(duplicateStatus, activeDuplicate.Status);
            Assert.Equal("ada@example.org", preserved.Email);
            Assert.NotNull(preserved.VerifiedAt);
            Assert.Empty(preserved.DomainEvents);
        }

        await using (var context = database.CreateContext())
        {
            var activeDuplicate = await context.Jobs.SingleAsync(
                candidate => candidate.Id == duplicateJob.Id,
                TestContext.Current.CancellationToken);
            if (activeDuplicate.Status == JobStatus.Pending)
                activeDuplicate.MarkAsProcessing(TimeSpan.FromMinutes(5));
            activeDuplicate.MarkAsFailed("Personal-data export delivery failed.", maxAttempts: 1);
            await context.SaveChangesAsync(TestContext.Current.CancellationToken);

            var trackedRequest = await context.PersonalDataExportRequests.SingleAsync(
                candidate => candidate.Id == request.Id,
                TestContext.Current.CancellationToken);
            var cleanup = new EfPersonalDataExportRequestCleanup(context);
            var cleared = await cleanup.ClearExpiredChallengesAsync(
                DateTime.UtcNow,
                TestContext.Current.CancellationToken);
            Assert.Equal(1, cleared);
            Assert.Equal(string.Empty, trackedRequest.Email);
            Assert.Null(trackedRequest.KeyHash);
            Assert.Null(trackedRequest.ProtectedDeliveryKey);
            var terminalFailure = Assert.IsType<PersonalDataExportDeliveryFailedEvent>(
                Assert.Single(trackedRequest.DomainEvents.OfType<PersonalDataExportDeliveryFailedEvent>()));
            Assert.Equal(PersonalDataExportDeliveryFailureCode.DeliveryOutcomeUnknown, terminalFailure.FailureCode);
            Assert.True(terminalFailure.IsTerminal);

            Assert.Equal(
                0,
                await cleanup.ClearExpiredChallengesAsync(
                    DateTime.UtcNow,
                    TestContext.Current.CancellationToken));
            Assert.Single(trackedRequest.DomainEvents.OfType<PersonalDataExportDeliveryFailedEvent>());
        }
    }

    [Fact]
    public async Task RecheckBeforeExhaustingALeaseSeesAPauseAfterPollSelection()
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var ct = TestContext.Current.CancellationToken;
        var job = Job.Create(JobType.InvitationEmail, "{}", now: DateTime.UtcNow.AddHours(-2));
        job.MarkAsProcessing(TimeSpan.FromMinutes(5), DateTime.UtcNow.AddHours(-1));
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);

        var queue = new EfJobQueueStore(db, NullLogger<EfJobQueueStore>.Instance);
        var features = FeatureCreationTests.Access(SettingsBaseline.Default.Values with
        {
            Features = FeatureSelection.Defaults.With(SettingId.FeatureDispatchInvitations, false)
        });
        var failed = await BackgroundJobService.FailExpiredFinalAttemptJobsAsync(
            queue, new EfPersonalDataExportRequestCleanup(db), NullLogger.Instance, 1, 10, ct,
            pausedTypes: [], features: features);
        Assert.Equal(0, failed);
        var held = await db.Jobs.AsNoTracking().SingleAsync(ct);
        Assert.Equal(JobStatus.Pending, held.Status);
        Assert.Equal(JobDisposition.Held, held.Disposition);
        Assert.Equal(0, held.Attempts);
        Assert.Null(held.LockedUntil);
        Assert.NotNull(await queue.ClaimJobAsync(job.Id, 1, TimeSpan.FromMinutes(5), ct));
    }

    [Fact]
    public async Task ExpiredNonFinalLeaseRemainsEligibleForRetry()
    {
        using var database = SqliteTestDatabase.Create();
        var job = Job.Create(JobType.InvitationEmail, "{}");
        job.MarkAsProcessing(TimeSpan.FromMinutes(-1));

        await using (var seed = database.CreateContext())
        {
            seed.Jobs.Add(job);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var context = database.CreateContext();
        var jobQueueStore = new EfJobQueueStore(context, NullLogger<EfJobQueueStore>.Instance);
        var failed = await BackgroundJobService.FailExpiredFinalAttemptJobsAsync(
            jobQueueStore,
            new EfPersonalDataExportRequestCleanup(context),
            NullLogger.Instance,
            maxAttempts: 2,
            batchSize: 10,
            TestContext.Current.CancellationToken);
        Assert.Equal(0, failed);

        var reclaimed = await jobQueueStore.ClaimJobAsync(
            job.Id,
            maxAttempts: 2,
            TimeSpan.FromMinutes(5),
            TestContext.Current.CancellationToken);

        Assert.NotNull(reclaimed);
        Assert.Equal(JobStatus.Processing, reclaimed.Status);
        Assert.Equal(1, reclaimed.Attempts);
        Assert.True(reclaimed.LockedUntil > DateTime.UtcNow);
    }

    /// <summary>
    /// A payload that will not parse will not parse on the next pass either. Retrying it burns two
    /// more slots and two more log entries to reach the same answer.
    /// </summary>
    [Fact]
    public async Task AnUnreadablePayloadFailsPermanentlyOnTheFirstAttempt()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database);
        var handler = new StubHandler(job => throw new JobPayloadException($"Job {job.Id} has no payload"));

        var job = await RunAsync(database, jobId, ProviderFor(JobType.InvitationEmail, handler));

        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(1, job.Attempts);
        Assert.True(job.Attempts < MaxAttempts);
        Assert.Equal(JobDiagnosticCode.PayloadInvalid, job.ErrorMessage);
    }

    /// <summary>
    /// ErrorMessage is not reached by the erasure path, so an address that reaches it survives a
    /// deletion request. Third-party mail APIs put the recipient in their failure messages.
    /// </summary>
    [Fact]
    public async Task AnAddressInAFailureMessageIsNeverStored()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database);
        var handler = new StubHandler(
            _ => throw new InvalidOperationException("Rejected recipient jane.doe@example.com"));

        var job = await RunAsync(database, jobId, ProviderFor(JobType.InvitationEmail, handler));

        Assert.NotNull(job.ErrorMessage);
        Assert.DoesNotContain("jane.doe@example.com", job.ErrorMessage);
        Assert.Equal(JobDiagnosticCode.JobFailed, job.ErrorMessage);
    }

    [Fact]
    public async Task UnboundResultsAreQuarantinedAndRendererFailuresDoNotPersistMessageContent()
    {
        using var database = SqliteTestDatabase.Create();
        var unbound = await SeedClaimedJobAsync(database, JobType.ResultEmail);
        var quarantined = await RunAsync(database, unbound, ProviderFor(JobType.ResultEmail,
            new StubHandler(_ => throw new UnboundResultPayloadException())));
        Assert.Equal(JobStatus.Cancelled, quarantined.Status);
        Assert.Empty(quarantined.Payload);
        Assert.Equal(JobDiagnosticCode.ResultUnbound, quarantined.ErrorMessage);

        var rendering = await SeedClaimedJobAsync(database, JobType.ResultEmail);
        var retry = await RunAsync(database, rendering, ProviderFor(JobType.ResultEmail,
            new StubHandler(_ => throw new InvalidOperationException("private rendering content"))));
        Assert.Equal(JobStatus.Pending, retry.Status);
        Assert.Equal(JobDiagnosticCode.JobFailed, retry.ErrorMessage);
        Assert.DoesNotContain("private rendering content", retry.ErrorMessage!);
    }

    /// <summary>
    /// An absent registration is retryable. Only the operator event needs the known job kind.
    /// </summary>
    [Fact]
    public async Task MissingHandlerUsesADistinctRetryableCode()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database, JobType.ReportEmail);

        var job = await RunAsync(database, jobId, ProviderWithNoHandlers());

        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(JobDiagnosticCode.HandlerUnavailable, job.ErrorMessage);
        Assert.Equal(1, job.Attempts);
    }

    /// <summary>
    /// Handlers are resolved by key, so a handler registered for one type must not be reached by
    /// another. A mix-up here would send the wrong participant the wrong email.
    /// </summary>
    [Fact]
    public async Task AHandlerRegisteredForAnotherTypeIsNotInvoked()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database, JobType.ResultEmail);
        var handler = new StubHandler(_ => Task.CompletedTask);

        var job = await RunAsync(database, jobId, ProviderFor(JobType.InvitationEmail, handler));

        Assert.False(handler.WasCalled);
        Assert.NotEqual(JobStatus.Completed, job.Status);
    }

    /// <summary>
    /// A job cancelled while a worker was already holding it must stay cancelled. Returning it to
    /// Pending would leave a runnable job whose payload Cancel() has already cleared.
    /// </summary>
    [Fact]
    public async Task AJobCancelledMidFlightIsNotReturnedToTheQueue()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedClaimedJobAsync(database);

        await using (var cancelContext = database.CreateContext())
        {
            var toCancel = await cancelContext.Jobs.FindAsync([jobId], TestContext.Current.CancellationToken);
            toCancel!.Cancel("Participant withdrew consent");
            await cancelContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var handler = new StubHandler(_ => throw new InvalidOperationException("SMTP timed out"));
        var job = await RunAsync(database, jobId, ProviderFor(JobType.InvitationEmail, handler));

        Assert.Equal(JobStatus.Cancelled, job.Status);
        Assert.Equal(0, job.Attempts);
    }

    [Fact]
    public async Task APollingServiceLogsAFailedPassKeepsPollingAndStopsQuietly()
    {
        var service = new FlakyPollingService();

        await service.StartAsync(TestContext.Current.CancellationToken);
        await service.SecondPass.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await service.StopAsync(TestContext.Current.CancellationToken);

        Assert.Single(service.Failures);
        Assert.True(service.ExecuteTask!.IsCompletedSuccessfully);
    }

    private sealed class FlakyPollingService : PollingBackgroundService
    {
        private int _passes;

        public List<Exception> Failures { get; } = [];
        public TaskCompletionSource SecondPass { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override TimeSpan Interval => TimeSpan.FromMilliseconds(1);

        protected override Task RunOnceAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _passes) == 1)
                throw new InvalidOperationException("first pass fails");

            SecondPass.TrySetResult();
            return Task.Delay(Timeout.Infinite, cancellationToken);
        }

        protected override void LogFailure(Exception exception) => Failures.Add(exception);
    }
}
