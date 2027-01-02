using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Api.Graphql.Subscriptions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestSessionTokenTests
{
    private static RefTest NewRefTest(Guid titleId, int maxTimeInMinutes = 30) =>
        RefTest.Create(
            titleId,
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 10,
            maxTimeInMinutes: maxTimeInMinutes,
            questionIds: ["q1", "q2"],
            sendInvitationAutomatically: false,
            sendResultsAutomatically: true);

    private static RefTestSessionTokenService NewSessionTokenService(TimeProvider? timeProvider = null) =>
        new(new EphemeralDataProtectionProvider(), timeProvider ?? TimeProvider.System);

    private static JobEnqueueService NewJobEnqueueService(RefTestManagementContext context) =>
        new(
            context,
            new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);

    private static async Task<Guid> SeedTitleAsync(SqliteTestDatabase database)
    {
        await using var context = database.CreateContext();
        var title = RefTestTitle.Create("Season 2026");
        context.RefTestTitles.Add(title);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return title.Id;
    }

    [Fact]
    public void Create_ProducesProtectedCredentialBoundToTheRefTestAndInvitationHash()
    {
        var refTest = NewRefTest(Guid.NewGuid());
        var service = NewSessionTokenService();

        var token = service.Create(refTest);

        Assert.StartsWith(RefTestSessionTokenService.TokenPrefix, token);
        Assert.NotEqual(refTest.GetIssuedToken(), token);
        Assert.True(service.TryUnprotect(token, out var claims));
        Assert.NotNull(claims);
        Assert.Equal(refTest.Id, claims.RefTestId);
        Assert.Equal(refTest.Token, claims.InvitationTokenHash);
    }

    [Fact]
    public void CredentialValidation_RejectsTamperedAndExpiredCredentials()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var refTest = NewRefTest(Guid.NewGuid());
        var service = NewSessionTokenService(clock);
        var token = service.Create(refTest);
        var tamperedToken = token[..(RefTestSessionTokenService.TokenPrefix.Length + 4)]
                            + (token[RefTestSessionTokenService.TokenPrefix.Length + 4] == 'A' ? 'B' : 'A')
                            + token[(RefTestSessionTokenService.TokenPrefix.Length + 5)..];

        Assert.False(service.TryUnprotect(tamperedToken, out _));
        Assert.True(service.TryUnprotect(token, out var claims));
        Assert.NotNull(claims);
        Assert.True(service.IsValidFor(claims, refTest));

        clock.Advance(TimeSpan.FromHours(12));

        Assert.False(service.IsValidFor(claims, refTest));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void PendingCredentialCanOnlyFollowAStartBeforeItsOriginalExpiry(int secondsFromExpiry, bool valid)
    {
        var refTest = NewRefTest(Guid.NewGuid());
        var clock = new ManualTimeProvider(new DateTimeOffset(refTest.CreatedAt));
        var service = NewSessionTokenService(clock);
        refTest.AcceptPrivacyNotice("v1", clock.GetUtcNow().UtcDateTime);
        Assert.True(service.TryUnprotect(service.Create(refTest), out var claims));
        Assert.NotNull(claims);

        clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromSeconds(secondsFromExpiry));
        refTest.Start("v1", clock.GetUtcNow().UtcDateTime);
        clock.Advance(TimeSpan.FromMinutes(1));

        Assert.Equal(valid, service.IsValidFor(claims, refTest));
        Assert.Equal(valid, service.IsValidFor(claims with { StartBy = null }, refTest));
    }

    [Fact]
    public void InProgressCredentialTracksAdministrativeTimeExtensions()
    {
        var refTest = RefTest.Create(
            Guid.NewGuid(),
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 10,
            maxTimeInMinutes: 800,
            questionIds: ["q1", "q2"],
            sendInvitationAutomatically: false,
            sendResultsAutomatically: true);
        refTest.AcceptPrivacyNotice("v1");
        refTest.Start("v1");
        var start = new DateTimeOffset(DateTime.SpecifyKind(refTest.StartedAt!.Value, DateTimeKind.Utc));
        var clock = new ManualTimeProvider(start);
        var service = NewSessionTokenService(clock);
        var token = service.Create(refTest);
        Assert.True(service.TryUnprotect(token, out var claims));
        Assert.NotNull(claims);

        refTest.ExtendTime(60);
        clock.Advance(TimeSpan.FromHours(14) + TimeSpan.FromMinutes(30));
        Assert.True(service.IsValidFor(claims, refTest));

        clock.Advance(TimeSpan.FromMinutes(51));
        Assert.False(service.IsValidFor(claims, refTest));
    }

    [Fact]
    public void PendingCredentialRemainsValidThroughAStartedLongTest()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var refTest = RefTest.Create(
            Guid.NewGuid(),
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 10,
            maxTimeInMinutes: 800,
            questionIds: ["q1", "q2"],
            sendInvitationAutomatically: false,
            sendResultsAutomatically: true);
        refTest.AcceptPrivacyNotice("v1");
        var service = NewSessionTokenService(clock);
        var token = service.Create(refTest);
        refTest.Start("v1");
        Assert.True(service.TryUnprotect(token, out var claims));
        Assert.NotNull(claims);

        clock.Advance(TimeSpan.FromHours(14) + TimeSpan.FromMinutes(19));
        Assert.True(service.IsValidFor(claims, refTest));

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.False(service.IsValidFor(claims, refTest));
    }

    [Fact]
    public void InProgressCredentialRemainsValidUntilOneHourAfterTheTestDeadline()
    {
        var refTest = RefTest.Create(
            Guid.NewGuid(),
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 10,
            maxTimeInMinutes: 800,
            questionIds: ["q1", "q2"],
            sendInvitationAutomatically: false,
            sendResultsAutomatically: true);
        refTest.AcceptPrivacyNotice("v1");
        refTest.Start("v1");
        var start = new DateTimeOffset(DateTime.SpecifyKind(refTest.StartedAt!.Value, DateTimeKind.Utc));
        var clock = new ManualTimeProvider(start);
        var service = NewSessionTokenService(clock);
        var token = service.Create(refTest);
        Assert.True(service.TryUnprotect(token, out var claims));
        Assert.NotNull(claims);

        clock.Advance(TimeSpan.FromHours(12));
        Assert.True(service.IsValidFor(claims, refTest));

        clock.Advance(TimeSpan.FromHours(2) + TimeSpan.FromMinutes(21));
        Assert.False(service.IsValidFor(claims, refTest));
    }

    [Fact]
    public async Task CreateRefTestSession_RequiresPrivacyNoticeAcceptance()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database);
        var refTest = NewRefTest(titleId);
        var token = refTest.GetIssuedToken();

        await using (var seedContext = database.CreateContext())
        {
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(ct);
        }

        await using var context = database.CreateContext();

        await Assert.ThrowsAsync<RefTestValidationException>(() =>
            RefTestLifecycleMutations.CreateRefTestSessionAsync(
                token,
                context,
                NewSessionTokenService(),
                ct));
    }

    [Fact]
    public async Task RepeatedPendingExchangeCannotExtendAccessUntilAFutureOpening()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var refTest = NewRefTest(await SeedTitleAsync(database));
        var invitation = refTest.GetIssuedToken();
        var clock = new ManualTimeProvider(new DateTimeOffset(refTest.CreatedAt.Date.AddDays(1)));
        var opening = clock.GetUtcNow().UtcDateTime.AddDays(10);
        refTest.ReplaceSchedule(new RefTestSchedule(InvitationMode.Disabled, null, opening, opening.AddDays(7), "UTC"));
        Guid receipt;
        await using (var seed = database.CreateContext())
        {
            seed.RefTests.Add(refTest);
            await seed.SaveChangesAsync(ct);
            receipt = await PrivacyNoticeTestData.ConfirmAsync(seed, refTest, clock.GetUtcNow().UtcDateTime);
        }

        var service = NewSessionTokenService(clock);
        await using var context = database.CreateContext();
        var early = await RefTestLifecycleMutations.CreateRefTestSessionAsync(invitation, context, service, ct, clock);
        clock.Advance(TimeSpan.FromHours(11));
        var exchanged = await RefTestLifecycleMutations.CreateRefTestSessionAsync(early.SessionToken, context, service, ct, clock);
        clock.Advance(TimeSpan.FromHours(1));
        await Assert.ThrowsAsync<RefTestNotFoundException>(() =>
            RefTestLifecycleMutations.CreateRefTestSessionAsync(exchanged.SessionToken, context, service, ct, clock));

        clock.Advance(TimeSpan.FromDays(10) - TimeSpan.FromHours(12));
        var started = await RefTestLifecycleMutations.StartRefTestAsync(
            invitation, context, new RefTestExpirationConfiguration(),
            service, SessionStartFixture.Subscriptions(), ct, clock, noticeReceiptId: receipt);
        Assert.Equal(opening, started.StartedAt);
        await Assert.ThrowsAsync<RefTestNotFoundException>(() =>
            RefTestLifecycleMutations.CreateRefTestSessionAsync(early.SessionToken, context, service, ct, clock));
    }

    [Fact]
    public async Task SessionCredentialResolvesUntilTheInvitationTokenIsRotated()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database);
        var refTest = NewRefTest(titleId);
        var invitationToken = refTest.GetIssuedToken();

        await using (var seedContext = database.CreateContext())
        {
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(ct);
            await PrivacyNoticeTestData.ConfirmAsync(seedContext, refTest, DateTime.UtcNow);
        }

        var sessionTokenService = NewSessionTokenService();
        await using var context = database.CreateContext();
        var session = await RefTestLifecycleMutations.CreateRefTestSessionAsync(
            invitationToken,
            context,
            sessionTokenService,
            ct);

        var result = await RefTestQueries.GetRefTestByTokenAsync(
            session.SessionToken,
            context,
            new RefTestExpirationConfiguration(),
            sessionTokenService,
            NewJobEnqueueService(context),
            ct);

        Assert.NotNull(result);
        Assert.Equal(RefTestStatus.Pending, result.Status);

        var storedRefTest = await context.RefTests.SingleAsync(candidate => candidate.Id == refTest.Id, ct);
        storedRefTest.RegenerateToken();
        await context.SaveChangesWithRetryAsync(ct);

        var notFound = await Assert.ThrowsAsync<RefTestNotFoundException>(() =>
            RefTestQueries.GetRefTestByTokenAsync(
                session.SessionToken,
                context,
                new RefTestExpirationConfiguration(),
                sessionTokenService,
                NewJobEnqueueService(context),
                ct));

        Assert.Equal("RefTest not found", notFound.Message);
    }

    [Fact]
    public async Task ReleasingReviewDoesNotReviveAnExpiredSessionButTheOriginalInvitationStillWorks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var now = new DateTime(2031, 2, 1, 12, 0, 0, DateTimeKind.Utc);
        var clock = new ManualTimeProvider(now);
        var tokens = NewSessionTokenService(clock);
        var refTest = RefTest.Create(await SeedTitleAsync(database), "Test", "Fixture", "test@example.invalid",
            2, 30, ["q1", "q2"], false, false, now: now, scoringPolicy: RefTestScoringPolicy.Confirm(new(), now));
        refTest.FreezePublication(RefTestPublicationDefaults.Freeze(false, now));
        var link = refTest.GetIssuedToken();
        refTest.AcceptPrivacyNotice("v1", now);
        refTest.Start("v1", now);
        refTest.Complete(1, 1, 2, 50, ["a1"], ["q2"], [], now: now);
        var score = new PublicationStamp(now, PublicationTrigger.Completion, null);
        var state = new PublicationState(refTest.CompletionId!.Value, score);
        refTest.ApplyPublication(state);
        await using var db = database.CreateContext();
        db.RefTests.Add(refTest);
        await db.SaveChangesAsync(ct);

        Task<ParticipantRefTestDto?> VisitAsync(string token) => RefTestQueries.GetRefTestByTokenAsync(
            token, db, new RefTestExpirationConfiguration(), tokens, NewJobEnqueueService(db), ct, clock);
        var session = await RefTestLifecycleMutations.CreateRefTestSessionAsync(link, db, tokens, ct);
        var pending = Assert.IsType<ParticipantRefTestDto>(await VisitAsync(session.SessionToken));
        Assert.Equal(ParticipantResultAvailability.Pending, pending.ReviewAvailability);
        Assert.Empty(pending.SelectedAnswerIds);

        clock.Advance(TimeSpan.FromMinutes(719));
        var repeat = await RefTestLifecycleMutations.CreateRefTestSessionAsync(session.SessionToken, db, tokens, ct);
        Assert.Equal(session.SessionToken, repeat.SessionToken);
        clock.Advance(TimeSpan.FromMinutes(1));
        refTest.ApplyPublication(state with
        {
            Review = new PublicationStamp(clock.GetUtcNow().UtcDateTime, PublicationTrigger.Manual, null)
        });
        await db.SaveChangesAsync(ct);
        await Assert.ThrowsAsync<RefTestNotFoundException>(() => VisitAsync(session.SessionToken));
        await Assert.ThrowsAsync<RefTestNotFoundException>(() =>
            RefTestLifecycleMutations.CreateRefTestSessionAsync(session.SessionToken, db, tokens, ct));
        var refreshed = await RefTestLifecycleMutations.CreateRefTestSessionAsync(link, db, tokens, ct);
        foreach (var credential in new[] { link, refreshed.SessionToken })
        {
            var released = Assert.IsType<ParticipantRefTestDto>(await VisitAsync(credential));
            Assert.Equal(ParticipantResultAvailability.Released, released.ScoreAvailability);
            Assert.Equal(ParticipantResultAvailability.Released, released.ReviewAvailability);
            Assert.Equal("a1", Assert.Single(released.SelectedAnswerIds));
        }
    }

    [Fact]
    public async Task SessionCredentialResolvesAfterDefaultExpiryWhenTheTestStartedInTime()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database);
        var refTest = NewRefTest(titleId, maxTimeInMinutes: 800);
        refTest.AcceptPrivacyNotice("v1");
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var sessionTokenService = NewSessionTokenService(clock);
        var sessionToken = sessionTokenService.Create(refTest);

        await using (var seedContext = database.CreateContext())
        {
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(ct);
        }

        await using var context = database.CreateContext();
        var storedRefTest = await context.RefTests.SingleAsync(candidate => candidate.Id == refTest.Id, ct);
        storedRefTest.Start("v1");
        await context.SaveChangesWithRetryAsync(ct);

        clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromMinutes(1));

        var result = await RefTestQueries.GetRefTestByTokenAsync(
            sessionToken,
            context,
            new RefTestExpirationConfiguration(),
            sessionTokenService,
            NewJobEnqueueService(context),
            ct);

        Assert.NotNull(result);
        Assert.Equal(RefTestStatus.InProgress, result.Status);
    }

    [Fact]
    public async Task SessionLockBlocksAStaleCredentialAfterInvitationTokenRotation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database);
        var refTest = NewRefTest(titleId);
        refTest.AcceptPrivacyNotice("v1");
        var sessionTokenService = NewSessionTokenService();
        var sessionToken = sessionTokenService.Create(refTest);

        await using (var seedContext = database.CreateContext())
        {
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(ct);
        }

        await using var context = database.CreateContext();
        var storedRefTest = await context.RefTests.SingleAsync(candidate => candidate.Id == refTest.Id, ct);
        storedRefTest.RegenerateToken();
        await context.SaveChangesWithRetryAsync(ct);

        var events = new List<RefTestSessionEvent>();
        await foreach (var sessionEvent in RefTestSubscriptions.SubscribeToRefTestSessionLock(
                           sessionToken,
                           "stale-session",
                           context,
                           new RefTestSessionService(),
                           sessionTokenService,
                           TimeProvider.System,
                           ct))
        {
            events.Add(sessionEvent);
        }

        Assert.Collection(events, sessionEvent =>
            Assert.Equal(RefTestSessionStatus.Blocked, sessionEvent.Status));
    }

    [Fact]
    public async Task TimeExtensionStreamIsEmptyForAStaleCredential()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database);
        var refTest = NewRefTest(titleId);
        var sessionTokenService = NewSessionTokenService();
        var sessionToken = sessionTokenService.Create(refTest);

        await using (var seedContext = database.CreateContext())
        {
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(ct);
        }

        await using var context = database.CreateContext();
        var storedRefTest = await context.RefTests.SingleAsync(candidate => candidate.Id == refTest.Id, ct);
        storedRefTest.RegenerateToken();
        await context.SaveChangesWithRetryAsync(ct);

        foreach (var credential in new[] { sessionToken, "not-a-token" })
        {
            await foreach (var _ in RefTestSubscriptions.SubscribeToRefTestTimeExtended(
                               credential, context, sessionTokenService, new RejectingReceiver(), ct))
            {
                Assert.Fail("A stale or malformed credential must not receive time extensions.");
            }
        }
    }

    private sealed class RejectingReceiver : HotChocolate.Subscriptions.ITopicEventReceiver
    {
        public ValueTask<HotChocolate.Execution.ISourceStream<TMessage>> SubscribeAsync<TMessage>(
            string topic, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Topic must not be subscribed.");

        public ValueTask<HotChocolate.Execution.ISourceStream<TMessage>> SubscribeAsync<TMessage>(
            string topic, int? capacity, HotChocolate.Subscriptions.TopicBufferFullMode? bufferFullMode,
            CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Topic must not be subscribed.");
    }

    [Fact]
    public async Task SessionLockAcquiresForAValidSessionCredential()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database);
        var refTest = NewRefTest(titleId);
        refTest.AcceptPrivacyNotice("v1");
        var sessionTokenService = NewSessionTokenService();
        var sessionToken = sessionTokenService.Create(refTest);

        await using (var seedContext = database.CreateContext())
        {
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(ct);
        }

        await using var context = database.CreateContext();
        await using var subscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            sessionToken,
            "active-session",
            context,
            new RefTestSessionService(),
            sessionTokenService,
            TimeProvider.System,
            ct).GetAsyncEnumerator(ct);

        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, subscription.Current.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedCorrectionDeniesEveryParticipantOperationForTheOldCredential(bool exchanged)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var reader = database.CreateContext();
        var attempt = await AddPendingAttemptAsync(database, reader);
        var clock = new ManualTimeProvider(attempt.CreatedAt);
        var tokens = NewSessionTokenService(clock);
        var invitation = attempt.GetIssuedToken();
        var session = await RefTestLifecycleMutations.CreateRefTestSessionAsync(invitation, reader, tokens, ct, clock);
        var credential = exchanged ? session.SessionToken : invitation;
        var expiration = new RefTestExpirationConfiguration();
        var jobs = NewJobEnqueueService(reader);
        var subscriptions = SessionStartFixture.Subscriptions();
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)questions).Call = (_, _) =>
            throw new InvalidOperationException("A revoked credential cannot request grading.");
        var withdrawals = new PrivacyWithdrawalRequestService(reader, jobs,
            new PersonalDataExportKeyProtection(new EphemeralDataProtectionProvider()), tokens, new(), new(),
            NullLogger<PrivacyWithdrawalRequestService>.Instance, clock);

        await CorrectMailboxAsync(database);

        await Assert.ThrowsAsync<RefTestNotFoundException>(() => RefTestQueries.GetRefTestByTokenAsync(
            credential, reader, expiration, tokens, jobs, ct, clock));
        await Assert.ThrowsAsync<RefTestNotFoundException>(() => RefTestLifecycleMutations.CreateRefTestSessionAsync(
            credential, reader, tokens, ct));
        await Assert.ThrowsAsync<RefTestNotFoundException>(() => RefTestLifecycleMutations.AcceptPrivacyNoticeAsync(
            credential, "v1", new EfPrivacyNoticeAcceptanceUnitOfWork(reader, tokens), ct, clock, expiration));
        await Assert.ThrowsAsync<RefTestNotFoundException>(() => RefTestLifecycleMutations.StartRefTestAsync(
            credential, reader, expiration, tokens, subscriptions, ct, clock));
        await Assert.ThrowsAsync<RefTestNotFoundException>(() => RefTestLifecycleMutations.SaveRefTestProgressAsync(
            new(credential, 0, ["a1"], "en"), reader, tokens, ct, clock, expiration));
        await Assert.ThrowsAsync<RefTestNotFoundException>(() => RefTestLifecycleMutations.CompleteRefTestAsync(
            new(credential, ["a1"], "en"), reader, questions, jobs, new(), subscriptions, tokens, ct, clock, expiration));
        await Assert.ThrowsAsync<RefTestNotFoundException>(() => RefTestLifecycleMutations.WithdrawConsentAsync(
            credential, withdrawals, ct));

        await using var check = database.CreateContext();
        var stored = await check.RefTests.SingleAsync(ct);
        Assert.Equal(RefTestStatus.Pending, stored.Status);
        Assert.Null(stored.PrivacyNoticeAcceptedAt);
        Assert.False(await check.Jobs.AnyAsync(ct));
        Assert.False(await check.PrivacyWithdrawalBatchTargets.AnyAsync(ct));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CorrectionDuringAcquisitionBlocksAndReleasesTheStaleLease(bool exchanged, bool afterGrace)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var reader = database.CreateContext();
        var attempt = await AddPendingAttemptAsync(database, reader);
        var clock = new ManualTimeProvider(attempt.CreatedAt);
        var tokens = NewSessionTokenService(clock);
        var credential = exchanged ? tokens.Create(attempt) : attempt.GetIssuedToken();
        var lease = new LeaseProbe
        {
            BlockFirstAttempt = afterGrace,
            OnAcquired = () => CorrectMailboxAsync(database)
        };
        await using var subscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            credential, "tab", reader, lease, tokens, clock, ct).GetAsyncEnumerator(ct);

        var admission = subscription.MoveNextAsync().AsTask();
        if (afterGrace)
        {
            await clock.FirstTimerCreated.WaitAsync(TimeSpan.FromSeconds(5), ct);
            clock.Advance(TimeSpan.FromSeconds(3));
        }

        Assert.True(await admission.WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(RefTestSessionStatus.Blocked, subscription.Current.Status);
        Assert.False(await subscription.MoveNextAsync());
        Assert.Equal(afterGrace ? 2 : 1, lease.Acquisitions);
        Assert.Equal(0, lease.Renewals);
        Assert.Equal(1, lease.Releases);
    }

    [Theory]
    [InlineData("correction")]
    [InlineData("refresh")]
    [InlineData("cancel")]
    public async Task RefreshGraceRetriesOnlyAStillValidConnection(string change)
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var database = SqliteTestDatabase.Create();
        await using var reader = database.CreateContext();
        var attempt = await AddPendingAttemptAsync(database, reader);
        var clock = new ManualTimeProvider(attempt.CreatedAt);
        var tokens = NewSessionTokenService(clock);
        var lease = new LeaseProbe { BlockFirstAttempt = true };
        await using (var subscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            tokens.Create(attempt), "refresh", reader, lease, tokens, clock, cancellation.Token)
            .GetAsyncEnumerator(cancellation.Token))
        {
            var admission = subscription.MoveNextAsync().AsTask();
            await clock.FirstTimerCreated.WaitAsync(TimeSpan.FromSeconds(5), ct);
            clock.Advance(TimeSpan.FromSeconds(2));
            Assert.False(admission.IsCompleted);
            Assert.Equal(1, lease.Acquisitions);
            if (change == "cancel")
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => admission.WaitAsync(TimeSpan.FromSeconds(5), ct));
            }
            else
            {
                if (change == "correction")
                    await CorrectMailboxAsync(database);
                clock.Advance(TimeSpan.FromSeconds(1));
                Assert.True(await admission.WaitAsync(TimeSpan.FromSeconds(5), ct));
                Assert.Equal(change == "refresh" ? RefTestSessionStatus.Acquired : RefTestSessionStatus.Blocked,
                    subscription.Current.Status);
            }
        }

        Assert.Equal(change == "refresh" ? 2 : 1, lease.Acquisitions);
        Assert.Equal(change == "refresh" ? 1 : 0, lease.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CorrectionEndsTheOpenStreamBeforeAnotherRenewal(bool exchanged)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var reader = database.CreateContext();
        var attempt = await AddPendingAttemptAsync(database, reader);
        var clock = new ManualTimeProvider(attempt.CreatedAt);
        var tokens = NewSessionTokenService(clock);
        var credential = exchanged ? tokens.Create(attempt) : attempt.GetIssuedToken();
        var lease = new LeaseProbe();
        await using var subscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            credential, "original", reader, lease, tokens, clock, ct).GetAsyncEnumerator(ct);
        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, subscription.Current.Status);

        await CorrectMailboxAsync(database);
        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.False(await subscription.MoveNextAsync());
        Assert.Equal(0, lease.Renewals);
        Assert.Equal(1, lease.Releases);
    }

    [Fact]
    public async Task LeaseSurvivesANameEditStartAndExtensionUntilRenewalIsDenied()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var reader = database.CreateContext();
        var attempt = await AddPendingAttemptAsync(database, reader);
        var clock = new ManualTimeProvider(attempt.CreatedAt);
        var tokens = NewSessionTokenService(clock);
        await using var writer = database.CreateContext();
        var current = await writer.RefTests.SingleAsync(ct);
        var lease = new LeaseProbe
        {
            OnRenew = async renewal =>
            {
                if (renewal == 3)
                    return false;
                if (renewal == 1)
                    current.Start("v1", clock.GetUtcNow().UtcDateTime);
                else
                    current.ExtendTime(10);
                await writer.SaveChangesAsync(ct);
                clock.Advance(TimeSpan.FromSeconds(30));
                return true;
            }
        };
        await using var subscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            tokens.Create(attempt), "active", reader, lease, tokens, clock, ct).GetAsyncEnumerator(ct);
        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, subscription.Current.Status);

        current.UpdateBasicDetails("Changed", current.LastName, current.Email);
        await writer.SaveChangesAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.False(await subscription.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct));
        Assert.Equal(3, lease.Renewals);
        Assert.Equal(1, lease.Releases);
        Assert.True(current.ParticipantLeaseKey() == attempt.ParticipantLeaseKey());
    }

    private static async Task<RefTest> AddPendingAttemptAsync(SqliteTestDatabase database, RefTestManagementContext reader)
    {
        var now = new DateTime(2031, 1, 1, 9, 0, 0, DateTimeKind.Utc);
        var attempt = RefTest.Create(await SeedTitleAsync(database), "Test", "Fixture", "test@example.invalid",
            1, 30, ["q1"], false, false, now: now);
        // Keep the original row tracked so a stream cannot rely on its context's stale values.
        reader.RefTests.Add(attempt);
        await reader.SaveChangesAsync(TestContext.Current.CancellationToken);
        await PrivacyNoticeTestData.ConfirmAsync(reader, attempt, now);
        return attempt;
    }

    private static async Task CorrectMailboxAsync(SqliteTestDatabase database)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var writer = database.CreateContext();
        var current = await writer.RefTests.SingleAsync(ct);
        current.UpdateBasicDetails(current.FirstName, current.LastName, "corrected@example.invalid");
        await writer.SaveChangesAsync(ct);
    }

    private sealed class LeaseProbe : IRefTestSessionService
    {
        public bool BlockFirstAttempt { get; init; }
        public Func<Task>? OnAcquired { get; init; }
        public Func<int, Task<bool>>? OnRenew { get; init; }
        public int Acquisitions { get; private set; }
        public int Renewals { get; private set; }
        public int Releases { get; private set; }
        private (string Key, string Owner)? _holder;

        public async Task<bool> TryAcquireSessionAsync(string refTestKey, string sessionId, CancellationToken cancellationToken)
        {
            Acquisitions++;
            if (BlockFirstAttempt && Acquisitions == 1)
                return false;
            _holder = (refTestKey, sessionId);
            if (OnAcquired != null)
                await OnAcquired();
            return true;
        }

        public Task<bool> RenewSessionAsync(string refTestKey, string sessionId, CancellationToken cancellationToken)
        {
            Assert.True(_holder == (refTestKey, sessionId));
            Renewals++;
            return OnRenew?.Invoke(Renewals) ?? Task.FromResult(false);
        }

        public Task ReleaseSessionAsync(string refTestKey, string sessionId)
        {
            Assert.True(_holder == (refTestKey, sessionId));
            _holder = null;
            Releases++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task SessionLockReleasesWhenCredentialIsInvalidatedOrExpires()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database);
        var refTest = NewRefTest(titleId);
        refTest.AcceptPrivacyNotice("v1");
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var sessionTokenService = NewSessionTokenService(clock);
        var staleSessionToken = sessionTokenService.Create(refTest);

        await using (var seedContext = database.CreateContext())
        {
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(ct);
        }

        var sessionService = new RefTestSessionService();
        await using var subscriptionContext = database.CreateContext();
        await using var staleSubscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            staleSessionToken,
            "stale-session",
            subscriptionContext,
            sessionService,
            sessionTokenService,
            clock,
            ct).GetAsyncEnumerator(ct);

        Assert.True(await staleSubscription.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, staleSubscription.Current.Status);

        await using var rotationContext = database.CreateContext();
        var storedRefTest = await rotationContext.RefTests
            .SingleAsync(candidate => candidate.Id == refTest.Id, ct);
        storedRefTest.RegenerateToken();
        await rotationContext.SaveChangesWithRetryAsync(ct);

        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.False(await staleSubscription.MoveNextAsync());

        storedRefTest.Start("v1");
        await rotationContext.SaveChangesWithRetryAsync(ct);
        var currentSessionToken = sessionTokenService.Create(storedRefTest);
        await using var currentSubscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            currentSessionToken,
            "current-session",
            subscriptionContext,
            sessionService,
            sessionTokenService,
            clock,
            ct).GetAsyncEnumerator(ct);

        Assert.True(await currentSubscription.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, currentSubscription.Current.Status);

        storedRefTest.SoftReset();
        await rotationContext.SaveChangesWithRetryAsync(ct);
        clock.Advance(TimeSpan.FromSeconds(30));

        Assert.False(await currentSubscription.MoveNextAsync());

        var resetSessionToken = sessionTokenService.Create(storedRefTest);
        await using var resetSubscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            resetSessionToken,
            "reset-session",
            subscriptionContext,
            sessionService,
            sessionTokenService,
            clock,
            ct).GetAsyncEnumerator(ct);

        Assert.True(await resetSubscription.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, resetSubscription.Current.Status);

        clock.Advance(TimeSpan.FromHours(12));

        Assert.False(await resetSubscription.MoveNextAsync());

        var replacementSessionToken = sessionTokenService.Create(storedRefTest);
        await using var replacementSubscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            replacementSessionToken,
            "replacement-session",
            subscriptionContext,
            sessionService,
            sessionTokenService,
            clock,
            ct).GetAsyncEnumerator(ct);

        Assert.True(await replacementSubscription.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, replacementSubscription.Current.Status);
    }

    [Fact]
    public async Task SessionCredentialIsNotResolvedAfterAnonymization()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database);
        var refTest = NewRefTest(titleId);
        refTest.AcceptPrivacyNotice("v1");
        var sessionTokenService = NewSessionTokenService();
        var session = sessionTokenService.Create(refTest);

        await using (var seedContext = database.CreateContext())
        {
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(ct);
        }

        await using var context = database.CreateContext();
        var storedRefTest = await context.RefTests.SingleAsync(candidate => candidate.Id == refTest.Id, ct);
        storedRefTest.Anonymize();
        await context.SaveChangesWithRetryAsync(ct);

        await Assert.ThrowsAsync<RefTestNotFoundException>(() =>
            RefTestQueries.GetRefTestByTokenAsync(
                session,
                context,
                new RefTestExpirationConfiguration(),
                sessionTokenService,
                NewJobEnqueueService(context),
                ct));
    }

    private sealed class ManualTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        private DateTimeOffset _utcNow = utcNow;
        private readonly List<ManualTimer> _timers = [];
        private readonly TaskCompletionSource _firstTimerCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task FirstTimerCreated => _firstTimerCreated.Task;

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            _timers.Add(timer);
            timer.Change(dueTime, period);
            _firstTimerCreated.TrySetResult();
            return timer;
        }

        public void Advance(TimeSpan duration)
        {
            _utcNow = _utcNow.Add(duration);
            foreach (var timer in _timers.ToArray())
                timer.FireIfDue(_utcNow);
        }

        private sealed class ManualTimer(
            ManualTimeProvider timeProvider,
            TimerCallback callback,
            object? state) : ITimer
        {
            private DateTimeOffset? _nextTick;
            private TimeSpan _period;
            private bool _disposed;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                if (_disposed) return false;

                _period = period;
                _nextTick = dueTime == Timeout.InfiniteTimeSpan
                    ? null
                    : timeProvider.GetUtcNow().Add(dueTime);
                return true;
            }

            public void Dispose() => _disposed = true;

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }

            public void FireIfDue(DateTimeOffset now)
            {
                if (_disposed || _nextTick is not { } nextTick || nextTick > now) return;

                _nextTick = _period is { Ticks: <= 0 } || _period == Timeout.InfiniteTimeSpan
                    ? null
                    : nextTick.Add(_period);
                callback(state);
            }
        }
    }
}
