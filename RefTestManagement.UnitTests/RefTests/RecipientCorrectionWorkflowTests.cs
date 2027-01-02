using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.Subscriptions;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RecipientCorrectionWorkflowTests : TimeProvider
{
    private const string Corrected = "corrected@example.invalid";
    private static readonly DateTime Now = new(2031, 1, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Opening = Now.AddHours(1);
    private static readonly DateTime Cutoff = Now.AddDays(1);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly FeatureAccess _features = FeatureCreationTests.Access(SettingsBaseline.Default.Values with
    {
        Features = FeatureSelection.Defaults.With(SettingId.FeatureRotateLink, false)
    });
    private DateTime _now = Now;
    public override DateTimeOffset GetUtcNow() => _now;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeliveredCorrectionRequiresFreshAcceptanceBeforeTheOriginalOpening(bool requestNow)
    {
        var ct = Cancellation;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        await AssertSchemaAsync(database.Db);
        var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(),
            new AuditLogOptions().ExcludeEntity<Job>().ExcludeEntity<MailDispatchReceipt>()));
        var title = RefTestTitle.Create("Recipient workflow");
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", "original@example.invalid", 1, 30, ["q1"],
            true, false, now: Now, schedule: new(InvitationMode.Scheduled, Now, Opening, Cutoff, "UTC"));
        attempt.SendInvitation(Now);
        Guid previousReceipt;
        await using (var seed = await factory.CreateDbContextAsync(ct))
        {
            seed.AddRange(title, attempt);
            await seed.SaveChangesAsync(ct);
            previousReceipt = await PrivacyNoticeTestData.ConfirmAsync(seed, attempt, Now);
        }

        var tokens = new RefTestSessionTokenService(_keys, this);
        var protection = new RefTestInvitationTokenProtection(_keys);
        await using var app = await StartApiTestServerAsync(factory, services =>
        {
            services.AddSingleton<ILivePermissionVerifier>(
                new RefTestSubscriptionStreamTests.Grants(ViewDetail, UpdateDetails, SendInvitations));
            services.AddSingleton(_features);
            services.AddSingleton<TimeProvider>(this);
            services.AddSingleton(new RefTestExpirationConfiguration());
            services.AddSingleton(new PrivacyConfiguration { NoticeVersion = "v1" });
            services.AddSingleton<IRefTestSessionTokenService>(tokens);
            services.AddSingleton(SessionStartFixture.Subscriptions());
            services.AddScoped(_ => factory.CreateDbContext());
            services.AddScoped<IPrivacyNoticeAcceptanceUnitOfWork, EfPrivacyNoticeAcceptanceUnitOfWork>();
            services.AddScoped<IJobEnqueueService>(sp => new JobEnqueueService(
                sp.GetRequiredService<RefTestManagementContext>(), protection, NullLogger<JobEnqueueService>.Instance, this));
            services.AddSingleton<IRecipientCorrectionUnitOfWork>(new EfRecipientCorrectionUnitOfWork(
                factory, protection, _keys, this, new(), new()));
        });
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var original = attempt.GetIssuedToken();
        var previousSession = await ExchangeAsync(client, original);
        var leases = new RefTestSessionService();
        await using var oldReader = await factory.CreateDbContextAsync(ct);
        var oldClock = new PausedClock();
        using var oldConnection = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var oldTab = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            previousSession, "previous", oldReader, leases, tokens, oldClock, oldConnection.Token)
            .GetAsyncEnumerator(oldConnection.Token);
        Assert.True(await oldTab.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, oldTab.Current.Status);

        var list = await RequestAsync(client, "{ refTests(first: 1) { nodes { id } } }", null, ViewList);
        var id = list.GetProperty("refTests").GetProperty("nodes")[0].GetProperty("id").GetString()!;
        var input = new
        {
            id, firstName = "Test", lastName = "Fixture", email = Corrected, expectedVersion = attempt.Version,
            confirmSameParticipant = true, resendInvitation = requestNow
        };
        var reply = await RequestAsync(client, Document("ref-tests", "update-ref-test-details"), new { input },
            requestNow ? [ViewDetail, UpdateDetails, SendInvitations] : [ViewDetail, UpdateDetails]);
        var payload = reply.GetProperty("updateRefTestDetails");
        Assert.Equal(JsonValueKind.Null, payload.GetProperty("errors").ValueKind);
        var result = payload.GetProperty("refTest");
        Assert.Equal(new[] { "id", "recipientCorrectionOutcome" }, result.EnumerateObject().Select(p => p.Name));
        Assert.Equal(id, result.GetProperty("id").GetString());
        Assert.Equal(requestNow ? "REQUESTED" : "REVOKED", result.GetProperty("recipientCorrectionOutcome").GetString());
        await using (var read = await factory.CreateDbContextAsync(ct))
        {
            var stored = await read.RefTests.SingleAsync(ct);
            Assert.True(stored.Token != attempt.Token && stored.Email == Corrected);
            Assert.Null(stored.PrivacyNoticeAcceptedAt);
            Assert.False(await read.RefTestNoticeEvidence.AnyAsync(e => e.RefTestId == attempt.Id, ct));
            Assert.Null(stored.InvitationSentAt);
            Assert.Equal(requestNow ? 1 : 0, await read.Jobs.CountAsync(ct));
            Assert.False(await read.MailDispatchReceipts.AnyAsync(ct));
            var stream = attempt.Id.ToString();
            Assert.Equal(1, await read.AuditEvents.CountAsync(e =>
                e.StreamId == stream && e.Type == "RefTestTokenRegenerated", ct));
        }
        foreach (var token in new[] { original, previousSession })
        {
            var denied = await WelcomeAsync(client, token);
            Assert.Equal("RefTestNotFoundError", denied.GetProperty("__typename").GetString());
            Assert.False(denied.TryGetProperty("email", out _));
            AssertError(await StartAsync(client, token), "RefTestNotFoundError");
        }

        if (!requestNow)
        {
            var send = await RequestAsync(client, Document("ref-tests", "send-invitations"),
                new { input = new { ids = new[] { id } } }, SendInvitations, ViewDetail);
            var queued = send.GetProperty("sendInvitations").GetProperty("sendInvitationsResult");
            Assert.Equal(1, queued.GetProperty("successfullySent").GetInt32());
            Assert.Equal(0, queued.GetProperty("failed").GetInt32());
        }

        var replacement = await DispatchAsync(factory);
        var welcome = await WelcomeAsync(client, replacement);
        Assert.True(welcome.GetProperty("email").GetString() == Corrected);
        Assert.Equal("WAITING", welcome.GetProperty("availability").GetString());
        Assert.Equal(Opening, welcome.GetProperty("opensAtUtc").GetDateTime().ToUniversalTime());
        Assert.Equal(Cutoff, welcome.GetProperty("startBeforeUtc").GetDateTime().ToUniversalTime());
        AssertError(await SessionAsync(client, replacement), "RefTestValidationError");
        var choice = new { input = await PrivacyNoticeTestData.OfferedChoiceAsync(client, replacement) };
        var accepted = await RequestAsync(client, Document("ref-test", "accept-privacy-notice"), choice);
        Assert.Equal(JsonValueKind.Null, accepted.GetProperty("acceptPrivacyNotice").GetProperty("errors").ValueKind);
        // The corrected recipient can recover the same receipt after a lost response.
        var retry = await RequestAsync(client, """
            mutation ConfirmAgain($input: AcceptPrivacyNoticeInput!) {
              acceptPrivacyNotice(input: $input) { participantRefTest { noticeReceiptId } }
            }
            """, choice);
        var receipt = Guid.Parse(retry.GetProperty("acceptPrivacyNotice").GetProperty("participantRefTest")
            .GetProperty("noticeReceiptId").GetString()!);
        Assert.True(receipt != previousReceipt);
        var session = await ExchangeAsync(client, replacement);
        AssertError(await StartAsync(client, session, receipt), "RefTestValidationError");

        // The stale tab has not yet renewed or disconnected when the corrected participant joins.
        await using var newReader = await factory.CreateDbContextAsync(ct);
        await using var newTab = RefTestSubscriptions.SubscribeToRefTestSessionLock(
            session, "current", newReader, leases, tokens, this, ct).GetAsyncEnumerator(ct);
        Assert.True(await newTab.MoveNextAsync());
        Assert.Equal(RefTestSessionStatus.Acquired, newTab.Current.Status);
        // A regression that renews this lease would otherwise wait forever for a second manual tick.
        oldConnection.CancelAfter(TimeSpan.FromSeconds(10));
        oldClock.Tick();
        Assert.False(await oldTab.MoveNextAsync());
        _now = Opening;
        AssertError(await StartAsync(client, session, previousReceipt), "PrivacyNoticeChangedError");
        var started = (await StartAsync(client, session, receipt)).GetProperty("participantRefTest");
        Assert.Equal("RUNNING", started.GetProperty("availability").GetString());
        await using var check = await factory.CreateDbContextAsync(ct);
        var current = await check.RefTests.SingleAsync(ct);
        Assert.Equal(Opening, current.StartedAt);
        Assert.Equal(Now, current.PrivacyNoticeAcceptedAt);
        Assert.True(await leases.RenewSessionAsync(current.ParticipantLeaseKey(), "current", ct));
    }

    private async Task<string> DispatchAsync(IDbContextFactory<RefTestManagementContext> factory)
    {
        var ct = Cancellation;
        await using var worker = await factory.CreateDbContextAsync(ct);
        var queue = new EfJobQueueStore(worker, NullLogger<EfJobQueueStore>.Instance, this);
        var id = Assert.Single(await queue.GetReadyJobIdsAsync(Now, 3, 10, ct));
        var job = await queue.ClaimJobAsync(id, 3, TimeSpan.FromMinutes(2), ct);
        Assert.NotNull(job);
        Assert.Equal(JobType.InvitationEmail, job.JobType);
        var work = JsonSerializer.Deserialize<InvitationEmailPayload>(job.Payload, JsonSerializerOptions.Web);
        Assert.Equal(InvitationIntent.Manual, work?.Intent);

        string? link = null;
        var submissions = 0;
        var mail = DispatchProxy.Create<IEmailService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)mail).Call = (method, args) =>
        {
            Assert.Equal(nameof(IEmailService.SendRefTestInvitationAsync), method);
            return SubmitAsync(args);
        };
        async Task<bool> SubmitAsync(object?[] args)
        {
            var reserve = (Func<CancellationToken, Task<bool>>)args[7]!;
            if (!await reserve((CancellationToken)args[8]!)) return false;
            await using var read = await factory.CreateDbContextAsync(ct);
            Assert.Equal(DispatchState.Reserved, (await read.MailDispatchReceipts.SingleAsync(ct)).State);
            Assert.False(await read.RefTests.AnyAsync(r => r.InvitationSentAt != null, ct));
            Assert.True((string)args[2]! == Corrected);
            Assert.Equal(new RefTestWindow(Opening, Cutoff, "UTC"), (RefTestWindow)args[6]!);
            link = (string)args[3]!;
            submissions++;
            return true;
        }

        var handler = new InvitationEmailJobHandler(mail, worker, SessionStartFixture.Subscriptions(),
            new RefTestInvitationTokenProtection(_keys), NullLogger<InvitationEmailJobHandler>.Instance,
            timeProvider: this, features: _features, receipts: new(factory, _keys, this));
        await using var services = new ServiceCollection().AddSingleton<TimeProvider>(this)
            .AddKeyedSingleton<IJobHandler>(JobType.InvitationEmail, handler).BuildServiceProvider();
        await BackgroundJobService.ProcessJobAsync(job, services, queue, NullLogger.Instance, 3, ct);
        Assert.Equal(1, submissions);
        Assert.NotNull(link);
        await using var check = await factory.CreateDbContextAsync(ct);
        Assert.Equal(JobStatus.Completed, (await check.Jobs.SingleAsync(ct)).Status);
        Assert.Equal(DispatchState.Accepted, (await check.MailDispatchReceipts.SingleAsync(ct)).State);
        var attempt = await check.RefTests.SingleAsync(ct);
        Assert.Equal(Now, attempt.InvitationSentAt);
        Assert.True(RefTest.HashToken(link) == attempt.Token);
        return link;
    }

    private static async Task AssertSchemaAsync(RefTestManagementContext db)
    {
        var provider = (Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER") ?? "SQLite") switch
        {
            "SQLite" => "Microsoft.EntityFrameworkCore.Sqlite",
            "SqlServer" => "Microsoft.EntityFrameworkCore.SqlServer",
            "PostgreSQL" => "Npgsql.EntityFrameworkCore.PostgreSQL",
            "MySQL" => "MySql.EntityFrameworkCore",
            _ => throw new InvalidOperationException("Unknown test provider.")
        };
        Assert.Equal(provider, db.Database.ProviderName);
        var migrations = db.Database.GetMigrations().ToArray();
        Assert.NotEmpty(migrations);
        Assert.Equal(migrations, await db.Database.GetAppliedMigrationsAsync(Cancellation));
    }

    private static string Document(string area, string mutation)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "RefTestManagement.slnx"))) root = root.Parent;
        Assert.NotNull(root);
        return File.ReadAllText(Path.Combine(root.FullName, "RefTestManagement.Ui", "graphql",
            area, "mutations", mutation + ".graphql"));
    }

    private static async Task<JsonElement> RequestAsync(HttpClient client, string query, object? variables,
        params string[] permissions)
    {
        using var response = await ExecuteGraphQlWithVariablesAsync(client, query, variables, Cancellation, permissions);
        // Never print a participant response or its credentials in test diagnostics.
        Assert.False(response.RootElement.TryGetProperty("errors", out _));
        return response.RootElement.GetProperty("data").Clone();
    }

    private static async Task<JsonElement> WelcomeAsync(HttpClient client, string token) =>
        (await RequestAsync(client, """
            query Welcome($token: String!) {
              refTestByToken(token: $token) {
                __typename
                ... on ParticipantRefTest { availability opensAtUtc startBeforeUtc email }
              }
            }
            """, new { token })).GetProperty("refTestByToken");

    private static async Task<JsonElement> StartAsync(HttpClient client, string token, Guid? noticeReceiptId = null) =>
        (await RequestAsync(client, """
            mutation Start($input: StartRefTestInput!) {
              startRefTest(input: $input) { participantRefTest { availability } errors { __typename } }
            }
            """, new { input = new { token, noticeReceiptId } })).GetProperty("startRefTest");

    private static async Task<JsonElement> SessionAsync(HttpClient client, string token) =>
        (await RequestAsync(client, Document("ref-test", "create-ref-test-session"),
            new { input = new { token } })).GetProperty("createRefTestSession");

    private static async Task<string> ExchangeAsync(HttpClient client, string token) =>
        (await SessionAsync(client, token)).GetProperty("participantSessionDto").GetProperty("sessionToken").GetString()!;

    private static void AssertError(JsonElement result, string type)
    {
        var errors = result.GetProperty("errors");
        Assert.Equal(1, errors.GetArrayLength());
        Assert.Equal(type, errors[0].GetProperty("__typename").GetString());
    }

    private sealed class PausedClock : TimeProvider
    {
        public Action Tick { get; private set; } = null!;
        public override DateTimeOffset GetUtcNow() => Now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Tick = () => callback(state);
            return base.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, period);
        }
    }
}
