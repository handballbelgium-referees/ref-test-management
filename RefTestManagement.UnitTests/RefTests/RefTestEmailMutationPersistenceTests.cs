using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Email;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestEmailMutationPersistenceTests
{
    private sealed class FixedClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Fact]
    public async Task ManualRequestsNeverPublishAndTransportRetriesKeepTheirOriginalScope()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var title = RefTestTitle.Create("Fixture");
        var held = NewCompletedRefTest(title.Id, held: true);
        var ready = NewCompletedRefTest(title.Id);
        db.AddRange(title, held, ready);
        await db.SaveChangesAsync(ct);
        var jobs = new JobEnqueueService(db, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);
        Task<SendResultsResult> Send(Guid key) => RefTestEmailMutations.SendResultsAsync(
            new SendResultsInput([held.Id, ready.Id], key), db, jobs, NullLoggerFactory.Instance, new HttpContextAccessor(), ct,
                features: FeatureCreationTests.Access());
        var requestId = Guid.NewGuid();
        var first = await Send(requestId);
        Assert.Equal(1, first.SuccessfullySent);
        Assert.Equal("REFTEST_RESULT_HELD", Assert.Single(first.Errors).ErrorCode);
        Assert.Null(held.ScorePublishedAtUtc);
        Assert.Null(ready.ReviewPublishedAtUtc);
        ready.ApplyPublication(ready.PublicationState! with { Review = new(DateTime.UtcNow, PublicationTrigger.Manual, null) });
        await db.SaveChangesAsync(ct);
        await Send(requestId);
        Assert.Equal(PublicationContent.Score, (await db.ResultDeliveryIntents.SingleAsync(ct)).Content);
        await Send(Guid.NewGuid());
        var intents = await db.ResultDeliveryIntents.ToListAsync(ct);
        Assert.All(intents, d => Assert.False(d.IsAutomatic));
        Assert.Equal(2, intents.Count);
        Assert.Single(intents, d => d.Content == PublicationContent.FullReview);
        Assert.Equal(2, await db.Jobs.CountAsync(ct));
    }

    [Fact]
    public async Task AutomaticReviewCanBeEnabledAfterScoreMailWithoutReplayingThatScore()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var title = RefTestTitle.Create("Fixture");
        var attempt = NewCompletedRefTest(title.Id);
        var now = DateTime.UtcNow;
        var score = new ResultDeliveryIntent(attempt.Id, attempt.PublicationKey!.Value, PublicationContent.Score, now, now);
        score.StartDispatch(now);
        score.Accept(now);
        attempt.SendResults(now);
        attempt.ApplyPublication(attempt.PublicationState! with { Review = new(now, PublicationTrigger.Manual, null) });
        db.AddRange(title, attempt, score);
        await db.SaveChangesAsync(ct);
        var jobs = new JobEnqueueService(db, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance, email: new EmailConfiguration { ScheduledDelayMinutes = 7 });
        foreach (var enabled in new[] { true, false, true })
            await RefTestUpdateHandler.UpdateNotificationSettingsAsync(attempt.Id, null, enabled,
                new EfRefTestUnitOfWork(db, jobs), ct, features: FeatureCreationTests.Access());
        var full = await db.ResultDeliveryIntents.SingleAsync(d => d.Content == PublicationContent.FullReview, ct);
        Assert.Equal(now.AddMinutes(7), full.DueAtUtc);
        Assert.True(full.IsAutomatic);
        var job = await db.Jobs.SingleAsync(ct);
        Assert.Equal(full.DueAtUtc, job.ExecuteAfter);
        Assert.Equal(ResultDeliveryStatus.Accepted, score.Status);
    }

    [Fact]
    public async Task ManualInvitationsUseServerValidityAndRespectIndependentDispatchInTheSameBatch()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var now = new DateTime(2035, 1, 10, 9, 0, 0, DateTimeKind.Utc);
        var clock = new FixedClock(now);
        var title = RefTestTitle.Create("Test");
        RefTest Attempt(RefTestSchedule? schedule) =>
            RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q"],
                schedule?.Mode == InvitationMode.Scheduled, false, now: now.AddHours(-2), schedule: schedule);
        var closed = Attempt(null);
        var previous = closed.Token;
        var dispatch = now.AddHours(4);
        var scheduled = Attempt(new RefTestSchedule(InvitationMode.Scheduled, dispatch, now.AddDays(1), now.AddDays(2), "UTC"));
        var disabled = Attempt(new RefTestSchedule(InvitationMode.Disabled, null, now.AddDays(1), now.AddDays(2), "UTC"));
        db.AddRange(title, closed, scheduled, disabled);
        await db.SaveChangesAsync(ct);
        var jobs = new JobEnqueueService(db, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance, clock);

        var result = await RefTestEmailMutations.SendInvitationsAsync(
            new SendInvitationsInput([scheduled.Id, closed.Id, disabled.Id]), db, jobs, NullLoggerFactory.Instance,
            new HttpContextAccessor(), ct, clock,
            new RefTestExpirationConfiguration { ExpirationIfNotStarted = TimeSpan.FromHours(2) },
                features: FeatureCreationTests.Access());

        Assert.Equal(2, result.SuccessfullySent);
        Assert.Equal("REFTEST_WINDOW_CLOSED", Assert.Single(result.Errors).ErrorCode);
        await using var observer = database.CreateContext();
        var rejected = await observer.RefTests.SingleAsync(rt => rt.Id == closed.Id, ct);
        Assert.Equal(previous, rejected.Token);
        Assert.Null(rejected.ProtectedInvitationToken);
        var invitations = await observer.Jobs.ToListAsync(ct);
        Assert.Equal(2, invitations.Count);
        Assert.Equal(dispatch, Assert.Single(invitations, j => j.RefTestId == scheduled.Id).ExecuteAfter);
        Assert.Equal(now, Assert.Single(invitations, j => j.RefTestId == disabled.Id).ExecuteAfter);
    }

    [Fact]
    public async Task RejectedNotificationUpdateCannotSaveItsRotatedTokenOrJobOnTheNextMutation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var title = RefTestTitle.Create("Test");
        var attempt = NewRefTest(title.Id, "Test", "Fixture", "test@example.invalid");
        var original = attempt.Token;
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(ct);

        var inner = new JobEnqueueService(db, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);
        var jobs = DispatchProxy.Create<IJobEnqueueService, CompetingRefTestUpdateJobEnqueueProxy>();
        var competing = (CompetingRefTestUpdateJobEnqueueProxy)(object)jobs;
        competing.Configure(inner, database, attempt.Id);
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity("Fixture")) }
        };
        var error = await Assert.ThrowsAsync<GraphQLException>(() =>
            RefTestUpdateMutations.UpdateRefTestNotificationSettingsAsync(
                new UpdateRefTestNotificationSettingsInput(attempt.Id, true), db, jobs, ct,
                httpContextAccessor: accessor, authorization: new SendPermission { Granted = true },
                features: FeatureCreationTests.Access()));

        Assert.True(competing.CompetingUpdateSaved);
        Assert.Equal("REFTEST_SCHEDULE_STALE", Assert.Single(error.Errors).Code);
        Assert.False(db.ChangeTracker.HasChanges());
        db.Add(RefTestTitle.Create("Unrelated"));
        await db.SaveChangesAsync(ct);
        await using var observer = database.CreateContext();
        var persisted = await observer.RefTests.SingleAsync(ct);
        Assert.True(persisted.SendInvitationsAutomatically);
        Assert.Equal(original, persisted.Token);
        Assert.Null(persisted.ProtectedInvitationToken);
        Assert.False(await observer.Jobs.AnyAsync(ct));
    }

    [Fact]
    public async Task LiveSendGrantControlsRotationAndAPendingManualInvitationSurvivesDisablingAutomaticMail()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var now = new DateTime(2035, 1, 10, 9, 0, 0, DateTimeKind.Utc);
        var dispatch = now.AddDays(1);
        var clock = new FixedClock(now);
        var title = RefTestTitle.Create("Test");
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q"],
            true, false, now: now, schedule: new RefTestSchedule(InvitationMode.AtOpening,
                dispatch, dispatch, now.AddDays(2), "UTC"));
        db.AddRange(title, attempt);
        var jobs = new JobEnqueueService(db, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance, clock);
        await jobs.EnqueueInvitationEmailAsync(attempt, intent: InvitationIntent.Manual, cancellationToken: ct);
        var oldToken = attempt.Token;
        var accessor = new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity("Fixture")) }
        };
        var permission = new SendPermission();

        var failure = await Assert.ThrowsAsync<GraphQLException>(() =>
            RefTestUpdateMutations.RegenerateRefTestTokenAsync(attempt.Id, db, jobs, ct, clock,
                httpContextAccessor: accessor, authorization: permission, features: FeatureCreationTests.Access()));

        Assert.Equal("REFTEST_FORBIDDEN", Assert.Single(failure.Errors).Code);
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Equal(oldToken, attempt.Token);
        Assert.Equal(1, await db.Jobs.CountAsync(ct));

        permission.Granted = true;
        await RefTestUpdateMutations.UpdateRefTestNotificationSettingsAsync(
            new UpdateRefTestNotificationSettingsInput(attempt.Id, false), db, jobs, ct, clock,
            httpContextAccessor: accessor, authorization: permission, features: FeatureCreationTests.Access());
        Assert.Equal(oldToken, attempt.Token);
        await RefTestUpdateMutations.RegenerateRefTestTokenAsync(attempt.Id, db, jobs, ct, clock,
            httpContextAccessor: accessor, authorization: permission, features: FeatureCreationTests.Access());
        Assert.Equal(3, permission.Checks);
        await using var observer = database.CreateContext();
        var changed = await observer.RefTests.SingleAsync(ct);
        Assert.NotEqual(oldToken, changed.Token);
        Assert.False(changed.SendInvitationsAutomatically);
        var invitations = await observer.Jobs.ToListAsync(ct);
        var current = Assert.Single(invitations, job =>
        {
            var payload = JsonSerializer.Deserialize<InvitationEmailPayload>(job.Payload, JsonSerializerOptions.Web)!;
            return payload.TokenHash == changed.Token && payload.ScheduleRevision == changed.ScheduleRevision
                && payload.Intent == InvitationIntent.Manual;
        });
        Assert.Equal(dispatch, current.ExecuteAfter);
    }

    private sealed class SendPermission : IAuthorizationService
    {
        public bool Granted { get; set; }
        public int Checks { get; private set; }

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
        {
            Assert.Equal(TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.SendInvitations), policyName);
            Checks++;
            return Task.FromResult(Granted ? AuthorizationResult.Success() : AuthorizationResult.Failed());
        }

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource,
            IEnumerable<IAuthorizationRequirement> requirements) => throw new NotSupportedException();
    }

    [Fact]
    public async Task SendInvitationsAsync_PersistsManualInvitationAndContinuesAfterInvalidRefTest()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();

        Guid invalidRefTestId;
        Guid pendingRefTestId;
        await using (var seedContext = database.CreateContext())
        {
            var title = RefTestTitle.Create("Season 2026");
            seedContext.RefTestTitles.Add(title);
            await seedContext.SaveChangesAsync(cancellationToken);

            var completedRefTest = NewCompletedRefTest(title.Id);
            var pendingRefTest = NewRefTest(title.Id, "Ada", "Lovelace", "ada@example.org");
            invalidRefTestId = completedRefTest.Id;
            pendingRefTestId = pendingRefTest.Id;
            seedContext.RefTests.AddRange(completedRefTest, pendingRefTest);
            await seedContext.SaveChangesAsync(cancellationToken);
        }

        var tokenProtection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        await using var resolverContext = database.CreateContext();
        await using var jobServiceContext = database.CreateContext();
        var jobEnqueueService = new JobEnqueueService(
            jobServiceContext,
            tokenProtection,
            NullLogger<JobEnqueueService>.Instance);

        var result = await RefTestEmailMutations.SendInvitationsAsync(
            new SendInvitationsInput([invalidRefTestId, pendingRefTestId]),
            resolverContext,
            jobEnqueueService,
            NullLoggerFactory.Instance,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            cancellationToken, features: FeatureCreationTests.Access());

        Assert.Equal(2, result.TotalRequested);
        Assert.Equal(1, result.SuccessfullySent);
        Assert.Equal(1, result.Failed);
        Assert.Equal(invalidRefTestId, Assert.Single(result.Errors).RefTestId);

        Guid jobId;
        string expectedToken;
        await using (var persistedContext = database.CreateContext())
        {
            var persistedRefTest = await persistedContext.RefTests
                .SingleAsync(refTest => refTest.Id == pendingRefTestId, cancellationToken);
            var queuedJob = await persistedContext.Jobs.SingleAsync(cancellationToken);
            Assert.Equal(JobType.InvitationEmail, queuedJob.JobType);

            using var payload = JsonDocument.Parse(queuedJob.Payload);
            Assert.Equal((int)InvitationIntent.Manual, payload.RootElement.GetProperty("intent").GetInt32());
            Assert.Equal(
                pendingRefTestId,
                payload.RootElement.GetProperty("refTestId").GetGuid());
            Assert.Equal(
                persistedRefTest.Token,
                payload.RootElement.GetProperty("tokenHash").GetString());

            var protectedToken = Assert.IsType<string>(persistedRefTest.ProtectedInvitationToken);
            expectedToken = tokenProtection.Unprotect(protectedToken);
            Assert.Equal(persistedRefTest.Token, RefTest.HashToken(expectedToken));
            jobId = queuedJob.Id;
        }

        var emailService = new RecordingEmailService();
        var subscriptionService = DispatchProxy.Create<
            IRefTestSubscriptionService,
            NoOpRefTestSubscriptionServiceProxy>();
        await using var deliveryContext = database.CreateContext();
        var job = await deliveryContext.Jobs.SingleAsync(candidate => candidate.Id == jobId, cancellationToken);
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        await deliveryContext.SaveChangesAsync(cancellationToken);
        var handler = new InvitationEmailJobHandler(
            emailService,
            deliveryContext,
            subscriptionService,
            tokenProtection,
            NullLogger<InvitationEmailJobHandler>.Instance, features: FeatureCreationTests.Access(),
            receipts: FeatureDeliveryTests.Receipts(database));

        await handler.HandleAsync(job, cancellationToken);

        Assert.Equal(1, emailService.SentCount);
        Assert.Equal(pendingRefTestId, emailService.SentRefTestId);
        Assert.Equal(expectedToken, emailService.SentToken);
        Assert.NotNull((await deliveryContext.RefTests
            .SingleAsync(refTest => refTest.Id == pendingRefTestId, cancellationToken)).InvitationSentAt);
    }

    [Fact]
    public async Task SendReportAsync_QueuesOrderedReportSnapshotThroughApplicationPorts()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();

        Guid lateRefTestId;
        Guid earlyRefTestId;
        await using (var seedContext = database.CreateContext())
        {
            var title = RefTestTitle.Create("Season 2026");
            seedContext.RefTestTitles.Add(title);
            await seedContext.SaveChangesAsync(cancellationToken);

            var late = NewCompletedRefTest(title.Id, "Zoe", "Zebra", "zoe@example.org");
            var early = NewCompletedRefTest(title.Id, "Ada", "Apple", "ada@example.org");
            lateRefTestId = late.Id;
            earlyRefTestId = early.Id;
            seedContext.RefTests.AddRange(late, early);
            await seedContext.SaveChangesAsync(cancellationToken);
        }

        await using var context = database.CreateContext();
        var tokenProtection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var jobEnqueueService = new JobEnqueueService(
            context,
            tokenProtection,
            NullLogger<JobEnqueueService>.Instance);

        var result = await RefTestEmailMutations.SendReportAsync(
            new SendReportInput([lateRefTestId, earlyRefTestId]),
            new RefTestReportDataSource(context),
            new ReportEmailJobQueue(jobEnqueueService),
            new ReportConfiguration { RecipientEmails = ["staff@example.org"] },
            NullLoggerFactory.Instance,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            cancellationToken, features: FeatureCreationTests.Access());

        Assert.True(result.Success);
        Assert.Equal(2, result.RefTestCount);
        Assert.Equal("Report job successfully enqueued for 1 recipient(s)", result.Message);

        var job = await context.Jobs.SingleAsync(cancellationToken);
        Assert.Equal(JobType.ReportEmail, job.JobType);
        using var payload = JsonDocument.Parse(job.Payload);
        var binding = JobPayload.Deserialize<ReportEmailPayload>(job, NullLogger.Instance);
        Assert.Equal(2, binding.Version);
        Assert.Equal(0L, binding.SettingsRevision);
        Assert.Equal(ReportFormats.Both, binding.Formats);
        var refTests = payload.RootElement.GetProperty("refTests");
        Assert.Equal(earlyRefTestId, refTests[0].GetProperty("refTestId").GetGuid());
        Assert.Equal("Apple", refTests[0].GetProperty("lastName").GetString());
        Assert.True(refTests[0].GetProperty("passed").GetBoolean());
        Assert.Equal(lateRefTestId, refTests[1].GetProperty("refTestId").GetGuid());
        Assert.Equal("Zebra", refTests[1].GetProperty("lastName").GetString());
        Assert.True(refTests[1].GetProperty("passed").GetBoolean());
    }

    [Fact]
    public async Task SendInvitationsAsync_ContinuesAfterSaveTimeConcurrencyFailure()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();

        Guid conflictedRefTestId;
        Guid laterRefTestId;
        string conflictedInitialToken;
        string laterInitialToken;
        await using (var seedContext = database.CreateContext())
        {
            var title = RefTestTitle.Create("Season 2026");
            seedContext.RefTestTitles.Add(title);
            await seedContext.SaveChangesAsync(cancellationToken);

            var conflictedRefTest = NewRefTest(title.Id, "Grace", "Hopper", "grace@example.org");
            var laterRefTest = NewRefTest(title.Id, "Ada", "Lovelace", "ada@example.org");
            conflictedRefTestId = conflictedRefTest.Id;
            laterRefTestId = laterRefTest.Id;
            conflictedInitialToken = conflictedRefTest.Token;
            laterInitialToken = laterRefTest.Token;
            seedContext.RefTests.AddRange(conflictedRefTest, laterRefTest);
            await seedContext.SaveChangesAsync(cancellationToken);
        }

        var tokenProtection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        await using var resolverContext = database.CreateContext();
        await using var jobServiceContext = database.CreateContext();
        var innerJobEnqueueService = new JobEnqueueService(
            jobServiceContext,
            tokenProtection,
            NullLogger<JobEnqueueService>.Instance);
        var jobEnqueueService = DispatchProxy.Create<
            IJobEnqueueService,
            CompetingRefTestUpdateJobEnqueueProxy>();
        var competingUpdateProxy = (CompetingRefTestUpdateJobEnqueueProxy)(object)jobEnqueueService;
        competingUpdateProxy.Configure(innerJobEnqueueService, database, conflictedRefTestId);

        var loggerFactory = new RecordingLoggerFactory();
        var result = await RefTestEmailMutations.SendInvitationsAsync(
            new SendInvitationsInput([conflictedRefTestId, laterRefTestId]),
            resolverContext,
            jobEnqueueService,
            loggerFactory,
            new HttpContextAccessor { HttpContext = new DefaultHttpContext() },
            cancellationToken, features: FeatureCreationTests.Access());

        Assert.Equal(2, result.TotalRequested);
        Assert.Equal(1, result.SuccessfullySent);
        Assert.Equal(1, result.Failed);
        Assert.Equal(conflictedRefTestId, Assert.Single(result.Errors).RefTestId);
        Assert.True(competingUpdateProxy.CompetingUpdateSaved);
        // The invitation is staged and the unit of work saves it, so the conflict surfaces at that
        // save; the logged (email-redacted) failure still names the concurrency exception.
        Assert.Contains(nameof(DbUpdateConcurrencyException), Assert.Single(loggerFactory.Exceptions).ToString());

        await using var persistedContext = database.CreateContext();
        var conflictedRefTestAfterFailure = await persistedContext.RefTests
            .SingleAsync(refTest => refTest.Id == conflictedRefTestId, cancellationToken);
        var laterRefTestAfterFailure = await persistedContext.RefTests
            .SingleAsync(refTest => refTest.Id == laterRefTestId, cancellationToken);
        Assert.True(conflictedRefTestAfterFailure.SendInvitationsAutomatically);
        Assert.Equal(conflictedInitialToken, conflictedRefTestAfterFailure.Token);
        Assert.Null(conflictedRefTestAfterFailure.ProtectedInvitationToken);
        Assert.NotEqual(laterInitialToken, laterRefTestAfterFailure.Token);

        var protectedToken = Assert.IsType<string>(laterRefTestAfterFailure.ProtectedInvitationToken);
        var issuedToken = tokenProtection.Unprotect(protectedToken);
        Assert.Equal(laterRefTestAfterFailure.Token, RefTest.HashToken(issuedToken));

        var queuedJob = await persistedContext.Jobs.SingleAsync(cancellationToken);
        Assert.Equal(JobType.InvitationEmail, queuedJob.JobType);
        using var payload = JsonDocument.Parse(queuedJob.Payload);
        Assert.Equal(laterRefTestId, payload.RootElement.GetProperty("refTestId").GetGuid());
        Assert.Equal(
            laterRefTestAfterFailure.Token,
            payload.RootElement.GetProperty("tokenHash").GetString());
    }

    private static RefTest NewRefTest(Guid titleId, string firstName, string lastName, string email) =>
        RefTest.Create(
            titleId: titleId,
            firstName: firstName,
            lastName: lastName,
            email: email,
            numberOfQuestions: 10,
            maxTimeInMinutes: 30,
            questionIds: ["q1", "q2"],
            sendInvitationAutomatically: false,
            sendResultsAutomatically: false,
            requiresApproval: false);

    private static RefTest NewCompletedRefTest(
        Guid titleId,
        string firstName = "Grace",
        string lastName = "Hopper",
        string email = "grace@example.org", bool held = false)
    {
        var refTest = NewRefTest(titleId, firstName, lastName, email);
        refTest.FreezePublication(new(new(held ? PublicationMode.Manual : PublicationMode.Immediate, PublicationMode.Manual), false,
            PublicationOrigin.Default, DateTime.UtcNow, 1));
        refTest.AdoptScoringPolicy(new ScoringPolicy(new(80, 1, -1, 0, false, false), ScoringOrigin.Upgrade, DateTime.UtcNow, 1));
        refTest.AcceptPrivacyNotice("v1.0");
        refTest.Start("v1.0");
        refTest.Complete(
            questionScore: 8,
            answerScore: 8,
            answerTotal: 10,
            percentage: 80,
            selectedAnswerIds: ["a1"],
            wrongQuestionIds: ["q2"],
            wrongAnswerIds: ["a2"],
            language: "en",
            source: RefTestCompletionSource.Participant);
        if (!held)
            refTest.ApplyPublication(new(refTest.CompletionId!.Value, new(DateTime.UtcNow, PublicationTrigger.Completion, null)));
        return refTest;
    }

    private sealed class RecordingLoggerFactory : ILoggerFactory, ILogger
    {
        public List<Exception> Exceptions { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
                Exceptions.Add(exception);
        }
    }

    public class CompetingRefTestUpdateJobEnqueueProxy : DispatchProxy
    {
        private IJobEnqueueService? _innerService;
        private SqliteTestDatabase? _database;
        private Guid _refTestId;
        private bool _competingUpdateSaved;

        public Exception? Failure { get; private set; }
        public bool CompetingUpdateSaved => _competingUpdateSaved;

        internal void Configure(
            IJobEnqueueService innerService,
            SqliteTestDatabase database,
            Guid refTestId)
        {
            _innerService = innerService;
            _database = database;
            _refTestId = refTestId;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null || args is null)
                throw new InvalidOperationException("Expected an invocation of the job enqueue service.");

            var innerService = _innerService
                ?? throw new InvalidOperationException("The job enqueue service proxy is not configured.");

            return targetMethod.Name == nameof(IJobEnqueueService.EnqueueInvitationEmailAsync)
                ? EnqueueInvitationWithCompetingUpdateAsync(innerService, targetMethod, args)
                : targetMethod.Invoke(innerService, args);
        }

        private async Task EnqueueInvitationWithCompetingUpdateAsync(
            IJobEnqueueService innerService,
            MethodInfo targetMethod,
            object?[] args)
        {
            try
            {
                if (!_competingUpdateSaved)
                {
                    var database = _database
                        ?? throw new InvalidOperationException("The job enqueue service proxy is not configured.");
                    var cancellationToken = args.Length > 0 && args[^1] is CancellationToken token
                        ? token
                        : default;

                    await using var competingContext = database.CreateContext();
                    var refTest = await competingContext.RefTests
                        .SingleAsync(candidate => candidate.Id == _refTestId, cancellationToken);
                    refTest.UpdateNotificationSettings(
                        sendInvitationsAutomatically: true,
                        sendResultsAutomatically: false);
                    await competingContext.SaveChangesAsync(cancellationToken);
                    _competingUpdateSaved = true;
                }

                var enqueueTask = targetMethod.Invoke(innerService, args) as Task
                    ?? throw new InvalidOperationException("Invitation enqueue did not return a task.");
                await enqueueTask;
            }
            catch (Exception exception)
            {
                Failure = exception;
                throw;
            }
        }
    }

    private sealed class RecordingEmailService : IEmailService
    {
        public Guid SentRefTestId { get; private set; }
        public string? SentToken { get; private set; }
        public int SentCount { get; private set; }

        public async Task<bool> SendRefTestInvitationAsync(
            Guid refTestId,
            string name,
            string email,
            string token,
            int numberOfQuestions,
            int maxTimeInMinutes,
            RefTestWindow window,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken)
        {
            if (!await finalDeliverabilityCheck(cancellationToken))
                return false;
            SentRefTestId = refTestId;
            SentToken = token;
            SentCount++;
            return true;
        }

        public Task<bool> SendRefTestResultsAsync(
            Guid refTestId,
            string name,
            string email,
            int questionScore,
            int answerScore,
            int totalQuestions,
            int answerTotal,
            double percentage,
            List<string> selectedAnswerIds,
            List<string> wrongQuestionIds,
            List<string> wrongAnswerIds,
            List<Question> questionsWithCorrectAnswers,
            bool scheduleEmail,
            CancellationToken cancellationToken, ScoringOutcome outcome, ScoringPolicy? policy,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck) => throw new NotSupportedException();

        public Task<bool> SendReportEmailAsync(
            string recipientEmail,
            byte[]? excelReport,
            byte[]? pdfReport,
            DateTimeOffset reportDate,
            int refTestCount,
            CancellationToken cancellationToken, Func<CancellationToken, Task<bool>>? finalDeliverabilityCheck = null)
            => throw new NotSupportedException();

        public Task<bool> SendApprovalNotificationAsync(
            string approverName,
            string approverEmail,
            string creatorName,
            string? titleValue,
            List<(string FullName, string Email, RefTestWindow Window)> refTestItems,
            string baseUrl,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> SendApprovalDecisionAsync(
            string creatorName,
            string creatorEmail,
            string approverName,
            bool isApproved,
            string? rejectionReason,
            string? titleValue,
            List<(string FullName, string Email, RefTestWindow Window)> refTestItems,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> SendPersonalDataExportVerificationAsync(
            string recipientEmail,
            string challengeKey,
            DateTime expiresAt,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> SendPrivacyWithdrawalVerificationAsync(
            string recipientEmail,
            string challengeKey,
            DateTime expiresAt,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> SendPersonalDataExportAsync(
            string recipientEmail,
            IReadOnlyList<EmailAttachment> attachments,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }

    public class NoOpRefTestSubscriptionServiceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.ReturnType == typeof(Task)
                ? Task.CompletedTask
                : throw new NotSupportedException($"Unexpected {targetMethod?.Name} call.");
    }
}
