using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Subscriptions;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using static Handball.Belgium.RefTestManagement.UnitTests.RefTestSubscriptionStreamTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureSubscriptionTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task DeniedAdmissionNeverSubscribesToTheStaffTopic(bool list, bool outage)
    {
        var store = new LiveStore { Enabled = false, Outage = outage };
        var receiver = new FakeReceiver(new FakeSource());
        await using var events = Subscribe(list, receiver, store);
        Assert.False(await events.MoveNextAsync());
        Assert.Equal(1, store.Reads);
        Assert.Equal(0, receiver.Subscriptions);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RevocationOrOutageDropsAlreadyBufferedEventsAndClosesOnce(bool list, bool outage)
    {
        var store = new LiveStore();
        var source = new FakeSource();
        var change = RefTestSubscriptionMessage.Create(new RefTestRescheduledEvent(Guid.NewGuid()));
        source.Pipe.Writer.TryWrite(change);
        source.Pipe.Writer.TryWrite(change);
        await using var events = Subscribe(list, new FakeReceiver(source), store);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal(change, events.Current);
        Assert.Equal(2, store.Reads);

        store.Outage = outage;
        store.Enabled = false;
        Assert.False(await events.MoveNextAsync());
        Assert.Equal(3, store.Reads);
        Assert.Equal(1, source.DisposeCount);
        Assert.False(source.Pipe.Writer.TryWrite(change));
    }

    [Theory]
    [InlineData(Permissions.RefTests.ViewDetail)]
    [InlineData(Permissions.RefTests.ViewExamSession)]
    public async Task PauseDuringAnAdditionalGrantCheckDropsTheCurrentEvent(string pauseDuring)
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new LiveStore();
        var source = new FakeSource();
        object change = pauseDuring == Permissions.RefTests.ViewDetail
            ? new RefTestCompletedEvent(Guid.NewGuid(), RefTestStatus.Completed,
                DateTime.UnixEpoch, 1, 2, 2, 4, 50, "en", null)
            : new ExamSessionRescheduledEvent(Guid.NewGuid());
        source.Pipe.Writer.TryWrite(RefTestSubscriptionMessage.Create(change));
        source.Pipe.Writer.Complete();
        await using var events = RefTestSubscriptions.SubscribeToRefTestsUpdated(
            new ClaimsPrincipal(), new FakeReceiver(source), new PausingVerifier(store, pauseDuring),
            FeatureCreationTests.Access(store), TimeProvider.System, ct).GetAsyncEnumerator(ct);

        Assert.False(await events.MoveNextAsync());
        Assert.False(store.Enabled);
        Assert.Equal(1, source.DisposeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdleDenialClosesThePendingReadWithoutWaitingForAnEvent(bool outage)
    {
        using var guard = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        guard.CancelAfter(TimeSpan.FromSeconds(10));
        var store = new LiveStore();
        var source = new FakeSource();
        var events = RefTestSubscriptions.StreamWhilePermitted(
            RefTestSubscriptionService.GlobalTopic, Permissions.RefTests.ViewList, new ClaimsPrincipal(),
            new FakeReceiver(source), new Grants(Permissions.RefTests.ViewList), FeatureCreationTests.Access(store),
            TimeProvider.System, TimeSpan.FromMilliseconds(50), guard.Token);
        await using var reader = events.GetAsyncEnumerator(guard.Token);
        var pending = reader.MoveNextAsync();
        Assert.False(pending.IsCompleted);
        store.Outage = outage;
        store.Enabled = false;
        Assert.False(await pending);
        Assert.True(store.Reads >= 2);
        Assert.Equal(1, source.DisposeCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReviewFollowsTheCurrentSelectionPerDeliveryWithoutChangingTheSharedEvent(bool list)
    {
        var store = new LiveStore();
        var source = new FakeSource();
        var completion = new RefTestCompletedEvent(Guid.NewGuid(), RefTestStatus.Completed,
            DateTime.UnixEpoch, 1, 2, 2, 4, 50, "en", ["q1:a1"]);
        var shared = RefTestSubscriptionMessage.Create(completion);
        foreach (var _ in Enumerable.Range(0, 3))
            source.Pipe.Writer.TryWrite(shared);
        source.Pipe.Writer.Complete();
        await using var events = Subscribe(list, new FakeReceiver(source), store);
        foreach (var review in new[] { true, false, true })
        {
            store.Review = review;
            Assert.True(await events.MoveNextAsync());
            var raw = Assert.IsType<RefTestCompletedEvent>(events.Current.DeserializeEvent());
            var result = Assert.IsType<RefTestCompleted>(list
                ? RefTestSubscriptions.RefTestsUpdated(events.Current)
                : RefTestSubscriptions.RefTestUpdated(events.Current));
            Assert.Equal(completion.Percentage, result.Percentage);
            Assert.Equal(completion.AnswerTotal, result.AnswerTotal);
            var expected = review && !list ? completion.SelectedAnswerIds : null;
            Assert.Equal(expected, raw.SelectedAnswerIds);
            Assert.Equal(expected, result.SelectedAnswerIds);
            Assert.Equal(completion.SelectedAnswerIds,
                Assert.IsType<RefTestCompletedEvent>(shared.DeserializeEvent()).SelectedAnswerIds);
        }
        Assert.False(await events.MoveNextAsync());
    }

    private static IAsyncEnumerator<RefTestSubscriptionMessage> Subscribe(bool list, FakeReceiver receiver,
        LiveStore store)
    {
        var ct = TestContext.Current.CancellationToken;
        var grants = new Grants(Permissions.RefTests.ViewDetail, Permissions.RefTests.ViewList);
        var features = FeatureCreationTests.Access(store);
        var events = list
            ? RefTestSubscriptions.SubscribeToRefTestsUpdated(
                new ClaimsPrincipal(), receiver, grants, features, TimeProvider.System, ct)
            : RefTestSubscriptions.SubscribeToRefTestUpdated(
                Guid.NewGuid(), new ClaimsPrincipal(), receiver, grants, features, TimeProvider.System, ct);
        return events.GetAsyncEnumerator(ct);
    }

    private sealed class PausingVerifier(LiveStore store, string pauseDuring) : ILivePermissionVerifier
    {
        public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
            CancellationToken cancellationToken = default)
        {
            if (requiredPermission == pauseDuring)
                store.Enabled = false;
            return Task.FromResult(true);
        }
    }

    private sealed class LiveStore : ISettingsStore
    {
        public int Reads { get; private set; }
        public bool Enabled { get; set; } = true;
        public bool Review { get; set; } = true;
        public bool Outage { get; set; }

        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            Reads++;
            if (Outage) throw new InvalidOperationException();
            return FeatureCreationTests.Reader(SettingsBaseline.Default.Values with
            {
                Features = FeatureSelection.Defaults.With(SettingId.FeatureStaffLiveUpdates, Enabled)
                    .With(SettingId.FeatureStaffQuestionReview, Review)
            }).ReadAsync(ct);
        }

        public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct) =>
            throw new NotSupportedException();
    }
}
