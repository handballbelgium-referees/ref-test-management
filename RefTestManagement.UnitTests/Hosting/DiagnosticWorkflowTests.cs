using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using DotNet.Testcontainers.Builders;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Hosting.Services;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Testcontainers.Redis;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class DiagnosticWorkflowTests
{
    [Theory]
    [InlineData(HostingMode.All)]
    [InlineData(HostingMode.Api)]
    [InlineData(HostingMode.Worker)]
    public async Task CorruptSettingsBlockReadinessWithoutMutatingTheQueue(HostingMode mode)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(database), SettingsBaseline.Default);
        await store.CommitAsync(0, [new(SettingId.ScheduledDelayMinutes, new(Number: 24))], ct);
        await using var db = database.CreateContext();
        db.Jobs.Add(Job.Create(JobType.ReportEmail, "{}"));
        await db.SaveChangesAsync(ct);
        var original = await db.ApplicationSettings.Select(x => x.Payload).SingleAsync(ct);
        var audits = await db.AuditEvents.CountAsync(ct);
        await db.ApplicationSettings.ExecuteUpdateAsync(b => b.SetProperty(s => s.Payload, DiagnosticCapture.Mailbox), ct);
        await using var services = new ServiceCollection()
            .AddSingleton<ISettingsStore>(store)
            .AddScoped<ISettingsReader, EffectiveSettingsReader>().BuildServiceProvider();
        var startup = new SettingsStartup(services.GetRequiredService<IServiceScopeFactory>(), mode);

        var refusal = await Assert.ThrowsAsync<SettingsValidationException>(() => startup.InitializeAsync(ct));
        Assert.False(DiagnosticCapture.ContainsMarker(refusal.Message));
        Assert.Throws<InvalidOperationException>(() => startup.Snapshot);
        db.ChangeTracker.Clear();
        var pending = await db.Jobs.SingleAsync(ct);
        Assert.Equal(JobStatus.Pending, pending.Status);
        Assert.Null(pending.ErrorMessage);
        Assert.Equal(0, pending.Attempts);
        Assert.Equal(audits, await db.AuditEvents.CountAsync(ct));

        await db.ApplicationSettings.ExecuteUpdateAsync(b => b.SetProperty(s => s.Payload, original), ct);
        await startup.InitializeAsync(ct);
        Assert.Equal(24, startup.Snapshot.Values.DelayMinutes);
    }

    [Fact]
    public async Task SharedLeaseErrorsDoNotDiscloseKeysOrReleaseAnotherOwnersLock()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var redis = new RedisBuilder("redis:latest")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Ready to accept connections"))
            .Build();
        await redis.StartAsync(ct);
        using var first = await ConnectionMultiplexer.ConnectAsync(redis.GetConnectionString());
        using var second = await ConnectionMultiplexer.ConnectAsync(redis.GetConnectionString());
        using var capture = new DiagnosticCapture();
        using var loggers = LoggerFactory.Create(logging =>
        {
            OperationalLogging.Configure(logging, HostRole.Api, capture.Stdout, capture.Stderr);
            logging.SetMinimumLevel(LogLevel.Trace);
        });
        var environment = Host.CreateEmptyApplicationBuilder(null).Environment;
        var logger = loggers.CreateLogger<RedisRefTestSessionService>();
        var owner = new RedisRefTestSessionService(first, environment, logger);
        var other = new RedisRefTestSessionService(second, environment, logger);
        const string key = DiagnosticCapture.Marker;
        Assert.True(await owner.TryAcquireSessionAsync(key, DiagnosticCapture.Mailbox, ct));
        Assert.False(await other.TryAcquireSessionAsync(key, "second", ct));
        await other.ReleaseSessionAsync(key, "second");
        Assert.True(await owner.RenewSessionAsync(key, DiagnosticCapture.Mailbox, ct));

        // Force a real WRONGTYPE response on a separate fixture key. A failed
        // best-effort release must not delete an unrelated active lease.
        var invalid = key + "-invalid";
        await first.GetDatabase().ListRightPushAsync(
            $"ref-test-management:{environment.EnvironmentName}:session-lock:{invalid}", DiagnosticCapture.Marker);
        using var scope = DiagnosticReference.Begin();
        await other.ReleaseSessionAsync(invalid, DiagnosticCapture.Mailbox);
        Assert.True(await owner.RenewSessionAsync(key, DiagnosticCapture.Mailbox, ct));
        await owner.ReleaseSessionAsync(key, DiagnosticCapture.Mailbox);
        Assert.True(await other.TryAcquireSessionAsync(key, "second", ct));

        Assert.False(capture.Leaked);
        Assert.True(string.IsNullOrEmpty(capture.Error));
        var lines = capture.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.True(lines[0].Contains("code=SESSION_UNAVAILABLE operation=Redis outcome=Unavailable ref=" +
            DiagnosticReference.Current.Value, StringComparison.Ordinal));
        Assert.False(lines[0].Contains("WRONGTYPE", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HostingMode.All)]
    [InlineData(HostingMode.Api)]
    public async Task ReclaimedInvitationKeepsOneReceiptAndOneSafeFailurePerBoundary(HostingMode apiMode)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        using var capture = new DiagnosticCapture();
        var clock = new PrivacyNoticeTestData.Clock(new DateTime(2035, 2, 1, 10, 0, 0, DateTimeKind.Utc));
        var keys = new EphemeralDataProtectionProvider();
        var audit = new AuditLogOptions().ExcludeEntity<Job>().ExcludeEntity<MailDispatchReceipt>();
        var factory = new SettingsTestFactory(() => database.CreateContext(
            new AuditSaveChangesInterceptor(new HttpContextAccessor(), audit)));
        var wire = new WorkflowTransport();
        var hints = new RefTestSubscriptionsTests.FailingTopicEventSender();
        var flags = FeatureSelection.Defaults;
        const string origin = "https://" + DiagnosticCapture.Domain + "/" + DiagnosticCapture.Marker;

        void Configure(IServiceCollection services, HostingMode mode)
        {
            services.AddLogging(logging =>
            {
                OperationalLogging.Configure(logging, mode == HostingMode.Worker ? HostRole.Worker : HostRole.Api,
                    capture.Stdout, capture.Stderr);
                logging.SetMinimumLevel(LogLevel.Trace);
            });
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton<IDataProtectionProvider>(keys);
            services.AddScoped(_ => factory.CreateDbContext());
            services.AddSingleton(SettingsBaseline.Default);
            services.AddSingleton(new RefTestExpirationConfiguration());
            services.AddSingleton(LanguageConfiguration.CreateDefault());
            const string app = "https://" + DiagnosticCapture.Domain;
            services.AddSingleton(EmailDestinationPolicy.Validate(app, app, "https://api.brevo.com/v3", app, null));
            services.AddSingleton(new EmailConfiguration
            {
                BaseUrl = app, LogoBaseUrl = app,
                BrevoApiKey = DiagnosticCapture.Marker, FromName = DiagnosticCapture.Marker,
                FromEmail = DiagnosticCapture.Mailbox
            });
            services.AddInfrastructureServices().AddIhfRulesQuestionsHttpClient(origin + "/rules");
            services.RemoveAll<FeatureAccess>().AddScoped(_ =>
                FeatureCreationTests.Access(SettingsBaseline.Default.Values with { Features = flags }));
            services.Insert(0, ServiceDescriptor.Singleton<IHttpMessageHandlerBuilderFilter>(wire));
            if (mode != HostingMode.Api)
            {
                services.AddJobHandlers();
                services.AddSingleton(new BackgroundJobConfiguration { MaxAttempts = 3 });
                services.AddTransient<BackgroundJobService>();
                services.AddScoped<IRefTestSubscriptionService>(sp =>
                    new RefTestSubscriptionService(hints, sp.GetRequiredService<ILogger<RefTestSubscriptionService>>()));
            }
        }

        ServiceProvider? SplitWorker()
        {
            if (apiMode == HostingMode.All) return null;
            var services = new ServiceCollection();
            services.AddSingleton<IDbContextFactory<RefTestManagementContext>>(factory);
            Configure(services, HostingMode.Worker);
            return services.BuildServiceProvider();
        }

        // Seed without the interceptor. Only the API request and subsequent worker transitions are audited.
        await using (var seed = database.CreateContext())
        {
            var title = RefTestTitle.Create(DiagnosticCapture.Marker);
            seed.AddRange(title, RefTest.Create(title.Id, DiagnosticCapture.Marker, "Fixture",
                DiagnosticCapture.Mailbox, 1, 30, ["q"], false, false, now: clock.NowUtc));
            await seed.SaveChangesAsync(ct);
        }

        await using var api = await StartApiTestServerAsync(factory, services =>
        {
            Configure(services, apiMode);
            services.AddSingleton<ILivePermissionVerifier>(new InvitationGrant());
        });
        using var client = api.GetTestClient();
        await using (var request = api.Services.CreateAsyncScope())
        {
            var questions = request.ServiceProvider.GetRequiredService<IIhfRulesQuestionsService>();
            var failure = await Record.ExceptionAsync(() => questions.GetRandomQuestionIdsAsync(1, ct));
            Assert.True(failure is InvalidOperationException { InnerException: null });
            Assert.False(DiagnosticCapture.ContainsMarker(failure.Message));
        }

        using var list = await ExecuteGraphQlAsync(client, "{ refTests(first: 1) { nodes { id } } }", ct,
            Permissions.RefTests.ViewList);
        Assert.False(DiagnosticCapture.ContainsMarker(list.RootElement.GetRawText()));
        Assert.False(list.RootElement.TryGetProperty("errors", out _));
        var id = list.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes")[0]
            .GetProperty("id").GetString();
        const string mutation = """
            mutation Invite($input: SendInvitationsInput!) {
              sendInvitations(input: $input) { sendInvitationsResult { successfullySent failed } }
            }
            """;
        using var result = await ExecuteGraphQlWithVariablesAsync(client, mutation, new { input = new { ids = new[] { id } } },
            ct, Permissions.RefTests.SendInvitations);
        Assert.False(DiagnosticCapture.ContainsMarker(result.RootElement.GetRawText()));
        Assert.False(result.RootElement.TryGetProperty("errors", out _));
        var sent = result.RootElement.GetProperty("data").GetProperty("sendInvitations").GetProperty("sendInvitationsResult");
        Assert.Equal(1, sent.GetProperty("successfullySent").GetInt32());
        Assert.Equal(0, sent.GetProperty("failed").GetInt32());

        // Independent, fresh contexts see only committed work, including during an abandoned lease.
        async Task<Job> ObserveAsync(JobStatus status, int attempts, DispatchState? receipt, bool delivered = false)
        {
            await using var observer = database.CreateContext();
            var job = await observer.Jobs.SingleAsync(ct);
            Assert.Equal(JobType.InvitationEmail, job.JobType);
            Assert.Equal(status, job.Status);
            Assert.Equal(attempts, job.Attempts);
            Assert.False(DiagnosticCapture.ContainsMarker(job.ErrorMessage));
            if (receipt.HasValue)
            {
                var slot = await observer.MailDispatchReceipts.SingleAsync(ct);
                Assert.Equal(job.Id, slot.JobId);
                Assert.Equal(receipt.Value, slot.State);
            }
            else Assert.False(await observer.MailDispatchReceipts.AnyAsync(ct));
            var attempt = await observer.RefTests.SingleAsync(ct);
            Assert.Equal(delivered, attempt.InvitationSentAt.HasValue);
            Assert.Equal(delivered, attempt.ProtectedInvitationToken is null);
            Assert.Equal(RefTestStatus.Pending, attempt.Status);
            var events = await observer.AuditEvents.OrderBy(x => x.Version).Select(x => x.Type).ToListAsync(ct);
            string[] expected = delivered
                ? ["RefTestTokenRegenerated", "RefTestInvitationSent"] : ["RefTestTokenRegenerated"];
            Assert.Equal(expected, events);
            return job;
        }

        var queued = await ObserveAsync(JobStatus.Pending, 0, null);
        Assert.Null(queued.ErrorMessage);
        Assert.Empty(wire.Keys);
        flags = flags.With(SettingId.FeatureRequestInvitations, false).With(SettingId.FeatureDispatchInvitations, false);
        await using (var split = SplitWorker())
        {
            var services = split ?? api.Services;
            var worker = services.GetRequiredService<BackgroundJobService>();
            await worker.ProcessJobsAsync(ct);
            var held = await ObserveAsync(JobStatus.Pending, 0, null);
            Assert.Equal(JobDisposition.Held, held.Disposition);
            Assert.Equal(queued.ExecuteAfter, held.ExecuteAfter);
            Assert.Empty(wire.Keys);

            flags = flags.With(SettingId.FeatureDispatchInvitations, true);
            await worker.ProcessJobsAsync(ct);
            var rejected = await ObserveAsync(JobStatus.Pending, 1, DispatchState.Ready);
            Assert.Equal(JobDiagnosticCode.MailRejected, rejected.ErrorMessage);
            Assert.Equal(queued.ExecuteAfter, rejected.ExecuteAfter);
            Assert.Single(wire.Keys);
            Assert.Equal(0, hints.Calls);

            // Stop the retrying worker just after the atomic claim, before another handoff.
            await using var abandoned = services.CreateAsyncScope();
            var queue = abandoned.ServiceProvider.GetRequiredService<IJobQueueStore>();
            Assert.NotNull(await queue.ClaimJobAsync(queued.Id, 3, TimeSpan.FromMinutes(1), ct));
        }

        await using (var split = SplitWorker())
        {
            var restarted = (split ?? api.Services).GetRequiredService<BackgroundJobService>();
            await restarted.ProcessJobsAsync(ct);
            await ObserveAsync(JobStatus.Processing, 1, DispatchState.Ready);
            Assert.Single(wire.Keys);
            clock.NowUtc = clock.NowUtc.AddMinutes(2);
            await restarted.ProcessJobsAsync(ct);
            await restarted.ProcessJobsAsync(ct);
        }
        var completed = await ObserveAsync(JobStatus.Completed, 2, DispatchState.Accepted, delivered: true);
        Assert.Equal(queued.Id, completed.Id);
        Assert.Null(completed.ErrorMessage);
        Assert.Null(completed.LockedUntil);
        Assert.Equal(2, wire.Keys.Count);
        Assert.True(wire.Keys[0] != Guid.Empty && wire.Keys[0] == wire.Keys[1]);
        Assert.Equal(1, wire.RulesCalls);
        Assert.Equal(0, wire.UnknownCalls);
        Assert.Equal(2, hints.Calls);
        await api.StopAsync(ct);

        Assert.False(capture.Leaked);
        foreach (var stream in new[] { capture.Output, capture.Error })
        foreach (var identifier in new[] { queued.Id, wire.Keys[0] })
        {
            Assert.False(stream.Contains(identifier.ToString("D"), StringComparison.OrdinalIgnoreCase));
            Assert.False(stream.Contains(identifier.ToString("N"), StringComparison.OrdinalIgnoreCase));
        }
        var output = capture.Output + capture.Error;
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var workerRole = apiMode == HostingMode.All ? "host=Api " : "host=Worker ";
        int Count(params string[] terms) => lines.Count(line =>
            terms.All(term => line.Contains(term, StringComparison.Ordinal)));
        Assert.Equal(1, Count("host=Api ", "code=QUESTIONS_UNAVAILABLE "));
        Assert.Equal(1, Count("host=Api ", "event=JOB_ENQUEUED kind=InvitationEmail"));
        Assert.Equal(3, Count(workerRole, "event=JOBS_FOUND count=1"));
        Assert.Equal(1, Count(workerRole, "code=MAIL_REJECTED operation=Invitation outcome=Refused", "status=429"));
        Assert.Equal(1, Count(workerRole, "code=MAIL_REJECTED operation=Job outcome=RetryPending", "attempt=1 limit=3"));
        Assert.Equal(1, Count(workerRole, "event=MAIL_SENT"));
        Assert.Equal(2, Count(workerRole, "code=SUBSCRIPTION_FAILED "));
        Assert.Equal(1, Count(workerRole, "event=JOB_COMPLETED kind=InvitationEmail"));
    }

    private sealed class InvitationGrant : ILivePermissionVerifier
    {
        public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(requiredPermission == Permissions.RefTests.SendInvitations &&
                user.HasClaim("permissions", requiredPermission));
    }

    // Replace every outbound wire, including unknown destinations, while preserving production client behavior.
    private sealed class WorkflowTransport : IHttpMessageHandlerBuilderFilter
    {
        public List<Guid> Keys { get; } = [];
        public int RulesCalls { get; private set; }
        public int UnknownCalls { get; private set; }

        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            builder.PrimaryHandler.Dispose();
            builder.PrimaryHandler = new Wire(this);
        };

        private sealed class Wire(WorkflowTransport state) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                ct.ThrowIfCancellationRequested();
                var path = request.RequestUri!.AbsolutePath;
                if (request.Method == HttpMethod.Get && path.EndsWith("/RefTest-logo.png", StringComparison.Ordinal))
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) };
                if (request.Method == HttpMethod.Post && path.EndsWith("/rules", StringComparison.Ordinal))
                {
                    state.RulesCalls++;
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = JsonContent.Create(new { errors = new[] { new { message = DiagnosticCapture.Mailbox } } })
                    };
                }
                if (request.Method == HttpMethod.Post &&
                    request.RequestUri.AbsoluteUri == "https://api.brevo.com/v3/smtp/email" &&
                    request.Headers.TryGetValues("api-key", out var values) &&
                    values.SequenceEqual([DiagnosticCapture.Marker]))
                {
                    using var body = await request.Content!.ReadFromJsonAsync<JsonDocument>(ct);
                    state.Keys.Add(body!.RootElement.GetProperty("headers").GetProperty("idempotencyKey").GetGuid());
                    return new HttpResponseMessage(state.Keys.Count == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.Created)
                        { Content = new StringContent(DiagnosticCapture.Marker) };
                }
                state.UnknownCalls++;
                return new HttpResponseMessage(HttpStatusCode.BadRequest);
            }
        }
    }
}
