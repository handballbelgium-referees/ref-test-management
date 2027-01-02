using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Api.Graphql.Subscriptions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using StackExchange.Redis;
using DotNet.Testcontainers.Builders;
using Testcontainers.Redis;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RedisRefTestSessionServiceTests
{
    [Fact]
    public async Task TheLockIsSharedAcrossReplicasAndOnlyItsHolderCanRenewOrReleaseIt()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var redis = await StartRedisAsync(cancellationToken);
        using var connectionA = await ConnectAsync(redis);
        using var connectionB = await ConnectAsync(redis);
        var replicaA = NewService(connectionA, TimeSpan.FromMinutes(1));
        var replicaB = NewService(connectionB, TimeSpan.FromMinutes(1));

        Assert.True(await replicaA.TryAcquireSessionAsync("ref-test", "tab-1", cancellationToken));
        Assert.False(await replicaB.TryAcquireSessionAsync("ref-test", "tab-2", cancellationToken));
        Assert.True(await replicaB.TryAcquireSessionAsync("other-ref-test", "tab-2", cancellationToken));

        Assert.True(await replicaB.RenewSessionAsync("ref-test", "tab-1", cancellationToken));
        Assert.False(await replicaB.RenewSessionAsync("ref-test", "tab-2", cancellationToken));

        await replicaB.ReleaseSessionAsync("ref-test", "tab-2");
        Assert.False(await replicaB.TryAcquireSessionAsync("ref-test", "tab-2", cancellationToken));

        await replicaB.ReleaseSessionAsync("ref-test", "tab-1");
        Assert.True(await replicaB.TryAcquireSessionAsync("ref-test", "tab-2", cancellationToken));
    }

    [Fact]
    public async Task CorrectionAllowsImmediateAccessOnAnotherReplicaAndLateDisconnectKeepsTheNewLease()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var redis = await StartRedisAsync(ct);
        using var connectionA = await ConnectAsync(redis);
        using var connectionB = await ConnectAsync(redis);
        var replicaA = NewService(connectionA, TimeSpan.FromMinutes(1));
        var replicaB = NewService(connectionB, TimeSpan.FromMinutes(1));
        var clock = new RefreshClock();
        var keys = new EphemeralDataProtectionProvider();
        var sessionsA = new RefTestSessionTokenService(keys, clock);
        var sessionsB = new RefTestSessionTokenService(keys, clock);

        using var database = SqliteTestDatabase.Create();
        await using var editor = database.CreateContext();
        var title = RefTestTitle.Create("Lease test");
        var attempt = RefTest.Create(title.Id, "Test", "Participant", "first@example.org",
            1, 30, ["q1"], sendInvitationAutomatically: false, sendResultsAutomatically: false,
            now: clock.GetUtcNow().UtcDateTime);
        var invitation = attempt.GetIssuedToken();
        var originalKey = attempt.ParticipantLeaseKey();
        editor.RefTestTitles.Add(title);
        editor.RefTests.Add(attempt);
        await editor.SaveChangesAsync(ct);
        await PrivacyNoticeTestData.ConfirmAsync(editor, attempt, clock.GetUtcNow().UtcDateTime);

        await using var contextA = database.CreateContext();
        await using var contextB = database.CreateContext();
        var exchanged = await RefTestLifecycleMutations.CreateRefTestSessionAsync(invitation, contextB, sessionsB, ct, clock);
        using var disconnect = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var original = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            exchanged.SessionToken, "tab-1", contextA, replicaA, sessionsA, clock, disconnect.Token)
            .GetAsyncEnumerator(disconnect.Token);
        Assert.True(await original.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, original.Current.Status);

        await using var contender = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            invitation, "tab-2", contextB, replicaB, sessionsB, clock, ct).GetAsyncEnumerator(ct);
        Assert.True(await contender.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Blocked, contender.Current.Status);
        Assert.Equal(1, clock.RefreshDelays);
        Assert.False(await contender.MoveNextAsync());

        attempt.UpdateBasicDetails(attempt.FirstName, attempt.LastName, "corrected@example.org");
        var replacement = attempt.GetIssuedToken();
        await editor.SaveChangesAsync(ct);
        Assert.False(await replicaB.TryAcquireSessionAsync(originalKey, "tab-2", ct));

        // Reuse the browser's session ID so owner comparison alone cannot mask a release of the wrong generation.
        await using var current = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            replacement, "tab-1", contextB, replicaB, sessionsB, clock, ct).GetAsyncEnumerator(ct);
        Assert.True(await current.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, current.Current.Status);
        Assert.Equal(1, clock.RefreshDelays);

        var pending = original.MoveNextAsync().AsTask();
        disconnect.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.False(await replicaB.RenewSessionAsync(originalKey, "tab-1", ct));
        Assert.True(await replicaA.RenewSessionAsync(attempt.ParticipantLeaseKey(), "tab-1", ct));
        Assert.False(await replicaA.TryAcquireSessionAsync(attempt.ParticipantLeaseKey(), "tab-2", ct));
    }

    [Fact]
    public async Task AnUnrenewedLeaseExpiresAndItsFormerHolderCannotTakeItBack()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var redis = await StartRedisAsync(cancellationToken);
        using var connection = await ConnectAsync(redis);
        var service = NewService(connection, TimeSpan.FromMilliseconds(300));

        Assert.True(await service.TryAcquireSessionAsync("ref-test", "crashed-tab", cancellationToken));
        await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);

        Assert.True(await service.TryAcquireSessionAsync("ref-test", "new-tab", cancellationToken));
        Assert.False(await service.RenewSessionAsync("ref-test", "crashed-tab", cancellationToken));
        await service.ReleaseSessionAsync("ref-test", "crashed-tab");
        Assert.True(await service.RenewSessionAsync("ref-test", "new-tab", cancellationToken));
    }

    private static async Task<RedisContainer> StartRedisAsync(CancellationToken cancellationToken)
    {
        var redis = new RedisBuilder("redis:latest")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
            .Build();
        await redis.StartAsync(cancellationToken);
        return redis;
    }

    private static async Task<ConnectionMultiplexer> ConnectAsync(RedisContainer redis)
    {
        var options = ConfigurationOptions.Parse(redis.GetConnectionString());
        options.AbortOnConnectFail = false;
        return await ConnectionMultiplexer.ConnectAsync(options);
    }

    private static RedisRefTestSessionService NewService(IConnectionMultiplexer redis, TimeSpan lease) =>
        new(redis, new TestHostEnvironment(), NullLogger<RedisRefTestSessionService>.Instance, lease);

    private sealed class RefreshClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 5, 10, 0, 0, TimeSpan.Zero);
        public int RefreshDelays { get; private set; }
        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Advance only the one-shot refresh grace. Keep both streams open until the simulated disconnect.
            if (period != Timeout.InfiniteTimeSpan)
                return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
            RefreshDelays++;
            _now += dueTime;
            return base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "RefTestManagement";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
