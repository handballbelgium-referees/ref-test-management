using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Approval;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Creation;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Reset;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestAtomicMutationTests
{
    private static readonly JsonSerializerOptions JobJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static RefTestInvitationTokenProtection TokenProtection() =>
        new(new EphemeralDataProtectionProvider());

    private static HttpContextAccessor HttpContextAccessor(bool canApprove = false)
    {
        var claims = new List<Claim>
        {
            new("name", "Test Creator"),
            new("email", "creator@example.org")
        };
        if (canApprove)
            claims.Add(new Claim("permissions", Permissions.RefTests.Approve));

        return new HttpContextAccessor
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"))
            }
        };
    }

    private static AuditSaveChangesInterceptor AuditInterceptor(IHttpContextAccessor accessor) =>
        new(accessor, new AuditLogOptions());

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

    private static CreateRefTestsInput CreateInput(Guid titleId, List<User> users) =>
        new(
            new Title(titleId, null),
            users,
            NumberOfQuestions: 2,
            RandomQuestionsForEachUser: false,
            MaxTimeInMinutes: 30,
            SendAutomatedInvitations: true,
            SendAutomatedResults: true);

    [Fact]
    public async Task DisabledConfigurationAndExtensionRequestsFailBeforeResolvingATitleOrLoadingAnAttempt()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext(AuditInterceptor(HttpContextAccessor()));
        var jobs = new JobEnqueueService(context, TokenProtection(), NullLogger<JobEnqueueService>.Instance);
        var id = Guid.NewGuid();
        var input = new UpdateRefTestConfigurationInput(id, new Title(null, "New"), 2, 30, ["1", "2"], true);
        foreach (var feature in new[] { SettingId.FeatureChangeConfiguration, SettingId.FeatureChooseQuestions,
                     SettingId.FeatureRedrawQuestions, SettingId.FeatureGrantExtraTime })
        {
            var access = FeatureCreationTests.Access(SettingsBaseline.Default.Values with
                { Features = FeatureSelection.Defaults.With(feature, false) });
            var error = await Assert.ThrowsAsync<HotChocolate.GraphQLException>(() =>
                feature == SettingId.FeatureGrantExtraTime
                    ? RefTestUpdateMutations.ExtendRefTestTimeAsync(new(id, 5), context, SubscriptionService(),
                        jobs, ct, features: access)
                    : RefTestUpdateMutations.UpdateRefTestConfigurationAsync(input, context, QuestionService(),
                        jobs, ct, access));
            Assert.Equal(FeatureAccess.Disabled, Assert.Single(error.Errors).Code);
            Assert.False(context.ChangeTracker.HasChanges());
        }
        Assert.False(await context.RefTestTitles.AnyAsync(ct));
        Assert.False(await context.Jobs.AnyAsync(ct));
        Assert.False(await context.AuditEvents.AnyAsync(ct));
    }

    [Fact]
    public async Task LegacyFixedBatchRefusesAnIncompleteBankResponseAndCanBeCorrectedBeforeAnyWrite()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await ExamSessionMutationHost.StartAsync();
        const string query = """
            mutation Create($input: CreateRefTestsInput!) {
              createRefTests(input: $input) { createRefTestsResult { successfullyCreated } }
            }
            """;
        var input = new
        {
            title = new { name = "Fixed" },
            users = new[] { new { firstName = "Test", lastName = "Fixture", email = "test@example.invalid" } },
            numberOfQuestions = 2, maxTimeInMinutes = 30, randomQuestionsForEachUser = false,
            specificQuestionNumbers = new[] { "01:1", "unavailable-number" }, sendAutomatedInvitations = true
        };
        async Task RefusedAsync(string expected)
        {
            using var rejected = await ExecuteGraphQlWithVariablesAsync(host.Client, query, new { input }, ct,
                Permissions.RefTests.Create);
            var error = Assert.Single(GraphQlErrors(rejected));
            Assert.Equal(expected, error.GetProperty("extensions").GetProperty("code").GetString());
            Assert.DoesNotContain("unavailable-number", error.GetRawText());
            Assert.DoesNotContain("Injected", error.GetRawText());
            Assert.Equal(0, host.Published);
            await host.Fixture.AssertEmptyAsync();
        }

        host.FixedIds = ["first"];
        await RefusedAsync("REFTEST_QUESTIONS_MISSING");
        host.FailDraw = true;
        await RefusedAsync("REFTEST_QUESTIONS_UNAVAILABLE");
        host.FailDraw = false;
        host.FixedIds = null;
        using var accepted = await ExecuteGraphQlWithVariablesAsync(host.Client, query, new
        {
            input = input with { specificQuestionNumbers = new[] { "01:1", "02:1" } }
        }, ct, Permissions.RefTests.Create);
        Assert.Empty(GraphQlErrors(accepted));
        Assert.Equal(3, host.Draws);
        Assert.Equal(1, host.Published);
        await using var observer = host.Fixture.CreateDbContext();
        var test = await observer.RefTests.SingleAsync(ct);
        Assert.Equal(RefTestStatus.PendingApproval, test.Status);
        Assert.Equal(["fixed-01:1", "fixed-02:1"], test.QuestionIds);
        Assert.Equal(JobType.ApprovalNotificationEmail, (await observer.Jobs.SingleAsync(ct)).JobType);
    }

    [Fact]
    public async Task DisabledStandaloneBatchHasNoSideEffectsAndAllowsASinglePendingTestWithoutNotices()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await ExamSessionMutationHost.StartAsync();
        host.Values = host.Values with
        {
            Features = host.Values.Features.With(SettingId.FeatureCreateBatch, false)
                .With(SettingId.FeatureNotifyApprovers, false)
        };
        const string query = """
            mutation Create($input: CreateRefTestsInput!) {
              createRefTests(input: $input) { createRefTestsResult { successfullyCreated } }
            }
            """;
        var users = new[]
        {
            new { firstName = "Test", lastName = "One", email = "one@example.invalid" },
            new { firstName = "Test", lastName = "Two", email = "two@example.invalid" }
        };
        var input = new
        {
            title = new { name = "Batch" }, users, numberOfQuestions = 2,
            maxTimeInMinutes = 30, randomQuestionsForEachUser = false, sendAutomatedInvitations = true
        };

        using var rejected = await ExecuteGraphQlWithVariablesAsync(host.Client, query, new { input }, ct,
            Permissions.RefTests.Create);
        Assert.Equal("FEATURE_DISABLED", Assert.Single(GraphQlErrors(rejected))
            .GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal(0, host.Draws);
        Assert.Equal(0, host.Published);
        await host.Fixture.AssertEmptyAsync();

        using var accepted = await ExecuteGraphQlWithVariablesAsync(host.Client, query,
            new { input = input with { users = users[..1] } }, ct, Permissions.RefTests.Create);
        Assert.Empty(GraphQlErrors(accepted));
        await using var observer = host.Fixture.CreateDbContext();
        Assert.Equal(RefTestStatus.PendingApproval, (await observer.RefTests.SingleAsync(ct)).Status);
        Assert.False(await observer.Jobs.AnyAsync(ct));
    }

    [Fact]
    public async Task RevokedApprovalCannotBypassTheStandaloneApprovalQueue()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        host.Revoked.Add(Permissions.RefTests.Approve);
        const string query = """
            mutation Create($input: CreateRefTestsInput!) {
              createRefTests(input: $input) { createRefTestsResult { successfullyCreated } }
            }
            """;
        var input = new
        {
            title = new { name = "Test" }, users = new[] { new { firstName = "Test", lastName = "Fixture", email = "test@example.invalid" } },
            numberOfQuestions = 2, maxTimeInMinutes = 30, randomQuestionsForEachUser = false,
            sendAutomatedInvitations = true
        };
        var ct = TestContext.Current.CancellationToken;
        using var response = await ExecuteGraphQlWithVariablesAsync(host.Client, query, new { input }, ct,
            Permissions.RefTests.Create, Permissions.RefTests.Approve);
        Assert.Empty(GraphQlErrors(response));
        await using var read = host.Fixture.CreateDbContext();
        Assert.Equal(RefTestStatus.PendingApproval, (await read.RefTests.SingleAsync(ct)).Status);
        Assert.Equal(JobType.ApprovalNotificationEmail, (await read.Jobs.SingleAsync(ct)).JobType);
    }

    [Fact]
    public async Task StandaloneCreationAndRevivalCheckDatesAndLivePermissionThroughGraphQl()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var host = await ExamSessionMutationHost.StartAsync();
        host.Fixture.Now = new DateTimeOffset(2032, 1, 1, 8, 0, 0, TimeSpan.Zero);
        const string create = """
            mutation Create($input: CreateRefTestsInput!) {
              createRefTests(input: $input) { createRefTestsResult { successfullyCreated createdRefTests { id } } }
            }
            """;
        var input = new
        {
            title = new { name = "Test" }, users = new[] { new { firstName = "Test", lastName = "Fixture", email = "test@example.invalid" } },
            numberOfQuestions = 2, maxTimeInMinutes = 30, randomQuestionsForEachUser = false,
            schedule = new { mode = "DISABLED", timeZoneId = "UTC", opensAt = "2032-01-03T08:00:00Z", validity = "P2D" }
        };
        var conflicting = input with { schedule = input.schedule with { mode = "AT_OPENING" } };
        using var rejected = await ExecuteGraphQlWithVariablesAsync(host.Client, create, new { input = conflicting },
            ct, Permissions.RefTests.All);
        Assert.Equal("REFTEST_SCHEDULE_INVALID", Assert.Single(GraphQlErrors(rejected))
            .GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal(0, host.Draws);
        await host.Fixture.AssertEmptyAsync();

        using var created = await ExecuteGraphQlWithVariablesAsync(host.Client, create, new { input }, ct, Permissions.RefTests.All);
        Assert.Empty(GraphQlErrors(created));
        var id = created.RootElement.GetProperty("data").GetProperty("createRefTests").GetProperty("createRefTestsResult")
            .GetProperty("createdRefTests")[0].GetProperty("id").GetString();
        long version;
        await using (var seed = host.Fixture.CreateDbContext())
        {
            var attempt = await seed.RefTests.SingleAsync(ct);
            Assert.Equal(host.Fixture.Now.AddDays(4).UtcDateTime, attempt.StartBeforeUtc);
            Assert.False(await seed.Jobs.AnyAsync(ct));
            host.Fixture.Now = attempt.StartBeforeUtc!.Value;
            attempt.Expire(host.Fixture.Now.UtcDateTime);
            await seed.SaveChangesAsync(ct);
            version = attempt.Version;
        }

        const string revive = """
            mutation Revive($input: ReviveRefTestsInput!) {
              reviveRefTests(input: $input) { reviveRefTestsResult { successfullyRevived errors { errorCode } } }
            }
            """;
        async Task<string?> ReviveAsync(long expectedVersion)
        {
            var variables = new
            {
                input = new
                {
                    ids = new[] { id }, expectedVersion,
                    replacementSchedule = new { mode = "DISABLED", timeZoneId = "UTC", validity = "PT2H" }
                }
            };
            using var response = await ExecuteGraphQlWithVariablesAsync(host.Client, revive, variables,
                ct, Permissions.RefTests.All);
            Assert.Empty(GraphQlErrors(response));
            var result = response.RootElement.GetProperty("data").GetProperty("reviveRefTests").GetProperty("reviveRefTestsResult");
            return result.GetProperty("successfullyRevived").GetInt32() == 1
                ? null : result.GetProperty("errors")[0].GetProperty("errorCode").GetString();
        }

        host.Revoked.Add(Permissions.RefTests.Reschedule);
        Assert.Equal("REFTEST_FORBIDDEN", await ReviveAsync(version));
        host.Revoked.Clear();
        Assert.Equal("REFTEST_SCHEDULE_STALE", await ReviveAsync(version + 1));
        Assert.Null(await ReviveAsync(version));
        await using var read = host.Fixture.CreateDbContext();
        var revived = await read.RefTests.SingleAsync(ct);
        Assert.Equal(RefTestStatus.Pending, revived.Status);
        Assert.Equal(host.Fixture.Now.AddHours(2).UtcDateTime, revived.StartBeforeUtc);
        Assert.False(await read.Jobs.AnyAsync(ct));
        Assert.Single(await read.AuditEvents.Where(e => e.Type == "RefTestScheduleChanged").ToListAsync(ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReplacementWindowLinkJobsAndAuditCommitTogether(bool failAfterStaging)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        using var clock = new ExamSessionFixture { Now = new DateTimeOffset(2030, 1, 8, 12, 0, 0, TimeSpan.Zero) };
        var now = clock.Now.UtcDateTime;
        var titleId = await SeedTitleAsync(database, ct);
        var original = new RefTestSchedule(InvitationMode.Disabled, null, now.AddDays(-7), now, "UTC");
        var attempt = RefTest.Create(titleId, "Test", "Fixture", "test@example.invalid", 1, 30, ["q"],
            false, false, now: original.OpensAtUtc, schedule: original);
        attempt.SendInvitation(original.OpensAtUtc);
        attempt.Expire(now);
        var oldJob = Job.Create(JobType.RefTestExpiration, "{}", refTestId: attempt.Id, now: now);
        await using (var seed = database.CreateContext())
        {
            seed.AddRange(attempt, oldJob);
            await seed.SaveChangesAsync(ct);
        }

        var accessor = HttpContextAccessor();
        await using var context = database.CreateContext(AuditInterceptor(accessor));
        var jobs = new JobEnqueueService(context, TokenProtection(), NullLogger<JobEnqueueService>.Instance, clock);
        var service = FailAfterStaging(jobs, nameof(IJobEnqueueService.EnqueueInvitationEmailAsync), _ => failAfterStaging);
        var replacement = new RefTestScheduleInput(InvitationMode.AtOpening, "UTC", now.AddHours(1),
            StartBefore: now.AddHours(4));
        var outcome = await RefTestResetMutations.ReviveRefTestsAsync([attempt.Id], context, service,
            SubscriptionService(), accessor, NullLoggerFactory.Instance, ct, clock,
            authorization: new RescheduleAuthorization(), replacementSchedule: replacement, expectedVersion: attempt.Version,
            features: FeatureCreationTests.Access());

        await using var read = database.CreateContext();
        var saved = await read.RefTests.SingleAsync(ct);
        var queued = await read.Jobs.ToListAsync(ct);
        if (failAfterStaging)
        {
            Assert.Equal(1, outcome.Failed);
            Assert.Equal(RefTestStatus.Expired, saved.Status);
            Assert.Equal(original, saved.Schedule);
            Assert.Equal(attempt.Token, saved.Token);
            Assert.Equal(JobStatus.Pending, Assert.Single(queued).Status);
            Assert.Empty(await read.AuditEvents.ToListAsync(ct));
            return;
        }

        Assert.Equal(1, outcome.SuccessfullyRevived);
        Assert.Equal(RefTestStatus.Pending, saved.Status);
        Assert.NotEqual(attempt.Token, saved.Token);
        Assert.Equal(JobStatus.Cancelled, queued.Single(j => j.Id == oldJob.Id).Status);
        Assert.Equal(now.AddHours(1), queued.Single(j => j.JobType == JobType.InvitationEmail).ExecuteAfter);
        var audit = await read.AuditEvents.SingleAsync(e => e.Type == "RefTestScheduleChanged", ct);
        Assert.Equal("Test Creator", audit.ActorName);
        Assert.Equal(attempt.Id.ToString(), audit.StreamId);
        Assert.DoesNotContain(attempt.Email, audit.Data!);
        Assert.DoesNotContain(saved.Token, audit.Data!);
        using var data = JsonDocument.Parse(audit.Data!);
        Assert.Equal(now, data.RootElement.GetProperty("old").GetProperty("startBeforeUtc").GetDateTime());
        Assert.Equal(now.AddHours(4), data.RootElement.GetProperty("new").GetProperty("startBeforeUtc").GetDateTime());
        Assert.Equal(saved.ScheduleRevision, data.RootElement.GetProperty("revision").GetInt64());
    }

    private sealed class ApprovalVerifier : ILivePermissionVerifier
    {
        public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
            CancellationToken cancellationToken = default) => Task.FromResult(requiredPermission == Permissions.RefTests.Approve);
    }

    private sealed class RescheduleAuthorization : IAuthorizationService
    {
        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource, string policyName)
        {
            Assert.Equal(TaskAuthorizationPolicyProvider.Live(Permissions.RefTests.Reschedule), policyName);
            return Task.FromResult(AuthorizationResult.Success());
        }

        public Task<AuthorizationResult> AuthorizeAsync(ClaimsPrincipal user, object? resource,
            IEnumerable<IAuthorizationRequirement> requirements) => throw new NotSupportedException();
    }

    [Fact]
    public async Task CreateRefTestsAsync_DropsOnlyItemsWhoseInvitationCouldNotBeEnqueued()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database, cancellationToken);
        var accessor = HttpContextAccessor(canApprove: true);
        using var services = new ServiceCollection().AddSingleton(FeatureCreationTests.Access()).BuildServiceProvider();
        accessor.HttpContext!.RequestServices = services;
        var tokenProtection = TokenProtection();

        await using var context = database.CreateContext(AuditInterceptor(accessor));
        var innerJobService = new JobEnqueueService(
            context, tokenProtection, NullLogger<JobEnqueueService>.Instance);
        var jobService = FailAfterStaging(
            innerJobService,
            nameof(IJobEnqueueService.EnqueueInvitationEmailAsync),
            args => args[0] is RefTest { FirstName: "Grace" });

        var result = await RefTestCreationMutations.CreateRefTestsAsync(
            CreateInput(titleId,
            [
                new User("Grace", "Hopper", "grace@example.org"),
                new User("Ada", "Lovelace", "ada@example.org")
            ]),
            context,
            QuestionService(),
            jobService,
            SubscriptionService(),
            accessor,
            NullLoggerFactory.Instance,
            cancellationToken,
            verifier: new ApprovalVerifier());

        Assert.Equal(2, result.TotalRequested);
        Assert.Equal(1, result.SuccessfullyCreated);
        Assert.Equal(1, result.Failed);
        Assert.Equal("Grace", Assert.Single(result.Errors).User.FirstName);
        Assert.Equal("Ada", Assert.Single(result.CreatedRefTests).FirstName);

        await using var observer = database.CreateContext();
        var storedRefTest = await observer.RefTests.SingleAsync(cancellationToken);
        Assert.Equal("Ada", storedRefTest.FirstName);

        var invitationJob = await observer.Jobs.SingleAsync(cancellationToken);
        using var payload = JsonDocument.Parse(invitationJob.Payload);
        Assert.Equal(
            storedRefTest.Id,
            payload.RootElement.GetProperty("refTestId").GetGuid());
        Assert.Equal(storedRefTest.Token, payload.RootElement.GetProperty("tokenHash").GetString());
        Assert.Equal((int)InvitationIntent.Automatic, payload.RootElement.GetProperty("intent").GetInt32());
        Assert.False(payload.RootElement.TryGetProperty("name", out _));
        Assert.False(payload.RootElement.TryGetProperty("email", out _));

        // The failed item never entered the unit of work, so it also has no audit record.
        Assert.Equal(2, await observer.AuditEvents.CountAsync(cancellationToken));
    }

    [Fact]
    public async Task CreateRefTestsAsync_FailsApprovalBatchWhenItsNotificationCannotBeEnqueued()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database, cancellationToken);
        var accessor = HttpContextAccessor();
        using var services = new ServiceCollection().AddSingleton(FeatureCreationTests.Access()).BuildServiceProvider();
        accessor.HttpContext!.RequestServices = services;

        await using var context = database.CreateContext(AuditInterceptor(accessor));
        var innerJobService = new JobEnqueueService(
            context, TokenProtection(), NullLogger<JobEnqueueService>.Instance);
        var jobService = FailAfterStaging(
            innerJobService,
            nameof(IJobEnqueueService.EnqueueApprovalNotificationAsync),
            _ => true);

        var result = await RefTestCreationMutations.CreateRefTestsAsync(
            CreateInput(titleId,
            [
                new User("Grace", "Hopper", "grace@example.org"),
                new User("Ada", "Lovelace", "ada@example.org")
            ]),
            context,
            QuestionService(),
            jobService,
            SubscriptionService(),
            accessor,
            NullLoggerFactory.Instance,
            cancellationToken);

        Assert.Equal(2, result.TotalRequested);
        Assert.Equal(0, result.SuccessfullyCreated);
        Assert.Equal(2, result.Failed);
        Assert.Equal(2, result.Errors.Count);
        Assert.Empty(result.CreatedRefTests);

        await using var observer = database.CreateContext();
        Assert.Empty(await observer.RefTests.ToListAsync(cancellationToken));
        Assert.Empty(await observer.Jobs.ToListAsync(cancellationToken));
        Assert.Empty(await observer.AuditEvents.ToListAsync(cancellationToken));
    }

    [Fact]
    public async Task ResetRefTestsAsync_RollsBackFailedItemsAndCountsOnlyCommittedResets()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database, cancellationToken);

        var failedRefTest = RefTest.Create(
            titleId, "Grace", "Hopper", "grace@example.org",
            numberOfQuestions: 2, maxTimeInMinutes: 30, questionIds: ["q1", "q2"],
            sendInvitationAutomatically: true, sendResultsAutomatically: true);
        var resetRefTest = RefTest.Create(
            titleId, "Ada", "Lovelace", "ada@example.org",
            numberOfQuestions: 2, maxTimeInMinutes: 30, questionIds: ["q1", "q2"],
            sendInvitationAutomatically: true, sendResultsAutomatically: true);
        resetRefTest.AdoptScoringPolicy(new ScoringPolicy(new(80, 1, -1, 0, false, false), ScoringOrigin.Upgrade, DateTime.UtcNow, 1));
        resetRefTest.SendInvitation();
        resetRefTest.AcceptPrivacyNotice("v1");
        resetRefTest.Start("v1");

        var failedResultJob = Job.Create(
            JobType.ResultEmail,
            JsonSerializer.Serialize(new ResultEmailPayload(failedRefTest.Id, 1, Guid.NewGuid(), DateTime.UtcNow, 1, 1, 2, 2, 50), JobJsonOptions));
        var resetResultJob = Job.Create(
            JobType.ResultEmail,
            JsonSerializer.Serialize(new ResultEmailPayload(resetRefTest.Id, 1, Guid.NewGuid(), DateTime.UtcNow, 1, 1, 2, 2, 50), JobJsonOptions));

        await using (var seed = database.CreateContext())
        {
            seed.RefTests.AddRange(failedRefTest, resetRefTest);
            seed.Jobs.AddRange(failedResultJob, resetResultJob);
            await seed.SaveChangesAsync(cancellationToken);
        }

        var accessor = HttpContextAccessor();
        await using (var context = database.CreateContext(AuditInterceptor(accessor)))
        {
            var result = await RefTestResetMutations.ResetRefTestsAsync(
                new ResetRefTestsInput(
                    [failedRefTest.Id, resetRefTest.Id],
                    RefTestResetType.Soft,
                    RegenerateToken: false),
                context,
                new JobEnqueueService(context, TokenProtection(), NullLogger<JobEnqueueService>.Instance),
                SubscriptionService(),
                accessor,
                NullLoggerFactory.Instance,
                cancellationToken, features: FeatureCreationTests.Access());

            Assert.Equal(2, result.TotalRequested);
            Assert.Equal(1, result.SuccessfullyReset);
            Assert.Equal(1, result.Failed);
            Assert.Equal(failedRefTest.Id, Assert.Single(result.Errors).RefTestId);
            Assert.Equal(resetRefTest.Id, Assert.Single(result.ResetRefTests).Id);
        }

        await using var observer = database.CreateContext();
        var storedFailedRefTest = await observer.RefTests.SingleAsync(
            refTest => refTest.Id == failedRefTest.Id, cancellationToken);
        Assert.Equal(RefTestStatus.Pending, storedFailedRefTest.Status);
        Assert.Null(storedFailedRefTest.StartedAt);

        var storedResetRefTest = await observer.RefTests.SingleAsync(
            refTest => refTest.Id == resetRefTest.Id, cancellationToken);
        Assert.Equal(RefTestStatus.Pending, storedResetRefTest.Status);
        Assert.Null(storedResetRefTest.StartedAt);

        var jobs = await observer.Jobs.ToListAsync(cancellationToken);
        Assert.Equal(JobStatus.Pending, jobs.Single(job => job.Id == failedResultJob.Id).Status);
        Assert.Equal(JobStatus.Cancelled, jobs.Single(job => job.Id == resetResultJob.Id).Status);

        var auditEvents = await observer.AuditEvents.ToListAsync(cancellationToken);
        Assert.DoesNotContain(auditEvents, audit => audit.StreamId == failedRefTest.Id.ToString());
        Assert.Contains(auditEvents, audit => audit.StreamId == resetRefTest.Id.ToString());
    }

    [Fact]
    public async Task FailedDecisionStagingCannotLeakApprovalsOrTokensIntoALaterSave()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database, ct);
        using var clock = new ExamSessionFixture { Now = new DateTimeOffset(2031, 1, 1, 8, 0, 0, TimeSpan.Zero) };
        var now = clock.Now.UtcDateTime;
        RefTest Pending() => RefTest.Create(titleId, "Test", "Fixture", "test@example.invalid", 1, 30, ["q"],
            true, false, requiresApproval: true, scheduledAt: now.AddHours(2),
            creatorEmail: "creator@example.invalid", now: now.AddDays(-1));
        var pending = new[] { Pending(), Pending() };
        await using (var seed = database.CreateContext())
        {
            seed.RefTests.AddRange(pending);
            await seed.SaveChangesAsync(ct);
        }

        var accessor = HttpContextAccessor(canApprove: true);
        await using var context = database.CreateContext(AuditInterceptor(accessor));
        var jobs = new JobEnqueueService(context, TokenProtection(), NullLogger<JobEnqueueService>.Instance, clock);
        var failure = FailAfterStaging(jobs, nameof(IJobEnqueueService.EnqueueApprovalDecisionEmailAsync), _ => true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => RefTestApprovalMutations.ApproveRefTestsAsync(
            new ApproveRefTestsInput([.. pending.Select(attempt => attempt.Id)]), context, failure,
            SubscriptionService(), accessor, NullLoggerFactory.Instance, ct, clock, features: FeatureCreationTests.Access()));

        Assert.False(context.ChangeTracker.HasChanges());
        Assert.All(context.RefTests.Local, row => Assert.Empty(row.DomainEvents));
        context.RefTestTitles.Add(RefTestTitle.Create("Unrelated"));
        await context.SaveChangesAsync(ct);
        await using var observer = database.CreateContext();
        Assert.False(await observer.Jobs.AnyAsync(ct));
        foreach (var original in pending)
        {
            var stored = await observer.RefTests.SingleAsync(row => row.Id == original.Id, ct);
            Assert.Equal(RefTestStatus.PendingApproval, stored.Status);
            Assert.Equal(original.CreatedAt, stored.CreatedAt);
            Assert.Equal(original.Token, stored.Token);
            Assert.Null(stored.ProtectedInvitationToken);
            Assert.Null(stored.Schedule);
            Assert.False(await observer.AuditEvents.AnyAsync(e => e.StreamId == original.Id.ToString(), ct));
        }
    }

    [Fact]
    public async Task ApproveRefTestsAsync_RollsBackFailedItemsAndRequiresInvitationJobs()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database, cancellationToken);

        var invalidRefTest = RefTest.Create(
            titleId, "Invalid", "Status", "invalid@example.org",
            numberOfQuestions: 2, maxTimeInMinutes: 30, questionIds: ["q1", "q2"],
            sendInvitationAutomatically: true, sendResultsAutomatically: true,
            creatorName: "Test Creator", creatorEmail: "creator@example.org");
        var failedInvitationRefTest = RefTest.Create(
            titleId, "Grace", "Hopper", "grace@example.org",
            numberOfQuestions: 2, maxTimeInMinutes: 30, questionIds: ["q1", "q2"],
            sendInvitationAutomatically: true, sendResultsAutomatically: true,
            requiresApproval: true,
            creatorName: "Test Creator", creatorEmail: "creator@example.org");
        var approvedRefTest = RefTest.Create(
            titleId, "Ada", "Lovelace", "ada@example.org",
            numberOfQuestions: 2, maxTimeInMinutes: 30, questionIds: ["q1", "q2"],
            sendInvitationAutomatically: true, sendResultsAutomatically: true,
            requiresApproval: true,
            creatorName: "Test Creator", creatorEmail: "creator@example.org");
        var failedInvitationToken = failedInvitationRefTest.Token;

        await using (var seed = database.CreateContext())
        {
            seed.RefTests.AddRange(invalidRefTest, failedInvitationRefTest, approvedRefTest);
            await seed.SaveChangesAsync(cancellationToken);
        }

        var accessor = HttpContextAccessor(canApprove: true);
        var tokenProtection = TokenProtection();
        await using (var context = database.CreateContext(AuditInterceptor(accessor)))
        {
            var innerJobService = new JobEnqueueService(
                context, tokenProtection, NullLogger<JobEnqueueService>.Instance);
            var jobService = FailAfterStaging(
                innerJobService,
                nameof(IJobEnqueueService.EnqueueInvitationEmailAsync),
                args => args[0] is RefTest { FirstName: "Grace" });

            var result = await RefTestApprovalMutations.ApproveRefTestsAsync(
                new ApproveRefTestsInput(
                    [invalidRefTest.Id, failedInvitationRefTest.Id, approvedRefTest.Id]),
                context,
                jobService,
                SubscriptionService(),
                accessor,
                NullLoggerFactory.Instance,
                cancellationToken, features: FeatureCreationTests.Access());

            Assert.Equal(3, result.TotalRequested);
            Assert.Equal(1, result.SuccessfullyApproved);
            Assert.Equal(2, result.Failed);
            Assert.Equal(2, result.Errors.Count);
            Assert.Equal(approvedRefTest.Id, Assert.Single(result.ApprovedRefTests).Id);
            Assert.Contains(result.Errors, error => error.RefTestId == invalidRefTest.Id);
            Assert.Contains(result.Errors, error => error.RefTestId == failedInvitationRefTest.Id);
        }

        await using var observer = database.CreateContext();
        var storedInvalidRefTest = await observer.RefTests.SingleAsync(
            refTest => refTest.Id == invalidRefTest.Id, cancellationToken);
        Assert.Equal(RefTestStatus.Pending, storedInvalidRefTest.Status);

        var storedFailedInvitationRefTest = await observer.RefTests.SingleAsync(
            refTest => refTest.Id == failedInvitationRefTest.Id, cancellationToken);
        Assert.Equal(RefTestStatus.PendingApproval, storedFailedInvitationRefTest.Status);
        Assert.Equal(failedInvitationToken, storedFailedInvitationRefTest.Token);
        Assert.Null(storedFailedInvitationRefTest.ProtectedInvitationToken);

        var storedApprovedRefTest = await observer.RefTests.SingleAsync(
            refTest => refTest.Id == approvedRefTest.Id, cancellationToken);
        Assert.Equal(RefTestStatus.Pending, storedApprovedRefTest.Status);
        Assert.NotEqual(approvedRefTest.Token, storedApprovedRefTest.Token);

        var jobs = await observer.Jobs.ToListAsync(cancellationToken);
        var invitationJob = Assert.Single(jobs, job => job.JobType == JobType.InvitationEmail);
        using (var payload = JsonDocument.Parse(invitationJob.Payload))
            Assert.Equal(
                storedApprovedRefTest.Id,
                payload.RootElement.GetProperty("refTestId").GetGuid());
        Assert.Single(jobs, job => job.JobType == JobType.ApprovalDecisionEmail);

        var auditEvents = await observer.AuditEvents.ToListAsync(cancellationToken);
        Assert.DoesNotContain(auditEvents, audit =>
            audit.StreamId == invalidRefTest.Id.ToString() ||
            audit.StreamId == failedInvitationRefTest.Id.ToString());
        Assert.Contains(auditEvents, audit => audit.StreamId == approvedRefTest.Id.ToString());
    }

    [Fact]
    public async Task ReviveRefTestsAsync_RollsBackFailedItemsAndCommitsSuccessfulItems()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database, cancellationToken);
        var tokenProtection = TokenProtection();
        var fixtures = await SeedExpiredRefTestsAsync(database, titleId, cancellationToken);
        var accessor = HttpContextAccessor();

        await using var context = database.CreateContext(AuditInterceptor(accessor));
        var innerJobService = new JobEnqueueService(
            context, tokenProtection, NullLogger<JobEnqueueService>.Instance);
        var jobService = FailAfterStaging(
            innerJobService,
            nameof(IJobEnqueueService.EnqueueInvitationEmailAsync),
            args => args[0] is RefTest refTest && refTest.Id == fixtures[0].Id);

        var result = await RefTestResetMutations.ReviveRefTestsAsync(
            [fixtures[0].Id, fixtures[1].Id],
            context,
            jobService,
            SubscriptionService(),
            accessor,
            NullLoggerFactory.Instance,
            cancellationToken, features: FeatureCreationTests.Access());

        Assert.Equal(2, result.TotalRequested);
        Assert.Equal(1, result.SuccessfullyRevived);
        Assert.Equal(1, result.Failed);
        Assert.Equal(fixtures[0].Id, Assert.Single(result.Errors).RefTestId);
        Assert.Equal(fixtures[1].Id, Assert.Single(result.RevivedRefTests).Id);
        var restoredRefTest = context.RefTests.Local.Single(refTest => refTest.Id == fixtures[0].Id);
        Assert.Equal(fixtures[0].Token, restoredRefTest.Token);
        Assert.Empty(restoredRefTest.DomainEvents);

        await using var observer = database.CreateContext();
        var failedRefTest = await observer.RefTests.SingleAsync(
            refTest => refTest.Id == fixtures[0].Id, cancellationToken);
        Assert.Equal(RefTestStatus.Expired, failedRefTest.Status);
        Assert.Equal(fixtures[0].Token, failedRefTest.Token);
        Assert.Equal(fixtures[0].CreatedAt, failedRefTest.CreatedAt);
        Assert.Equal(fixtures[0].ExpiredAt, failedRefTest.ExpiredAt);
        Assert.NotNull(failedRefTest.InvitationSentAt);
        Assert.Null(failedRefTest.ProtectedInvitationToken);

        var revivedRefTest = await observer.RefTests.SingleAsync(
            refTest => refTest.Id == fixtures[1].Id, cancellationToken);
        Assert.Equal(RefTestStatus.Pending, revivedRefTest.Status);
        Assert.NotEqual(fixtures[1].Token, revivedRefTest.Token);
        Assert.Null(revivedRefTest.ExpiredAt);
        Assert.Null(revivedRefTest.InvitationSentAt);
        var protectedToken = Assert.IsType<string>(revivedRefTest.ProtectedInvitationToken);
        Assert.Equal(
            revivedRefTest.Token,
            RefTest.HashToken(tokenProtection.Unprotect(protectedToken)));

        var jobs = await observer.Jobs.ToListAsync(cancellationToken);
        Assert.Equal(
            JobStatus.Pending,
            jobs.Single(job => job.Id == fixtures[0].InvitationJobId).Status);
        Assert.Equal(
            JobStatus.Cancelled,
            jobs.Single(job => job.Id == fixtures[1].InvitationJobId).Status);
        var newInvitationJob = Assert.Single(
            jobs,
            job => job.Id != fixtures[0].InvitationJobId && job.Id != fixtures[1].InvitationJobId);
        using var payload = JsonDocument.Parse(newInvitationJob.Payload);
        Assert.Equal(fixtures[1].Id, payload.RootElement.GetProperty("refTestId").GetGuid());
        Assert.Equal(
            revivedRefTest.Token,
            payload.RootElement.GetProperty("tokenHash").GetString());

        var auditEvents = await observer.AuditEvents.ToListAsync(cancellationToken);
        Assert.DoesNotContain(auditEvents, audit => audit.StreamId == fixtures[0].Id.ToString());
        Assert.Contains(auditEvents, audit =>
            audit.StreamId == fixtures[1].Id.ToString() && audit.Type == "RefTestRevived");
    }

    [Fact]
    public async Task AuditSaveChangesInterceptor_RetainsDomainEventsWhenSaveFails()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var titleId = await SeedTitleAsync(database, cancellationToken);
        var accessor = HttpContextAccessor();
        var refTest = RefTest.Create(
            titleId,
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 2,
            maxTimeInMinutes: 30,
            questionIds: ["q1", "q2"],
            sendInvitationAutomatically: true,
            sendResultsAutomatically: true);
        var duplicateJob = Job.Create(JobType.InvitationEmail, "{}");

        await using var context = database.CreateContext(AuditInterceptor(accessor));
        context.RefTests.Add(refTest);
        context.Jobs.Add(duplicateJob);

        await using (var seeder = database.CreateContext())
        {
            seeder.Jobs.Add(duplicateJob);
            await seeder.SaveChangesAsync(cancellationToken);
        }

        await Assert.ThrowsAnyAsync<DbUpdateException>(() => context.SaveChangesAsync(cancellationToken));

        Assert.NotEmpty(refTest.DomainEvents);
        Assert.DoesNotContain(
            context.ChangeTracker.Entries<AuditEvent>(),
            entry => entry.State == EntityState.Added);
        await using (var observer = database.CreateContext())
        {
            Assert.Empty(await observer.RefTests.ToListAsync(cancellationToken));
            Assert.Empty(await observer.AuditEvents.ToListAsync(cancellationToken));
        }

        context.Entry(duplicateJob).State = EntityState.Detached;
        await context.SaveChangesAsync(cancellationToken);
        Assert.Empty(refTest.DomainEvents);

        await using var verification = database.CreateContext();
        var auditEvent = Assert.Single(await verification.AuditEvents.ToListAsync(cancellationToken));
        Assert.Equal(refTest.Id.ToString(), auditEvent.StreamId);
        Assert.Equal("RefTestCreated", auditEvent.Type);
    }

    private static async Task<ExpiredRefTestFixture[]> SeedExpiredRefTestsAsync(
        SqliteTestDatabase database,
        Guid titleId,
        CancellationToken cancellationToken)
    {
        await using var context = database.CreateContext();
        var fixtures = new List<ExpiredRefTestFixture>();

        foreach (var (firstName, lastName, email) in new[]
                 {
                     ("Grace", "Hopper", "grace@example.org"),
                     ("Ada", "Lovelace", "ada@example.org")
                 })
        {
            var refTest = RefTest.Create(
                titleId,
                firstName,
                lastName,
                email,
                numberOfQuestions: 2,
                maxTimeInMinutes: 30,
                questionIds: ["q1", "q2"],
                sendInvitationAutomatically: true,
                sendResultsAutomatically: true);
            refTest.SendInvitation();
            refTest.Expire();

            var invitationJob = Job.Create(
                JobType.InvitationEmail,
                JsonSerializer.Serialize(
                    new InvitationEmailPayload(refTest.Id, refTest.Token, refTest.ScheduleRevision, InvitationIntent.Automatic),
                    JobJsonOptions));

            context.RefTests.Add(refTest);
            context.Jobs.Add(invitationJob);
            fixtures.Add(new ExpiredRefTestFixture(
                refTest.Id,
                refTest.Token,
                refTest.CreatedAt,
                refTest.ExpiredAt!.Value,
                invitationJob.Id));
        }

        await context.SaveChangesAsync(cancellationToken);
        return [.. fixtures];
    }

    private static IJobEnqueueService FailAfterStaging(
        IJobEnqueueService innerService,
        string methodName,
        Func<object?[], bool> shouldFail)
    {
        var proxy = DispatchProxy.Create<IJobEnqueueService, JobEnqueueFailureProxy>();
        ((JobEnqueueFailureProxy)(object)proxy).Configure(innerService, methodName, shouldFail);
        return proxy;
    }

    private static IIhfRulesQuestionsService QuestionService() =>
        DispatchProxy.Create<IIhfRulesQuestionsService, QuestionServiceProxy>();

    private static IRefTestSubscriptionService SubscriptionService() =>
        DispatchProxy.Create<IRefTestSubscriptionService, NoOpSubscriptionServiceProxy>();

    private sealed record ExpiredRefTestFixture(
        Guid Id,
        string Token,
        DateTime CreatedAt,
        DateTime ExpiredAt,
        Guid InvitationJobId);

    public class JobEnqueueFailureProxy : DispatchProxy
    {
        private IJobEnqueueService? _innerService;
        private Func<object?[], bool>? _shouldFail;
        private string? _methodName;

        public void Configure(
            IJobEnqueueService innerService,
            string methodName,
            Func<object?[], bool> shouldFail)
        {
            _innerService = innerService;
            _methodName = methodName;
            _shouldFail = shouldFail;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
                throw new InvalidOperationException("Expected an enqueue-service invocation.");

            var innerService = _innerService
                ?? throw new InvalidOperationException("The enqueue-service proxy is not configured.");
            var arguments = args ?? [];
            var task = targetMethod.Invoke(innerService, arguments) as Task
                ?? throw new InvalidOperationException("The enqueue operation did not return a task.");

            return targetMethod.Name == _methodName && _shouldFail?.Invoke(arguments) == true
                ? FailAfterStagingAsync(task)
                : task;
        }

        private static async Task FailAfterStagingAsync(Task enqueueTask)
        {
            await enqueueTask;
            throw new InvalidOperationException("Injected enqueue failure after staging.");
        }
    }

    public class QuestionServiceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IIhfRulesQuestionsService.GetRandomQuestionIdsAsync)
                ? Task.FromResult<List<string>>(["q1", "q2"])
                : throw new NotSupportedException($"Unexpected {targetMethod?.Name} call.");
    }

    public class NoOpSubscriptionServiceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.ReturnType == typeof(Task)
                ? Task.CompletedTask
                : throw new NotSupportedException($"Unexpected {targetMethod?.Name} call.");
    }
}
