using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Publication;
using Handball.Belgium.RefTestManagement.Api.Graphql.Subscriptions;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate;
using HotChocolate.Execution;
using HotChocolate.Subscriptions;
using HotChocolate.Types;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestSubscriptionsTests
{
    [Fact]
    public void TimeExtensionResolverMapsConsecutivePublisherEvents()
    {
        var refTestId = Guid.NewGuid();
        var firstAt = new DateTime(2026, 10, 5, 10, 0, 0, DateTimeKind.Utc);
        var secondAt = firstAt.AddMinutes(1);

        var first = RefTestSubscriptions.RefTestTimeExtended(new RefTestTimeExtendedEvent(refTestId, 31, 1, firstAt));
        var second = RefTestSubscriptions.RefTestTimeExtended(new RefTestTimeExtendedEvent(refTestId, 32, 2, secondAt));

        Assert.Equal(new RefTestTimeExtended(refTestId, 31, 1, firstAt), first);
        Assert.Equal(new RefTestTimeExtended(refTestId, 32, 2, secondAt), second);
    }

    [Fact]
    public void AdminResolversMapConsecutiveEvents()
    {
        var refTestId = Guid.NewGuid();
        var firstAt = new DateTime(2026, 10, 5, 10, 0, 0, DateTimeKind.Utc);
        var secondAt = firstAt.AddMinutes(1);

        var detailStarted = Assert.IsType<RefTestStarted>(RefTestSubscriptions.RefTestUpdated(
            RefTestSubscriptionMessage.Create(
                new RefTestStartedEvent(refTestId, RefTestStatus.Pending, firstAt))));
        var detailInvitation = Assert.IsType<RefTestInvitationSent>(RefTestSubscriptions.RefTestUpdated(
            RefTestSubscriptionMessage.Create(new RefTestInvitationSentEvent(refTestId, secondAt))));
        var listExpired = Assert.IsType<RefTestExpired>(RefTestSubscriptions.RefTestsUpdated(
            RefTestSubscriptionMessage.Create(
                new RefTestExpiredEvent(refTestId, RefTestStatus.Expired, firstAt))));
        var listResultSent = Assert.IsType<RefTestResultSent>(RefTestSubscriptions.RefTestsUpdated(
            RefTestSubscriptionMessage.Create(new RefTestResultSentEvent(refTestId, secondAt))));

        Assert.Equal(firstAt, detailStarted.StartedAt);
        Assert.Equal(secondAt, detailInvitation.SentAt);
        Assert.Equal(firstAt, listExpired.ExpiredAt);
        Assert.Equal(secondAt, listResultSent.SentAt);
    }

    [Fact]
    public async Task SessionLockEmitsBlockedAndCompletesForMalformedCredentials()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var subscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            "invalid",
            "session",
            null!,
            null!,
            null!,
            TimeProvider.System,
            cancellationToken).GetAsyncEnumerator(cancellationToken);

        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Blocked, subscription.Current.Status);
        Assert.False(await subscription.MoveNextAsync());
    }

    [Fact]
    public async Task SessionLockRemainsActiveAfterAcquisitionAndReleasesOnTeardown()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database, cancellationToken);
        var refTest = NewRefTest(titleId);
        refTest.AcceptPrivacyNotice("v1");
        var sessionTokenService = new RefTestSessionTokenService(
            new EphemeralDataProtectionProvider(),
            TimeProvider.System);
        var token = sessionTokenService.Create(refTest);

        await using (var seedContext = database.CreateContext())
        {
            seedContext.RefTests.Add(refTest);
            await seedContext.SaveChangesAsync(cancellationToken);
        }

        await using var context = database.CreateContext();
        using var subscriptionCancellation = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken);
        var sessionService = new RefTestSessionService();
        await using var subscription = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            token,
            "active-session",
            context,
            sessionService,
            sessionTokenService,
            TimeProvider.System,
            subscriptionCancellation.Token).GetAsyncEnumerator(subscriptionCancellation.Token);

        Assert.True(await subscription.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, subscription.Current.Status);

        var nextEvent = subscription.MoveNextAsync().AsTask();
        Assert.False(nextEvent.IsCompleted);
        subscriptionCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => nextEvent);
        Assert.True(await sessionService.TryAcquireSessionAsync(
            refTest.ParticipantLeaseKey(), "replacement-session", TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BufferedTimeEventsStopAfterCorrectionEvenWhenTheStreamContextTracksOldAccess(bool exchanged)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var attempt = NewRefTest(await SeedTitleAsync(database, ct));
        context.RefTests.Add(attempt);
        await context.SaveChangesAsync(ct);
        var sessions = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), TimeProvider.System);
        var token = exchanged ? sessions.Create(attempt) : attempt.GetIssuedToken();
        var lease = attempt.ParticipantLeaseKey();
        Assert.False(lease.Contains(attempt.Token, StringComparison.OrdinalIgnoreCase));
        Assert.False(lease.Contains(attempt.GetIssuedToken(), StringComparison.OrdinalIgnoreCase));
        var receiver = new BufferedExtensions(attempt.Id);
        await using var stream = RefTestSubscriptions.SubscribeToRefTestTimeExtended(
            token, context, sessions, receiver, ct).GetAsyncEnumerator(ct);
        Assert.True(await stream.MoveNextAsync());

        await using var writer = database.CreateContext();
        var current = await writer.RefTests.SingleAsync(ct);
        current.UpdateBasicDetails("Test", current.LastName, current.Email);
        await writer.SaveChangesAsync(ct);
        Assert.True(lease == current.ParticipantLeaseKey());
        Assert.True(await stream.MoveNextAsync());

        current.UpdateBasicDetails(current.FirstName, current.LastName, "corrected@example.invalid");
        await writer.SaveChangesAsync(ct);
        Assert.False(lease == current.ParticipantLeaseKey());
        Assert.False(await stream.MoveNextAsync());
        Assert.True(receiver.Disposed);
    }

    private sealed class BufferedExtensions(Guid id) : ITopicEventReceiver, ISourceStream<RefTestTimeExtendedEvent>
    {
        public bool Disposed { get; private set; }

        public ValueTask<ISourceStream<T>> SubscribeAsync<T>(string topic, CancellationToken cancellationToken) =>
            ValueTask.FromResult((ISourceStream<T>)(object)this);

        public ValueTask<ISourceStream<T>> SubscribeAsync<T>(string topic, int? capacity,
            TopicBufferFullMode? bufferFullMode, CancellationToken cancellationToken) =>
            SubscribeAsync<T>(topic, cancellationToken);

        public async IAsyncEnumerable<RefTestTimeExtendedEvent> ReadEventsAsync()
        {
            await Task.Yield();
            for (var i = 1; i <= 3; i++)
                yield return new RefTestTimeExtendedEvent(id, 30 + i, 1, DateTime.UtcNow);
        }

        IAsyncEnumerable<object?> ISourceStream.ReadEventsAsync() => ReadEventsAsync();

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task SubscriptionPublishersContinueSendingEventsToTheirTopics()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventSender = new RecordingTopicEventSender();
        var subscriptionService = new RefTestSubscriptionService(eventSender, NullLogger<RefTestSubscriptionService>.Instance);
        var refTestId = Guid.NewGuid();
        var firstAt = new DateTime(2026, 10, 5, 10, 0, 0, DateTimeKind.Utc);
        var secondAt = firstAt.AddMinutes(1);

        await subscriptionService.PublishTimeExtendedAsync(refTestId, 31, 1, firstAt, cancellationToken);
        await subscriptionService.PublishTimeExtendedAsync(refTestId, 32, 2, secondAt, cancellationToken);
        await subscriptionService.PublishRefTestStartedAsync(
            refTestId,
            RefTestStatus.Pending,
            firstAt,
            cancellationToken);
        await subscriptionService.PublishRefTestStartedAsync(
            refTestId,
            RefTestStatus.InProgress,
            secondAt,
            cancellationToken);

        var timeTopic = RefTestSubscriptionService.TimeExtendedTopic.Replace(
            "{id}",
            refTestId.ToString());
        Assert.Equal(2, eventSender.Messages.Count(message => message.Topic == timeTopic));
        Assert.Equal(2, eventSender.Messages.Count(message => message.Topic == refTestId.ToString()));
        Assert.Equal(2, eventSender.Messages.Count(message =>
            message.Topic == RefTestSubscriptionService.GlobalTopic));
        Assert.Equal(2, eventSender.Messages.Count(message =>
            message.Message is RefTestTimeExtendedEvent));
        Assert.Equal(4, eventSender.Messages.Count(message =>
            message.Message is RefTestSubscriptionMessage));
        Assert.Equal(4, eventSender.Messages.Count(message =>
            message.Message is RefTestSubscriptionMessage envelope &&
            envelope.EventType == nameof(RefTestStartedEvent)));
    }

    [Fact]
    public async Task ScheduleInvalidationsOnlyCarryTheChangedIdentifierOnStaffTopics()
    {
        var ct = TestContext.Current.CancellationToken;
        var sender = new RecordingTopicEventSender();
        var service = new RefTestSubscriptionService(sender, NullLogger<RefTestSubscriptionService>.Instance);
        var attempt = Guid.NewGuid();
        var session = Guid.NewGuid();
        await service.PublishRefTestRescheduledAsync(attempt, ct);
        await service.PublishExamSessionRescheduledAsync(session, ct);

        Assert.Equal(3, sender.Messages.Count);
        foreach (var (topic, message) in sender.Messages)
        {
            var envelope = Assert.IsType<RefTestSubscriptionMessage>(message);
            Assert.Single(envelope.Payload.EnumerateObject());
            if (envelope.EventType == nameof(ExamSessionRescheduledEvent))
            {
                Assert.Equal(RefTestSubscriptionService.GlobalTopic, topic);
                var change = Assert.IsType<ExamSessionRescheduled>(RefTestSubscriptions.RefTestsUpdated(envelope));
                Assert.Equal(session, change.SessionId);
                Assert.Throws<InvalidOperationException>(() => RefTestSubscriptions.RefTestUpdated(envelope));
            }
            else
            {
                Assert.Equal(attempt, Assert.IsType<RefTestRescheduled>(
                    RefTestSubscriptions.RefTestUpdated(envelope)).Id);
                Assert.Equal(attempt, Assert.IsType<RefTestRescheduled>(
                    RefTestSubscriptions.RefTestsUpdated(envelope)).Id);
            }
        }
        Assert.Equal(attempt, GetPublishedEvent<RefTestRescheduledEvent>(sender, attempt.ToString()).Id);
        Assert.Equal(attempt, GetPublishedEvent<RefTestRescheduledEvent>(sender, RefTestSubscriptionService.GlobalTopic).Id);
        Assert.Equal(session, GetPublishedEvent<ExamSessionRescheduledEvent>(sender, RefTestSubscriptionService.GlobalTopic).SessionId);
    }

    [Fact]
    public async Task PublicationRefreshKeepsSessionMembershipOffTheListAndSendsOnlyIds()
    {
        var sender = new RecordingTopicEventSender();
        var session = Guid.NewGuid();
        var attempts = new[] { Guid.NewGuid(), Guid.NewGuid() };
        await PublicationPayloads.RefreshAsync(sender, new PublicationScope(session, true, ReleaseAction.Both),
            attempts, TestContext.Current.CancellationToken);

        Assert.Equal(3, sender.Messages.Count);
        foreach (var (topic, message) in sender.Messages)
        {
            var envelope = Assert.IsType<RefTestSubscriptionMessage>(message);
            Assert.Single(envelope.Payload.EnumerateObject());
            if (topic == RefTestSubscriptionService.GlobalTopic)
            {
                var change = Assert.IsType<ExamSessionPublicationChanged>(RefTestSubscriptions.RefTestsUpdated(envelope));
                Assert.Equal(session, change.SessionId);
                Assert.Throws<InvalidOperationException>(() => RefTestSubscriptions.RefTestUpdated(envelope));
            }
            else
            {
                var change = Assert.IsType<RefTestPublicationChanged>(RefTestSubscriptions.RefTestUpdated(envelope));
                Assert.Equal(change.Id.ToString(), topic);
                Assert.Contains(change.Id, attempts);
                Assert.Throws<InvalidOperationException>(() => RefTestSubscriptions.RefTestsUpdated(envelope));
            }
        }

        Assert.Equal(attempts.Select(id => id.ToString()).Prepend(RefTestSubscriptionService.GlobalTopic),
            sender.Messages.Select(message => message.Topic));
    }

    [Fact]
    public async Task StandalonePublicationRefreshUsesTheSameIdOnBothStaffTopics()
    {
        var sender = new RecordingTopicEventSender();
        var id = Guid.NewGuid();
        await PublicationPayloads.RefreshAsync(sender, new PublicationScope(id, false, ReleaseAction.Score),
            [id], TestContext.Current.CancellationToken);
        Assert.Equal(2, sender.Messages.Count);
        foreach (var topic in new[] { RefTestSubscriptionService.GlobalTopic, id.ToString() })
        {
            var message = Assert.Single(sender.Messages, item => item.Topic == topic).Message;
            var envelope = Assert.IsType<RefTestSubscriptionMessage>(message);
            Assert.Single(envelope.Payload.EnumerateObject());
            Assert.Equal(new RefTestPublicationChanged(id), RefTestSubscriptions.RefTestUpdated(envelope));
            Assert.Equal(new RefTestPublicationChanged(id), RefTestSubscriptions.RefTestsUpdated(envelope));
        }
    }

    [Fact]
    public async Task PublicationSubscriptionSchemaExposesOnlyAuthorizedIdsAndProtectsResultFields()
    {
        await using var provider = AuthorizationSchemaTests.BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var executor = await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames),
            TestContext.Current.CancellationToken);
        var attempt = executor.Schema.Types.GetType<IComplexTypeDefinition>(nameof(RefTestPublicationChanged));
        var session = executor.Schema.Types.GetType<IComplexTypeDefinition>(nameof(ExamSessionPublicationChanged));
        var id = Assert.Single(attempt.Fields, f => !f.IsIntrospectionField);
        var sessionId = Assert.Single(session.Fields, f => !f.IsIntrospectionField);
        Assert.Equal("id", id.Name);
        Assert.Equal("sessionId", sessionId.Name);
        Assert.Contains(id.Directives, directive => directive.Definition.Name == "authorize");
        Assert.Contains(sessionId.Directives, directive => directive.Definition.Name == "authorize");

        var completed = executor.Schema.Types.GetType<IComplexTypeDefinition>(nameof(RefTestCompleted));
        foreach (var field in new[] { "questionScore", "questionTotal", "answerScore", "answerTotal",
                     "percentage", "language", "selectedAnswerIds" })
            Assert.Contains(completed.Fields[field].Directives, directive => directive.Definition.Name == "authorize");
    }

    [Fact]
    public async Task ScheduleSubscriptionSchemaExposesOnlyTheApplicableId()
    {
        await using var provider = AuthorizationSchemaTests.BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var executor = await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames),
            TestContext.Current.CancellationToken);
        var attempt = executor.Schema.Types.GetType<IComplexTypeDefinition>(nameof(RefTestRescheduled));
        var session = executor.Schema.Types.GetType<IComplexTypeDefinition>(nameof(ExamSessionRescheduled));
        Assert.Equal("id", Assert.Single(attempt.Fields, f => !f.IsIntrospectionField).Name);
        var id = Assert.Single(session.Fields, f => !f.IsIntrospectionField);
        Assert.Equal("sessionId", id.Name);
        Assert.Contains(id.Directives, directive => directive.Definition.Name == "authorize");
    }

    [Fact]
    public async Task SubscriptionPublishersIncludeTransitionStateAndKeepAnswerIdsDetailOnly()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var eventSender = new RecordingTopicEventSender();
        var subscriptionService = new RefTestSubscriptionService(eventSender, NullLogger<RefTestSubscriptionService>.Instance);
        var refTestId = Guid.NewGuid();
        var titleId = Guid.NewGuid();
        var createdAt = new DateTime(2026, 10, 5, 10, 0, 0, DateTimeKind.Utc);
        var approvedAt = createdAt.AddMinutes(1);
        var scheduledAt = createdAt.AddDays(1);
        var completedAt = createdAt.AddHours(1);
        var selectedAnswerIds = new[] { "question-1:answer-2", "question-2:answer-1" };

        await subscriptionService.PublishRefTestCreatedAsync(
            refTestId,
            "Ada Lovelace",
            "ada@example.org",
            titleId,
            "Season 2026",
            invitationSent: false,
            resultsSent: false,
            sendInvitationsAutomatically: true,
            sendResultsAutomatically: false,
            status: RefTestStatus.Pending,
            numberOfQuestions: 2,
            maxTimeInMinutes: 30,
            firstName: "Ada",
            lastName: "Lovelace",
            createdAt: createdAt,
            scheduledAt: scheduledAt,
            cancellationToken: cancellationToken);
        await subscriptionService.PublishRefTestApprovedAsync(
            refTestId, RefTestStatus.Rejected, RefTestStatus.Pending, approvedAt, createdAt,
            cancellationToken);
        await subscriptionService.PublishRefTestResetAsync(
            refTestId,
            RefTestStatus.Completed,
            RefTestResetType.Hard,
            RefTestStatus.Pending,
            createdAt,
            invitationSent: false,
            cancellationToken: cancellationToken);
        await subscriptionService.PublishRefTestRevivedAsync(
            refTestId, RefTestStatus.Pending, createdAt, invitationSent: false, cancellationToken);
        await subscriptionService.PublishRefTestCompletedAsync(
            refTestId,
            RefTestStatus.Completed,
            completedAt,
            questionScore: 1,
            questionTotal: 2,
            answerScore: 2,
            answerTotal: 3,
            percentage: 50,
            language: "en",
            selectedAnswerIds: selectedAnswerIds,
            cancellationToken: cancellationToken);

        var created = GetPublishedEvent<RefTestCreatedEvent>(eventSender, RefTestSubscriptionService.GlobalTopic);
        Assert.Equal("Ada", created.FirstName);
        Assert.Equal("Lovelace", created.LastName);
        Assert.Equal(createdAt, created.CreatedAt);
        Assert.Equal(scheduledAt, created.ScheduledAt);

        var approved = GetPublishedEvent<RefTestApprovedEvent>(
            eventSender, RefTestSubscriptionService.GlobalTopic);
        Assert.Equal(RefTestStatus.Rejected, approved.OldStatus);
        Assert.Equal(createdAt, approved.CreatedAt);

        var reset = GetPublishedEvent<RefTestResetEvent>(eventSender, RefTestSubscriptionService.GlobalTopic);
        Assert.Equal(RefTestResetType.Hard, reset.ResetType);
        Assert.Equal(RefTestStatus.Pending, reset.Status);
        Assert.Equal(createdAt, reset.CreatedAt);
        Assert.False(reset.InvitationSent);

        var revived = GetPublishedEvent<RefTestRevivedEvent>(
            eventSender, RefTestSubscriptionService.GlobalTopic);
        Assert.Equal(createdAt, revived.CreatedAt);
        Assert.False(revived.InvitationSent);

        var detailCompletion = GetPublishedEvent<RefTestCompletedEvent>(
            eventSender, refTestId.ToString());
        var listCompletion = GetPublishedEvent<RefTestCompletedEvent>(
            eventSender, RefTestSubscriptionService.GlobalTopic);
        Assert.Equal(selectedAnswerIds, detailCompletion.SelectedAnswerIds);
        Assert.Null(listCompletion.SelectedAnswerIds);

        var detailEvent = Assert.IsType<RefTestCompleted>(RefTestSubscriptions.RefTestUpdated(
            RefTestSubscriptionMessage.Create(detailCompletion)));
        var listEvent = Assert.IsType<RefTestCompleted>(RefTestSubscriptions.RefTestsUpdated(
            RefTestSubscriptionMessage.Create(listCompletion)));
        Assert.Equal(selectedAnswerIds, detailEvent.SelectedAnswerIds);
        Assert.Null(listEvent.SelectedAnswerIds);

        var approvedDetailEvent = Assert.IsType<RefTestApproved>(RefTestSubscriptions.RefTestUpdated(
            RefTestSubscriptionMessage.Create(approved)));
        var approvedListEvent = Assert.IsType<RefTestApproved>(RefTestSubscriptions.RefTestsUpdated(
            RefTestSubscriptionMessage.Create(approved)));
        Assert.Equal(RefTestStatus.Rejected, approvedDetailEvent.OldStatus);
        Assert.Equal(RefTestStatus.Rejected, approvedListEvent.OldStatus);
    }

    private static RefTest NewRefTest(Guid titleId) =>
        RefTest.Create(
            titleId,
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 10,
            maxTimeInMinutes: 30,
            questionIds: ["q1", "q2"],
            sendInvitationAutomatically: false,
            sendResultsAutomatically: true);

    private static TEvent GetPublishedEvent<TEvent>(
        RecordingTopicEventSender eventSender,
        string topic)
        where TEvent : class
    {
        var envelope = Assert.IsType<RefTestSubscriptionMessage>(eventSender.Messages.Single(message =>
            message.Topic == topic &&
            message.Message is RefTestSubscriptionMessage candidate &&
            candidate.EventType == typeof(TEvent).Name).Message);
        return Assert.IsType<TEvent>(envelope.DeserializeEvent());
    }

    private static async Task<Guid> SeedTitleAsync(
        SqliteTestDatabase database,
        CancellationToken cancellationToken)
    {
        await using var context = database.CreateContext();
        var title = RefTestTitle.Create("Season 2026");
        context.RefTestTitles.Add(title);
        await context.SaveChangesAsync(cancellationToken);
        return title.Id;
    }

    private static ServiceProvider CreateAuthorizationProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTaskBasedAuthorization();
        return services.BuildServiceProvider();
    }

    private static ClaimsPrincipal AuthenticatedUser() =>
        new(new ClaimsIdentity([new Claim("sub", "auth0|subscription-test")], "unit-test"));

    private static IReadOnlySet<string> PermissionSet(params string[] permissions) =>
        new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase);

    private sealed class FakePermissionSnapshotService : IPermissionSnapshotService
    {
        private readonly Queue<IReadOnlySet<string>?> _snapshots;

        public FakePermissionSnapshotService(params IReadOnlySet<string>?[] snapshots) =>
            _snapshots = new Queue<IReadOnlySet<string>?>(snapshots);

        public int Calls { get; private set; }

        public Task<IReadOnlySet<string>?> GetCurrentPermissionsAsync(
            ClaimsPrincipal user,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(_snapshots.Dequeue());
        }

        public Task<IReadOnlySet<string>?> RefreshForSubjectAsync(
            ClaimsPrincipal user,
            CancellationToken cancellationToken) =>
            GetCurrentPermissionsAsync(user, cancellationToken);
    }

    [Fact]
    public async Task APublishFailureAfterCommitIsSwallowedButCancellationStillPropagates()
    {
        var subscriptionService = new RefTestSubscriptionService(
            new FailingTopicEventSender(), NullLogger<RefTestSubscriptionService>.Instance);

        await subscriptionService.PublishRefTestDeletedAsync(
            Guid.NewGuid(), RefTestStatus.Pending, TestContext.Current.CancellationToken);

        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            subscriptionService.PublishRefTestDeletedAsync(Guid.NewGuid(), RefTestStatus.Pending, cancelled.Token));
    }

    internal sealed class FailingTopicEventSender : ITopicEventSender
    {
        public int Calls { get; private set; }

        public ValueTask SendAsync<TMessage>(
            string topicName,
            TMessage message,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            throw new InvalidOperationException("Redis is unavailable");
        }

        public ValueTask CompleteAsync(string topicName) => ValueTask.CompletedTask;
    }

    private sealed class RecordingTopicEventSender : ITopicEventSender
    {
        public List<(string Topic, object Message)> Messages { get; } = [];

        public ValueTask SendAsync<TMessage>(
            string topicName,
            TMessage message,
            CancellationToken cancellationToken = default)
        {
            Messages.Add((topicName, message!));
            return ValueTask.CompletedTask;
        }

        public ValueTask CompleteAsync(string topicName) => ValueTask.CompletedTask;
    }
}
