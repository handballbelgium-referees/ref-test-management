using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public class LivePermissionTests
{
    [Theory]
    [InlineData(Permissions.Privacy.ReviewMailbox, true)]
    [InlineData("PRIVACY:REVIEW-MAILBOX", false)]
    [InlineData(Permissions.Superadmin, false)]
    [InlineData("privacy:*", false)]
    [InlineData(Permissions.Settings.All, false)]
    public async Task LiveReviewChecksTheExactGrantReturnedByTheProvider(string grant, bool allowed)
    {
        var verifier = CreateVerifier(new FakeSync(granted: [grant]), "2");
        Assert.Equal(allowed, await verifier.HasPermissionAsync(UserWithSub("reviewer"),
            Permissions.Privacy.ReviewMailbox, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(Permissions.Settings.View, Permissions.Settings.Edit)]
    [InlineData(Permissions.Settings.Edit, Permissions.Settings.View)]
    public async Task CachedSuperadminStillNeedsEachCurrentSettingsGrant(string required, string other)
    {
        var provider = new FakeSync(granted: [other]);
        var verifier = CreateVerifier(provider, "2");
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "synthetic-editor"),
             new Claim(TaskPermissionHandler.PermissionClaimType, Permissions.Superadmin)], "test"));
        var context = new AuthorizationHandlerContext([new LivePermissionRequirement(required)], user, null);
        await new LivePermissionHandler(verifier).HandleAsync(context);
        Assert.False(context.HasSucceeded);
        Assert.Equal(1, provider.CallCount);
        Assert.True(await verifier.HasPermissionAsync(user, other, Cancellation));
        Assert.Equal(2, provider.CallCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reschedule_review_and_confirmation_require_every_live_grant(bool session)
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        host.Fixture.Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero);
        var id = await SeedScheduleTargetAsync(host, session);
        var operation = session ? "rescheduleExamSession" : "rescheduleRefTest";
        string[] required = session
            ? [Permissions.RefTests.RescheduleExamSession, Permissions.RefTests.ViewExamSession, Permissions.RefTests.ViewList]
            : [Permissions.RefTests.Reschedule, Permissions.RefTests.ViewDetail];
        var inputType = char.ToUpperInvariant(operation[0]) + operation[1..] + "Input";
        var query = $$"""
            mutation($input: {{inputType}}!) {
              edit: {{operation}}(input: $input) {
                scheduleChangePayload {
                  errorCode previewFingerprint applied refreshFailed isOverride affectedCount deliveredCount excludedCount
                  previous { opensAtUtc }
                  proposed { opensAtUtc startBeforeUtc timeZoneId }
                }
              }
            }
            """;

        Task<JsonDocument> SubmitAsync(string? previewFingerprint, params string[] permissions)
        {
            var schedule = new
            {
                mode = "DISABLED", timeZoneId = "Europe/Brussels",
                opensAt = "2031-02-11T09:00:00+01:00", startBefore = "2031-02-18T09:00:00+01:00"
            };
            var input = new { id, expectedVersion = 1L, schedule, previewFingerprint };
            return ExecuteGraphQlWithVariablesAsync(host.Client, query, new { input }, Cancellation, permissions);
        }

        static JsonElement Change(JsonDocument response)
        {
            Assert.Empty(GraphQlErrors(response));
            return response.RootElement.GetProperty("data").GetProperty("edit").GetProperty("scheduleChangePayload");
        }

        async Task DeniedAsync(string? fingerprint, params string[] permissions)
        {
            using var response = await SubmitAsync(fingerprint, permissions);
            Assert.Contains(GraphQlErrors(response), error =>
                error.GetProperty("extensions").GetProperty("code").GetString() is "AUTH_NOT_AUTHORIZED" or "AUTH_NOT_AUTHENTICATED");
            Assert.False(response.RootElement.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null
                && data.GetProperty("edit").ValueKind != JsonValueKind.Null);
        }

        await DeniedAsync(null);
        await DeniedAsync(null, Permissions.RefTests.Create, Permissions.RefTests.Approve,
            Permissions.RefTests.UpdateConfiguration, Permissions.RefTests.ViewList);
        foreach (var missing in required)
            await DeniedAsync(null, required.Where(permission => permission != missing).ToArray());

        using var preview = await SubmitAsync(null, required);
        var review = Change(preview);
        Assert.Equal(JsonValueKind.Null, review.GetProperty("errorCode").ValueKind);
        Assert.False(review.GetProperty("applied").GetBoolean());
        Assert.Equal(1, review.GetProperty("affectedCount").GetInt32());
        Assert.Equal(0, review.GetProperty("deliveredCount").GetInt32());
        Assert.Equal(host.Fixture.Now, review.GetProperty("previous").GetProperty("opensAtUtc").GetDateTimeOffset());
        var proposed = review.GetProperty("proposed");
        Assert.Equal(host.Fixture.Now.AddDays(10), proposed.GetProperty("opensAtUtc").GetDateTimeOffset());
        Assert.Equal(host.Fixture.Now.AddDays(17), proposed.GetProperty("startBeforeUtc").GetDateTimeOffset());
        Assert.Equal("Europe/Brussels", proposed.GetProperty("timeZoneId").GetString());
        var fingerprint = review.GetProperty("previewFingerprint").GetString();
        Assert.False(string.IsNullOrEmpty(fingerprint));

        // The user still holds cached claims. A revoked grant must block the write even after a valid review.
        foreach (var revoked in required)
        {
            host.Revoked.Add(revoked);
            await DeniedAsync(fingerprint, required);
            await DeniedAsync(fingerprint, Permissions.RefTests.All);
            host.Revoked.Clear();
        }
        await using var db = host.Fixture.CreateDbContext();
        Assert.Equal(1L, (await db.RefTests.AsNoTracking().SingleAsync(Cancellation)).Version);
        using var confirmed = await SubmitAsync(fingerprint, session ? Permissions.Superadmin : Permissions.RefTests.All);
        var applied = Change(confirmed);
        Assert.True(applied.GetProperty("applied").GetBoolean());
        Assert.False(applied.GetProperty("refreshFailed").GetBoolean());
        Assert.Equal(host.Fixture.Now.AddDays(10).UtcDateTime,
            (await db.RefTests.AsNoTracking().SingleAsync(Cancellation)).ScheduledAt);

        using var repeated = await SubmitAsync(fingerprint, required);
        Assert.Equal("REFTEST_SCHEDULE_CONFLICT", Change(repeated).GetProperty("errorCode").GetString());
    }

    private static async Task<string> SeedScheduleTargetAsync(ExamSessionMutationHost host, bool session)
    {
        if (session)
        {
            using var result = await host.SubmitAsync("createExamSession", ExamSessionMutationHost.CreateInput(),
                Permissions.RefTests.All);
            Assert.Empty(GraphQlErrors(result));
            return result.RootElement.GetProperty("data").GetProperty("createExamSession")
                .GetProperty("examSessionReceipt").GetProperty("sessionId").GetString()!;
        }

        await using var db = host.Fixture.CreateDbContext();
        var title = RefTestTitle.Create("Standalone");
        db.AddRange(title, RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], false, false, now: host.Fixture.Now.UtcDateTime));
        await db.SaveChangesAsync(Cancellation);
        using var list = await ExecuteGraphQlAsync(host.Client, "query { refTests { nodes { id } } }",
            Cancellation, Permissions.RefTests.ViewList);
        Assert.Empty(GraphQlErrors(list));
        return list.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes")[0]
            .GetProperty("id").GetString()!;
    }

    [Theory]
    [InlineData("ref-tests:create", "ref-tests:create", true)]
    [InlineData("REF-TESTS:CREATE", "ref-tests:create", true)]
    [InlineData("ref-tests:*", "ref-tests:create", true)]
    [InlineData("superadmin", "ref-tests:create", true)]
    [InlineData("ref-tests:view", "ref-tests:create", false)]
    [InlineData("question:*", "ref-tests:create", false)]
    [InlineData("ref-tests", "ref-tests:create", false)]
    public void MatcherResolvesExactWildcardAndSuperadmin(string granted, string required, bool expected)
    {
        Assert.Equal(expected, PermissionMatcher.IsSatisfied([granted], required));
    }

    [Fact]
    public void MatcherDeniesWhenNothingGranted()
    {
        Assert.False(PermissionMatcher.IsSatisfied([], "ref-tests:create"));
    }

    [Fact]
    public async Task VerifierAllowsWhenProviderGrantsPermission()
    {
        var verifier = CreateVerifier(new FakeSync(granted: ["ref-tests:create"]), "2");

        Assert.True(await Check(verifier, UserWithSub("user-1")));
    }

    [Fact]
    public async Task VerifierDeniesWhenProviderDoesNotGrantPermission()
    {
        var verifier = CreateVerifier(new FakeSync(granted: ["ref-tests:view"]), "2");

        Assert.False(await Check(verifier, UserWithSub("user-1")));
    }

    [Fact]
    public async Task VerifierUsesNameIdentifierWhenSubIsMissing()
    {
        var sync = new FakeSync(granted: ["ref-tests:create"]);
        var verifier = CreateVerifier(sync, "2");
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.NameIdentifier, "user-2")], "test"));

        Assert.True(await Check(verifier, user));
        Assert.Equal("user-2", sync.LastUserId);
    }

    [Fact]
    public async Task VerifierDeniesUserWithoutSubject()
    {
        var sync = new FakeSync(granted: ["ref-tests:create"]);
        var verifier = CreateVerifier(sync, "2");

        Assert.False(await Check(verifier, new ClaimsPrincipal(new ClaimsIdentity())));
        Assert.Equal(0, sync.CallCount);
    }

    [Fact]
    public async Task VerifierDeniesWhenProviderIsNotRegistered()
    {
        var verifier = CreateVerifier(null, "2");

        Assert.False(await Check(verifier, UserWithSub("user-1")));
    }

    [Fact]
    public async Task VerifierDeniesWhenProviderThrows()
    {
        var verifier = CreateVerifier(new FakeSync(throwOnRead: true), "2");

        Assert.False(await Check(verifier, UserWithSub("user-1")));
    }

    [Fact]
    public async Task VerifierDeniesWhenProviderExceedsTimeout()
    {
        var verifier = CreateVerifier(new FakeSync(hang: true), "1");

        Assert.False(await Check(verifier, UserWithSub("user-1")));
    }

    [Fact]
    public async Task VerifierRethrowsCallerCancellation()
    {
        var verifier = CreateVerifier(new FakeSync(hang: true), "30");
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => verifier.HasPermissionAsync(UserWithSub("user-1"), "ref-tests:create", cts.Token));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    public void VerifierRejectsNonPositiveTimeout(string seconds)
    {
        Assert.Throws<InvalidOperationException>(() => CreateVerifier(new FakeSync(), seconds));
    }

    [Fact]
    public async Task HandlerSkipsProviderWhenCacheDeniesPermission()
    {
        var verifier = new FakeVerifier(allow: true);
        var context = HandlerContext(cached: ["ref-tests:view"]);

        await new LivePermissionHandler(verifier).HandleAsync(context);

        Assert.False(context.HasSucceeded);
        Assert.Equal(0, verifier.CallCount);
    }

    [Fact]
    public async Task HandlerSucceedsWhenCacheAndProviderGrantPermission()
    {
        var verifier = new FakeVerifier(allow: true);
        var context = HandlerContext(cached: ["ref-tests:create"]);

        await new LivePermissionHandler(verifier).HandleAsync(context);

        Assert.True(context.HasSucceeded);
        Assert.Equal(1, verifier.CallCount);
    }

    [Fact]
    public async Task HandlerFailsWhenProviderRevokesPermissionStillCachedAsGranted()
    {
        var verifier = new FakeVerifier(allow: false);
        var context = HandlerContext(cached: ["ref-tests:create"]);

        await new LivePermissionHandler(verifier).HandleAsync(context);

        Assert.False(context.HasSucceeded);
        Assert.Equal(1, verifier.CallCount);
    }

    private static Task<bool> Check(ILivePermissionVerifier verifier, ClaimsPrincipal user) =>
        verifier.HasPermissionAsync(user, "ref-tests:create", TestContext.Current.CancellationToken);

    private static AuthorizationHandlerContext HandlerContext(string[] cached)
    {
        var claims = cached.Select(p => new Claim(
            TaskPermissionHandler.PermissionClaimType, p));
        var user = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "user-1"), .. claims], "test"));
        return new AuthorizationHandlerContext(
            [new LivePermissionRequirement("ref-tests:create")], user, null);
    }

    private static ClaimsPrincipal UserWithSub(string sub) =>
        new(new ClaimsIdentity([new Claim("sub", sub)], "test"));

    private static LivePermissionVerifier CreateVerifier(IIdentityPermissionSync? sync, string timeoutSeconds)
    {
        var services = new ServiceCollection();
        if (sync is not null)
            services.AddSingleton(sync);

        var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [LivePermissionVerifier.LivePermissionTimeoutSecondsKey] = timeoutSeconds
            })
            .Build();

        return new LivePermissionVerifier(
            provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<LivePermissionVerifier>.Instance,
            configuration);
    }

    private sealed class FakeVerifier(bool allow) : ILivePermissionVerifier
    {
        public int CallCount { get; private set; }

        public Task<bool> HasPermissionAsync(
            ClaimsPrincipal user,
            string requiredPermission,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            return Task.FromResult(allow);
        }
    }

    private sealed class FakeSync(
        IEnumerable<string>? granted = null,
        bool throwOnRead = false,
        bool hang = false) : IIdentityPermissionSync
    {
        public bool IsConfigured => true;
        public int CallCount { get; private set; }
        public string? LastUserId { get; private set; }

        public Task SyncPermissionsAsync(IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public async Task<IReadOnlySet<string>> GetUserPermissionsAsync(
            string userId,
            CancellationToken cancellationToken = default)
        {
            CallCount++;
            LastUserId = userId;

            if (throwOnRead)
                throw new InvalidOperationException("provider down");

            if (hang)
                await Task.Delay(Timeout.Infinite, cancellationToken);

            return new HashSet<string>(granted ?? [], StringComparer.OrdinalIgnoreCase);
        }
    }
}
