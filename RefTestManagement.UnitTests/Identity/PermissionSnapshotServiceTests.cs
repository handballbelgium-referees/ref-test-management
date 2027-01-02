using System.Net;
using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PermissionSnapshotServiceTests
{
    [Fact]
    public async Task ConfiguredCacheLifetimeRefreshesAtConfiguredBoundary()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-04T17:00:00Z"));
        IReadOnlySet<string> currentPermissions = Set("ref-tests:create");
        var managementService = new FakeIdentityPermissionSync((_, _) =>
            Task.FromResult(currentPermissions));
        using var provider = CreateProvider(managementService, clock, permissionCacheSeconds: 30);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        var user = AuthenticatedUser("auth0|short-cache-test");

        await permissionService.GetCurrentPermissionsAsync(user, cancellationToken);

        currentPermissions = Set("ref-tests:view-list");
        clock.Advance(TimeSpan.FromSeconds(30) - TimeSpan.FromTicks(1));
        var stillFresh = await permissionService.GetCurrentPermissionsAsync(user, cancellationToken);
        Assert.Contains("ref-tests:create", stillFresh!);
        Assert.Equal(1, managementService.PermissionCalls);

        clock.Advance(TimeSpan.FromTicks(1));
        var refreshed = await permissionService.GetCurrentPermissionsAsync(user, cancellationToken);
        Assert.Contains("ref-tests:view-list", refreshed!);
        Assert.Equal(2, managementService.PermissionCalls);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    public void NonPositiveCacheLifetimeIsRejected(string value)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection([new KeyValuePair<string, string?>(
                "Identity:PermissionCacheSeconds", value)])
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(new ManualTimeProvider(DateTimeOffset.UtcNow));
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IIdentityPermissionSync>(new FakeIdentityPermissionSync((_, _) =>
            Task.FromResult(Set())));
        services.AddSingleton<IPermissionSnapshotService, PermissionSnapshotService>();
        using var provider = services.BuildServiceProvider();

        Assert.Throws<InvalidOperationException>(() =>
            provider.GetRequiredService<IPermissionSnapshotService>());
    }

    [Fact]
    public async Task SnapshotRefreshesAtFourMinuteBoundaryAndPicksUpRevocation()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-04T17:00:00Z"));
        IReadOnlySet<string> currentPermissions = Set("ref-tests:create");
        var managementService = new FakeIdentityPermissionSync((_, _) =>
            Task.FromResult(currentPermissions));
        using var provider = CreateProvider(managementService, clock);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        var user = AuthenticatedUser("auth0|freshness-test");

        var initial = await permissionService.GetCurrentPermissionsAsync(user, cancellationToken);
        Assert.Contains("ref-tests:create", initial!);

        currentPermissions = Set("ref-tests:view-list");
        clock.Advance(TimeSpan.FromMinutes(4) - TimeSpan.FromTicks(1));
        var stillFresh = await permissionService.GetCurrentPermissionsAsync(user, cancellationToken);
        Assert.Contains("ref-tests:create", stillFresh!);
        Assert.Equal(1, managementService.PermissionCalls);

        clock.Advance(TimeSpan.FromTicks(1));
        var refreshed = await permissionService.GetCurrentPermissionsAsync(user, cancellationToken);
        Assert.Contains("ref-tests:view-list", refreshed!);
        Assert.DoesNotContain("ref-tests:create", refreshed!);
        Assert.Equal(2, managementService.PermissionCalls);
    }

    [Fact]
    public async Task SameSubjectFromDifferentIssuersIsCachedSeparately()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-04T17:00:00Z"));
        var managementService = new FakeIdentityPermissionSync((_, _) =>
            Task.FromResult(Set("ref-tests:view-list")));
        using var provider = CreateProvider(managementService, clock);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        const string subject = "shared-subject-id";

        await permissionService.GetCurrentPermissionsAsync(
            IssuedUser(subject, "Auth0"), cancellationToken);
        await permissionService.GetCurrentPermissionsAsync(
            IssuedUser(subject, "Keycloak"), cancellationToken);
        await permissionService.GetCurrentPermissionsAsync(
            IssuedUser(subject, "Keycloak"), cancellationToken);

        Assert.Equal(2, managementService.PermissionCalls);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData((HttpStatusCode)600)]
    [InlineData(null)]
    public async Task FailedRefreshNeverReturnsStaleGrantsAndSuppressesImmediateRetries(
        HttpStatusCode? statusCode)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-04T17:00:00Z"));
        const string sentinelSubject = "sentinel-subject-never-log";
        const string sentinelToken = "sentinel-token-never-log";
        const string sentinelExceptionText =
            "sentinel-exception-never-log https://sentinel.invalid/?access_token=sentinel-token-never-log";
        using var logger = new DiagnosticCapture();
        var shouldFail = false;
        var managementService = new FakeIdentityPermissionSync((_, _) =>
            shouldFail
                ? Task.FromException<IReadOnlySet<string>>(
                    new HttpRequestException(sentinelExceptionText, null, statusCode))
                : Task.FromResult(Set("ref-tests:delete")));
        using var provider = CreateProvider(managementService, clock, logger);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        var user = AuthenticatedUser(
            sentinelSubject,
            new Claim("access_token", sentinelToken));

        Assert.Contains(
            "ref-tests:delete",
            (await permissionService.GetCurrentPermissionsAsync(user, cancellationToken))!);
        clock.Advance(TimeSpan.FromMinutes(4));
        shouldFail = true;
        using var request = DiagnosticReference.Begin();

        Assert.Null(await permissionService.GetCurrentPermissionsAsync(user, cancellationToken));
        Assert.Null(await permissionService.GetCurrentPermissionsAsync(user, cancellationToken));
        Assert.Equal(2, managementService.PermissionCalls);

        var log = AssertDiagnostic(logger, "IDENTITY_UNAVAILABLE", "Unavailable");
        Assert.True(Equals(DiagnosticReference.Current.Value, log.Fields["Reference"]));
        Assert.Equal((int?)statusCode is >= 100 and <= 599 ? (int?)statusCode : null, log.Fields["Status"]);
        Assert.False(log.Rendered.Contains(sentinelSubject, StringComparison.Ordinal));
        Assert.False(log.Rendered.Contains(sentinelToken, StringComparison.Ordinal));
        Assert.False(log.Rendered.Contains(sentinelExceptionText, StringComparison.Ordinal));

        clock.Advance(TimeSpan.FromSeconds(30));
        shouldFail = false;
        var recovered = await permissionService.GetCurrentPermissionsAsync(user, cancellationToken);

        Assert.Contains("ref-tests:delete", recovered!);
        Assert.Equal(3, managementService.PermissionCalls);
    }

    [Fact]
    public async Task MissingSubjectFailsClosedAndLogsOnlyTheFailureCategory()
    {
        using var logger = new DiagnosticCapture();
        var managementService = new FakeIdentityPermissionSync((_, _) =>
            Task.FromResult(Set("ref-tests:view-list")));
        using var provider = CreateProvider(
            managementService,
            new ManualTimeProvider(DateTimeOffset.UtcNow),
            logger);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        var principal = new ClaimsPrincipal(new ClaimsIdentity([], "unit-test"));

        Assert.Null(await permissionService.GetCurrentPermissionsAsync(
            principal,
            TestContext.Current.CancellationToken));
        Assert.Equal(0, managementService.PermissionCalls);

        AssertDiagnostic(logger, "PERMISSION_CHECK_FAILED", "Refused");
    }

    [Fact]
    public async Task MissingIdentityPermissionSyncFailsClosedAndLogsSpecificCategory()
    {
        const string sentinelSubject = "sentinel-unregistered-management-service";
        using var logger = new DiagnosticCapture();
        using var provider = CreateProvider(
            null,
            new ManualTimeProvider(DateTimeOffset.UtcNow),
            logger);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();

        Assert.Null(await permissionService.GetCurrentPermissionsAsync(
            AuthenticatedUser(sentinelSubject),
            TestContext.Current.CancellationToken));

        var log = AssertDiagnostic(logger, "IDENTITY_UNAVAILABLE", "Unavailable");
        Assert.False(log.Rendered.Contains(sentinelSubject, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TimedOutRefreshFailsClosedAndLogsNoExceptionText(bool useTaskCanceledException)
    {
        const string sentinelExceptionText = "sentinel-timeout-exception-never-log";
        using var logger = new DiagnosticCapture();
        Exception failure = useTaskCanceledException
            ? new TaskCanceledException(sentinelExceptionText)
            : new TimeoutException(sentinelExceptionText);
        var managementService = new FakeIdentityPermissionSync((_, _) =>
            Task.FromException<IReadOnlySet<string>>(failure));
        using var provider = CreateProvider(
            managementService,
            new ManualTimeProvider(DateTimeOffset.UtcNow),
            logger);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();

        Assert.Null(await permissionService.GetCurrentPermissionsAsync(
            AuthenticatedUser("auth0|timeout-test"),
            TestContext.Current.CancellationToken));

        var log = AssertDiagnostic(logger, "DEPENDENCY_TIMEOUT", "Unavailable");
        Assert.False(log.Rendered.Contains(sentinelExceptionText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task RefreshThatCannotVerifyAccountStatusInvalidatesCachedPermissionsAndLogsSanitizedFailure()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-04T17:00:00Z"));
        const string sentinelSubject = "sentinel-account-subject-never-log";
        const string sentinelExceptionText = "sentinel-account-status-exception-never-log";
        using var logger = new DiagnosticCapture();
        var accountStatusVerified = true;
        var managementService = new FakeIdentityPermissionSync((_, _) =>
            accountStatusVerified
                ? Task.FromResult(Set("ref-tests:delete"))
                : Task.FromException<IReadOnlySet<string>>(
                    new InvalidOperationException(sentinelExceptionText)));
        using var provider = CreateProvider(managementService, clock, logger);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        var user = AuthenticatedUser(sentinelSubject);

        Assert.Contains(
            "ref-tests:delete",
            (await permissionService.GetCurrentPermissionsAsync(user, cancellationToken))!);
        clock.Advance(TimeSpan.FromMinutes(4));
        accountStatusVerified = false;

        Assert.Null(await permissionService.GetCurrentPermissionsAsync(user, cancellationToken));
        Assert.Null(await permissionService.GetCurrentPermissionsAsync(user, cancellationToken));
        Assert.Equal(2, managementService.PermissionCalls);

        var log = AssertDiagnostic(logger, "PERMISSION_CHECK_FAILED", "Refused");
        Assert.False(log.Rendered.Contains(sentinelSubject, StringComparison.Ordinal));
        Assert.False(log.Rendered.Contains(sentinelExceptionText, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ConcurrentChecksForOneUserShareOneManagementApiRefresh()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-04T17:00:00Z"));
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlySet<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var managementService = new FakeIdentityPermissionSync((_, _) =>
        {
            started.TrySetResult(true);
            return release.Task;
        });
        using var provider = CreateProvider(managementService, clock);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        var user = AuthenticatedUser("auth0|single-flight-test");

        var checks = Enumerable.Range(0, 32)
            .Select(_ => permissionService.GetCurrentPermissionsAsync(user, cancellationToken))
            .ToArray();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        Assert.Equal(1, managementService.PermissionCalls);
        release.SetResult(Set("ref-tests:view-detail"));

        var snapshots = await Task.WhenAll(checks);
        Assert.All(snapshots, snapshot => Assert.Contains("ref-tests:view-detail", snapshot!));
        Assert.Equal(1, managementService.PermissionCalls);
    }

    [Fact]
    public async Task CallerCancellationStopsWaitingWithoutCancellingSharedRefresh()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<IReadOnlySet<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshCancellationToken = CancellationToken.None;
        var managementService = new FakeIdentityPermissionSync((_, token) =>
        {
            refreshCancellationToken = token;
            started.TrySetResult(true);
            return release.Task;
        });
        using var provider = CreateProvider(managementService, new ManualTimeProvider(DateTimeOffset.UtcNow));
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        var user = AuthenticatedUser("auth0|cancellation-test");
        using var callerCancellation = new CancellationTokenSource();

        var canceledWait = permissionService.GetCurrentPermissionsAsync(user, callerCancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        var survivingWait = permissionService.GetCurrentPermissionsAsync(user, cancellationToken);

        callerCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWait);
        Assert.False(refreshCancellationToken.IsCancellationRequested);

        release.SetResult(Set("ref-tests:view-detail"));
        Assert.Contains("ref-tests:view-detail", (await survivingWait)!);
        Assert.Equal(1, managementService.PermissionCalls);
    }

    [Fact]
    public async Task PendingRefreshCapacityFailsClosedAndReleasesSlotsAfterCompletion()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-04T17:00:00Z"));
        var cachedUserId = "auth0|expired-capacity-test";
        var release = new TaskCompletionSource<IReadOnlySet<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new SemaphoreSlim(0);
        var firstCachedResponse = 0;
        using var logger = new DiagnosticCapture();
        var managementService = new FakeIdentityPermissionSync((userId, _) =>
        {
            if (userId == cachedUserId && Interlocked.Exchange(ref firstCachedResponse, 1) == 0)
                return Task.FromResult(Set("ref-tests:stale"));

            started.Release();
            return release.Task;
        });
        using var provider = CreateProvider(managementService, clock, logger);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        var cachedUser = AuthenticatedUser(cachedUserId);

        Assert.Contains(
            "ref-tests:stale",
            (await permissionService.GetCurrentPermissionsAsync(cachedUser, cancellationToken))!);
        clock.Advance(TimeSpan.FromMinutes(5));

        var pendingRefreshes = Enumerable.Range(0, PermissionSnapshotService.MaximumPendingRefreshes)
            .Select(index => permissionService.GetCurrentPermissionsAsync(
                AuthenticatedUser($"auth0|pending-{index}"),
                cancellationToken))
            .ToArray();
        for (var index = 0; index < PermissionSnapshotService.MaximumConcurrentRefreshes; index++)
            await started.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        var rejectedRefresh = permissionService.GetCurrentPermissionsAsync(cachedUser, cancellationToken);
        release.SetResult(Set("ref-tests:current"));
        await Task.WhenAll(pendingRefreshes);

        Assert.Null(await rejectedRefresh);
        AssertDiagnostic(logger, "DEPENDENCY_UNAVAILABLE", "Unavailable");
        var recovered = await permissionService.GetCurrentPermissionsAsync(cachedUser, cancellationToken);
        Assert.Contains("ref-tests:current", recovered!);
        Assert.DoesNotContain("ref-tests:stale", recovered!);
        Assert.Equal(PermissionSnapshotService.MaximumPendingRefreshes + 2, managementService.PermissionCalls);
    }

    [Fact]
    public async Task RefreshesAcrossUsersAreLimitedPerApiProcess()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-04T17:00:00Z"));
        var started = new SemaphoreSlim(0);
        var release = new TaskCompletionSource<IReadOnlySet<string>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var activeRefreshes = 0;
        var maximumActiveRefreshes = 0;
        var managementService = new FakeIdentityPermissionSync(async (_, _) =>
        {
            var active = Interlocked.Increment(ref activeRefreshes);
            while (true)
            {
                var previousMaximum = Volatile.Read(ref maximumActiveRefreshes);
                if (active <= previousMaximum ||
                    Interlocked.CompareExchange(ref maximumActiveRefreshes, active, previousMaximum) ==
                    previousMaximum)
                {
                    break;
                }
            }

            started.Release();
            try
            {
                return await release.Task;
            }
            finally
            {
                Interlocked.Decrement(ref activeRefreshes);
            }
        });
        using var provider = CreateProvider(managementService, clock);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();

        var checks = Enumerable.Range(0, 12)
            .Select(index => permissionService.GetCurrentPermissionsAsync(
                AuthenticatedUser($"auth0|user-{index}"),
                cancellationToken))
            .ToArray();
        for (var index = 0; index < PermissionSnapshotService.MaximumConcurrentRefreshes; index++)
            await started.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        Assert.Equal(PermissionSnapshotService.MaximumConcurrentRefreshes, maximumActiveRefreshes);
        release.SetResult(Set("ref-tests:view-list"));
        await Task.WhenAll(checks);

        Assert.Equal(12, managementService.PermissionCalls);
        Assert.InRange(maximumActiveRefreshes, 1, PermissionSnapshotService.MaximumConcurrentRefreshes);
    }

    [Fact]
    public async Task CacheEvictsSnapshotsAtItsEntryLimit()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var clock = new ManualTimeProvider(DateTimeOffset.Parse("2026-10-04T17:00:00Z"));
        var managementService = new FakeIdentityPermissionSync((_, _) =>
            Task.FromResult(Set("ref-tests:view-list")));
        using var provider = CreateProvider(managementService, clock);
        var permissionService = provider.GetRequiredService<IPermissionSnapshotService>();
        var users = Enumerable.Range(0, PermissionSnapshotService.MaximumCachedSnapshots + 1)
            .Select(index => AuthenticatedUser($"auth0|cache-capacity-{index}"))
            .ToArray();

        foreach (var user in users)
            Assert.Contains(
                "ref-tests:view-list",
                (await permissionService.GetCurrentPermissionsAsync(user, cancellationToken))!);

        var callsBeforeEvictionCheck = managementService.PermissionCalls;
        foreach (var user in users)
        {
            await permissionService.GetCurrentPermissionsAsync(user, cancellationToken);
            if (managementService.PermissionCalls > callsBeforeEvictionCheck)
                break;
        }

        Assert.Equal(callsBeforeEvictionCheck + 1, managementService.PermissionCalls);
    }

    private static ServiceProvider CreateProvider(
        FakeIdentityPermissionSync? managementService,
        TimeProvider timeProvider,
        DiagnosticCapture? logger = null,
        int? permissionCacheSeconds = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (logger is not null)
            services.AddSingleton<ILoggerProvider>(logger);
        services.AddSingleton<TimeProvider>(timeProvider);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(permissionCacheSeconds is null
                ? []
                : [new KeyValuePair<string, string?>(
                    "Identity:PermissionCacheSeconds",
                    permissionCacheSeconds.Value.ToString(System.Globalization.CultureInfo.InvariantCulture))])
            .Build());
        if (managementService is not null)
            services.AddSingleton<IIdentityPermissionSync>(managementService);
        services.AddSingleton<IPermissionSnapshotService, PermissionSnapshotService>();
        return services.BuildServiceProvider();
    }

    private static ClaimsPrincipal AuthenticatedUser(string subject, params Claim[] additionalClaims) =>
        new(new ClaimsIdentity([new Claim("sub", subject), .. additionalClaims], "unit-test"));

    private static ClaimsPrincipal IssuedUser(string subject, string issuer) =>
        new(new ClaimsIdentity([new Claim("sub", subject, ClaimValueTypes.String, issuer)], "unit-test"));

    private static IReadOnlySet<string> Set(params string[] permissions) =>
        new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase);

    private sealed class ManualTimeProvider(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan amount) => _now += amount;
    }

    private sealed class FakeIdentityPermissionSync(
        Func<string, CancellationToken, Task<IReadOnlySet<string>>> getPermissions)
        : IIdentityPermissionSync
    {
        private int _permissionCalls;

        public int PermissionCalls => Volatile.Read(ref _permissionCalls);

        public bool IsConfigured => true;

        public Task<IReadOnlySet<string>> GetUserPermissionsAsync(
            string userId,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _permissionCalls);
            return getPermissions(userId, cancellationToken);
        }

        public Task SyncPermissionsAsync(
            IReadOnlyList<string> permissions,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private static DiagnosticCapture.Entry AssertDiagnostic(DiagnosticCapture logger, string code, string outcome)
    {
        Assert.False(logger.Leaked);
        var entry = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Null(entry.Exception);
        Assert.True(Equals("Permission", entry.Fields["Operation"]));
        Assert.True(Equals(code, entry.Fields["Code"]));
        Assert.True(Equals(outcome, entry.Fields["Outcome"]));
        Assert.True(Guid.TryParseExact(entry.Fields["Reference"] as string, "N", out _));
        Assert.False(entry.Rendered.Contains("Exception", StringComparison.Ordinal));
        return entry;
    }
}
