using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using Handball.Belgium.RefTestManagement.Api.Graphql.Subscriptions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Execution;
using HotChocolate.Subscriptions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestSubscriptionStreamTests
{
    private static readonly TimeSpan FastInterval = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan LongInterval = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task ListOnlyReceivesStatusAndTimeWhenDetailAccessIsRevokedBetweenEvents()
    {
        var source = new FakeSource();
        var verifier = new Grants(Permissions.RefTests.ViewList, Permissions.RefTests.ViewDetail);
        var id = Guid.NewGuid();
        var completed = new RefTestCompletedEvent(id, RefTestStatus.Completed,
            new DateTime(2026, 12, 1, 15, 0, 0, DateTimeKind.Utc), 1, 2, 2, 4, 50, "en", ["q1:a1"]);
        foreach (var change in new object[] { completed, completed, new RefTestResultSentEvent(id, completed.CompletedAt) })
            source.Pipe.Writer.TryWrite(RefTestSubscriptionMessage.Create(change));
        source.Pipe.Writer.Complete();

        var ct = TestContext.Current.CancellationToken;
        await using var events = RefTestSubscriptions.SubscribeToRefTestsUpdated(
            new ClaimsPrincipal(), new FakeReceiver(source), verifier, FeatureCreationTests.Access(), TimeProvider.System, ct)
            .GetAsyncEnumerator(ct);
        Assert.True(await events.MoveNextAsync());
        var detailed = Assert.IsType<RefTestCompleted>(RefTestSubscriptions.RefTestsUpdated(events.Current));
        Assert.Equal(completed.Percentage, detailed.Percentage);
        Assert.Null(detailed.SelectedAnswerIds);

        verifier.Permissions.Remove(Permissions.RefTests.ViewDetail);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(["Id", "Status", "CompletedAt"], events.Current.Payload.EnumerateObject().Select(p => p.Name));
        var summary = Assert.IsType<RefTestCompleted>(RefTestSubscriptions.RefTestsUpdated(events.Current));
        Assert.Equal(new RefTestCompleted(id, completed.Status, completed.CompletedAt,
            null, null, null, null, null, null, null), summary);
        Assert.False(await events.MoveNextAsync());
    }

    [Fact]
    public async Task PublicationRefreshRequiresLiveDetailAndScopedSessionAccessWithoutEndingListAccess()
    {
        var source = new FakeSource();
        var verifier = new Grants(Permissions.RefTests.ViewList, Permissions.RefTests.ViewDetail,
            Permissions.RefTests.ViewExamSession);
        var session = new ExamSessionPublicationChanged(Guid.NewGuid());
        var attempt = new RefTestPublicationChanged(Guid.NewGuid());
        var schedule = new RefTestRescheduledEvent(Guid.NewGuid());
        foreach (var change in new object[] { session, session, attempt, attempt, schedule })
            source.Pipe.Writer.TryWrite(RefTestSubscriptionMessage.Create(change));
        source.Pipe.Writer.Complete();

        var ct = TestContext.Current.CancellationToken;
        await using var events = RefTestSubscriptions.SubscribeToRefTestsUpdated(
            new ClaimsPrincipal(), new FakeReceiver(source), verifier, FeatureCreationTests.Access(), TimeProvider.System, ct)
            .GetAsyncEnumerator(ct);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(session, RefTestSubscriptions.RefTestsUpdated(events.Current));
        verifier.Permissions.Remove(Permissions.RefTests.ViewExamSession);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(attempt, RefTestSubscriptions.RefTestsUpdated(events.Current));
        verifier.Permissions.Remove(Permissions.RefTests.ViewDetail);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(schedule, events.Current.DeserializeEvent());
        Assert.False(await events.MoveNextAsync());
    }

    [Theory]
    [InlineData(Permissions.RefTests.ViewList)]
    [InlineData(Permissions.RefTests.ViewExamSession)]
    [InlineData(Permissions.RefTests.ViewDetail)]
    public async Task SessionAttemptRefreshRechecksAllThreeGrantsOnTheDetailTopic(string revoked)
    {
        var source = new FakeSource();
        var verifier = new Grants(Permissions.RefTests.ViewList, Permissions.RefTests.ViewDetail,
            Permissions.RefTests.ViewExamSession);
        var id = Guid.NewGuid();
        var change = RefTestSubscriptionMessage.Create(new SessionAttemptPublicationChanged(id));
        source.Pipe.Writer.TryWrite(change);
        source.Pipe.Writer.TryWrite(change);
        source.Pipe.Writer.Complete();

        var ct = TestContext.Current.CancellationToken;
        await using var events = RefTestSubscriptions.SubscribeToRefTestUpdated(
            id, new ClaimsPrincipal(), new FakeReceiver(source), verifier, FeatureCreationTests.Access(), TimeProvider.System, ct)
            .GetAsyncEnumerator(ct);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(new RefTestPublicationChanged(id), RefTestSubscriptions.RefTestUpdated(events.Current));
        verifier.Permissions.Remove(revoked);
        Assert.False(await events.MoveNextAsync());
    }

    [Fact]
    public async Task SessionChangesRequireLiveSessionDetailWithoutEndingListAccess()
    {
        var source = new FakeSource();
        var first = new ExamSessionRescheduledEvent(Guid.NewGuid());
        var revoked = new ExamSessionRescheduledEvent(Guid.NewGuid());
        var attempt = new RefTestRescheduledEvent(Guid.NewGuid());
        foreach (var change in new object[] { first, revoked, attempt })
            source.Pipe.Writer.TryWrite(RefTestSubscriptionMessage.Create(change));
        source.Pipe.Writer.Complete();

        var verifier = new SessionVerifier();
        var received = new List<object>();
        await foreach (var message in RefTestSubscriptions.SubscribeToRefTestsUpdated(
                           new ClaimsPrincipal(), new FakeReceiver(source), verifier, FeatureCreationTests.Access(), TimeProvider.System,
                           TestContext.Current.CancellationToken))
            received.Add(message.DeserializeEvent());

        Assert.Collection(received,
            item => Assert.Equal(first, Assert.IsType<ExamSessionRescheduledEvent>(item)),
            item => Assert.Equal(attempt, Assert.IsType<RefTestRescheduledEvent>(item)));
        Assert.Equal(2, verifier.SessionChecks);
    }

    [Fact]
    public async Task LossOfListAccessBlocksSessionChangeImmediately()
    {
        var source = new FakeSource();
        source.Pipe.Writer.TryWrite(RefTestSubscriptionMessage.Create(new ExamSessionRescheduledEvent(Guid.NewGuid())));
        source.Pipe.Writer.Complete();
        var verifier = new ScriptedVerifier(call => call == 0);
        var stream = RefTestSubscriptions.SubscribeToRefTestsUpdated(
            new ClaimsPrincipal(), new FakeReceiver(source), verifier, FeatureCreationTests.Access(), TimeProvider.System,
            TestContext.Current.CancellationToken);
        await using var events = stream.GetAsyncEnumerator(TestContext.Current.CancellationToken);
        Assert.False(await events.MoveNextAsync());
        Assert.Equal(2, verifier.Calls);
    }

    [Fact]
    public async Task DeniedUpFrontYieldsNothingAndCompletes()
    {
        var verifier = new ScriptedVerifier(_ => false);

        var received = await ConsumeAsync(new FakeSource(), verifier, FastInterval);

        Assert.Empty(received);
        Assert.Equal(1, verifier.Calls);
    }

    [Fact]
    public async Task RevocationWhileIdleEndsStreamWithinOneInterval()
    {
        // Initial check allowed; every timer re-check after that is denied. No events are sent.
        var verifier = new ScriptedVerifier(call => call == 0);

        var received = await ConsumeAsync(new FakeSource(), verifier, FastInterval);

        Assert.Empty(received);
        Assert.True(verifier.Calls >= 2);
    }

    [Fact]
    public async Task EventsBeforeRevocationAreDeliveredAndNoneAfter()
    {
        // Allowed for the admission check and first two events only.
        var verifier = new ScriptedVerifier(call => call < 3);
        var source = new FakeSource();

        var received = await ConsumeAsync(
            source,
            verifier,
            LongInterval,
            feed: async s =>
            {
                for (var i = 1; i <= 4; i++)
                    await s.Pipe.Writer.WriteAsync(Message(i));
            });

        Assert.Equal([1, 2], received);
    }

    [Fact]
    public async Task AdmissionAndEveryEventRequireFreshPermissionEvenDuringABurst()
    {
        var verifier = new ScriptedVerifier(_ => true);
        var source = new FakeSource();

        var received = await ConsumeAsync(
            source,
            verifier,
            LongInterval,
            take: 5,
            feed: async s =>
            {
                for (var i = 1; i <= 5; i++)
                    await s.Pipe.Writer.WriteAsync(Message(i));
            });

        Assert.Equal([1, 2, 3, 4, 5], received);
        Assert.Equal(6, verifier.Calls);
    }

    [Fact]
    public async Task ProviderFailureDuringEventCheckFailsClosed()
    {
        // The live verifier returns false on timeout or provider error, so the stream must end.
        var verifier = new ScriptedVerifier(call => call == 0);
        var source = new FakeSource();

        var received = await ConsumeAsync(
            source,
            verifier,
            LongInterval,
            feed: async s => await s.Pipe.Writer.WriteAsync(Message(1)));

        Assert.Empty(received);
    }

    [Fact]
    public async Task TeardownFaultFromPendingReadDoesNotReplaceConsumerStop()
    {
        // The consumer stops after one message while a read is pending. Disposing the source
        // faults that read. The fault must be swallowed, not thrown out of the consumer's loop.
        var verifier = new ScriptedVerifier(_ => true);
        var source = new FakeSource { DisposeFault = new InvalidOperationException("dispose failed") };

        var received = await ConsumeAsync(
            source,
            verifier,
            LongInterval,
            take: 1,
            feed: s =>
            {
                s.Pipe.Writer.TryWrite(Message(1));
                return Task.CompletedTask;
            });

        Assert.Equal([1], received);
    }

    private static RefTestSubscriptionMessage Message(int index) =>
        new("Test", JsonSerializer.SerializeToElement(new { Index = index }));

    private static async Task<List<int>> ConsumeAsync(
        FakeSource source,
        ScriptedVerifier verifier,
        TimeSpan recheckInterval,
        int? take = null,
        Func<FakeSource, Task>? feed = null)
    {
        using var guard = new CancellationTokenSource(Guard);
        var stream = RefTestSubscriptions.StreamWhilePermitted(
            "topic",
            "permission",
            new ClaimsPrincipal(new ClaimsIdentity()),
            new FakeReceiver(source),
            verifier,
            FeatureCreationTests.Access(),
            TimeProvider.System,
            recheckInterval,
            guard.Token);

        var feeding = feed?.Invoke(source) ?? Task.CompletedTask;
        var received = new List<int>();
        await foreach (var message in stream)
        {
            received.Add(message.Payload.GetProperty("Index").GetInt32());
            if (take is not null && received.Count >= take)
                break;
        }

        await feeding;
        return received;
    }

    internal sealed class Grants(params string[] permissions) : ILivePermissionVerifier
    {
        internal HashSet<string> Permissions { get; } = [.. permissions];

        public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
            CancellationToken cancellationToken = default) => Task.FromResult(Permissions.Contains(requiredPermission));
    }

    private sealed class SessionVerifier : ILivePermissionVerifier
    {
        public int SessionChecks { get; private set; }

        public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(requiredPermission == Permissions.RefTests.ViewList ||
                requiredPermission == Permissions.RefTests.ViewExamSession && ++SessionChecks == 1);
    }

    private sealed class ScriptedVerifier(Func<int, bool> decide) : ILivePermissionVerifier
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<bool> HasPermissionAsync(
            ClaimsPrincipal user,
            string requiredPermission,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(decide(Interlocked.Increment(ref _calls) - 1));
    }

    internal sealed class FakeSource : ISourceStream<RefTestSubscriptionMessage>
    {
        public int DisposeCount { get; private set; }

        public Channel<RefTestSubscriptionMessage> Pipe { get; } =
            Channel.CreateUnbounded<RefTestSubscriptionMessage>();

        /// <summary>When set, disposing the source faults any pending read with this exception.</summary>
        public Exception? DisposeFault { get; init; }

        public async IAsyncEnumerable<RefTestSubscriptionMessage> ReadEventsAsync()
        {
            await foreach (var message in Pipe.Reader.ReadAllAsync())
                yield return message;
        }

        async IAsyncEnumerable<object?> ISourceStream.ReadEventsAsync()
        {
            await foreach (var message in Pipe.Reader.ReadAllAsync())
                yield return message;
        }

        public ValueTask DisposeAsync()
        {
            DisposeCount++;
            Pipe.Writer.TryComplete(DisposeFault);
            return ValueTask.CompletedTask;
        }
    }

    internal sealed class FakeReceiver(FakeSource source) : ITopicEventReceiver
    {
        public int Subscriptions { get; private set; }

        public ValueTask<ISourceStream<TMessage>> SubscribeAsync<TMessage>(
            string topic,
            CancellationToken cancellationToken)
        {
            Subscriptions++;
            return ValueTask.FromResult((ISourceStream<TMessage>)(object)source);
        }

        public ValueTask<ISourceStream<TMessage>> SubscribeAsync<TMessage>(
            string topic,
            int? capacity,
            TopicBufferFullMode? bufferFullMode,
            CancellationToken cancellationToken) =>
            SubscribeAsync<TMessage>(topic, cancellationToken);
    }
}
