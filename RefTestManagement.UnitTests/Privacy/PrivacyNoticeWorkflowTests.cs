using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.PrivacyNoticeTestData;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Two independent API hosts share only the primary, keys and a controlled clock.</summary>
public sealed class PrivacyNoticeWorkflowTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTime Now = new(2031, 2, 1, 22, 59, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false, "en", "de")]
    [InlineData(true, "nl", "fr")]
    public async Task HostsRefuseAnUnverifiableFirstStartAndRecoverWithoutReplacingEvidence(
        bool linked, string originalLanguage, string newLanguage)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var clock = new Clock(Now);
        var legacy = await SeedAsync(db, linked, "legacy", running: true);
        var first = await PublishAsync(db, Now);
        var next = Create(first.EffectiveDate.AddDays(1), "v2");
        var staged = await PrivacyNoticeArchive.PublishAsync(db, next, next.Digest, Ct, clock);
        var unchanged = await SeedAsync(db, linked, "unchanged");
        var pending = await SeedAsync(db, linked, "pending");
        var keys = new EphemeralDataProtectionProvider();
        var starts = new List<Guid>();
        var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
        await using var hostA = await HostAsync(factory, clock, keys, starts, unavailable: false);
        await using var hostB = await HostAsync(factory, clock, keys, starts, unavailable: true);
        var off = await hostA.Services.GetRequiredService<FeatureAccess>().ReadAsync(Ct);
        Assert.All(FeatureCatalog.All, entry => Assert.False(off.Values.Features[entry.Id]));
        Assert.Null(await hostB.Services.GetRequiredService<FeatureAccess>().TryReadAsync(Ct));
        using var a = hostA.GetTestClient();
        using var b = hostB.GetTestClient();

        var before = await NoticeAsync(a, originalLanguage);
        Assert.Equal(first.Id, before.GetProperty("revision").GetGuid());
        Assert.True(JsonElement.DeepEquals(before, await NoticeAsync(b, originalLanguage)));
        Assert.Equal(JsonValueKind.Null, (await NoticeAsync(b, newLanguage, staged.Id)).ValueKind);

        var original = await OfferedChoiceAsync(a, unchanged.GetIssuedToken(), originalLanguage);
        var bound = await ConfirmAsync(b, original);
        Assert.Equal(bound, await ConfirmAsync(a, original));
        var running = await ExchangeAsync(a, unchanged.GetIssuedToken());
        Assert.Equal(Now, await StartAsync(b, running, bound));

        var stale = await OfferedChoiceAsync(b, pending.GetIssuedToken(), originalLanguage);
        var initial = await ConfirmAsync(a, stale);
        var browser = await ExchangeAsync(b, pending.GetIssuedToken());
        await MutationAsync(a, "startRefTest", new { token = browser, noticeReceiptId = bound },
            "PrivacyNoticeChangedError");

        // Simulate a damaged copy in the isolated primary. Restore the exact reviewed bytes below.
        db.Entry(staged).Property(e => e.Document).CurrentValue = "{}";
        await db.SaveChangesAsync(Ct);
        clock.NowUtc = next.EffectiveAtUtc;
        foreach (var client in new[] { a, b })
        {
            Assert.Equal(JsonValueKind.Null, (await NoticeAsync(client, newLanguage)).ValueKind);
            await MutationAsync(client, "createRefTestSession", new { token = browser }, "PrivacyNoticeUnavailableError");
            await MutationAsync(client, "startRefTest", new { token = browser, noticeReceiptId = initial },
                "PrivacyNoticeUnavailableError");
        }

        Assert.Equal(Now, await StartAsync(a, running));
        Assert.Equal(legacy.StartedAt, await StartAsync(b, await ExchangeAsync(a, legacy.GetIssuedToken())));
        Assert.False(await db.RefTestNoticeEvidence.AnyAsync(e => e.RefTestId == legacy.Id, Ct));
        db.Entry(staged).Property(e => e.Document).CurrentValue = next.Document;
        await db.SaveChangesAsync(Ct);
        var restored = await PrivacyNoticeArchive.PublishAsync(db, next, next.Digest, Ct, clock);
        Assert.Equal(staged.Id, restored.Id);
        Assert.Equal(next.Digest, restored.Digest);
        var after = await NoticeAsync(b, newLanguage);
        Assert.Equal(staged.Id, after.GetProperty("revision").GetGuid());
        Assert.True(JsonElement.DeepEquals(after, await NoticeAsync(a, newLanguage)));
        var archive = await NoticeAsync(b, originalLanguage, first.Id);
        Assert.True(archive.GetProperty("superseded").GetBoolean());
        Assert.True(JsonElement.DeepEquals(before.GetProperty("document"), archive.GetProperty("document")));

        await MutationAsync(b, "acceptPrivacyNotice", stale, "PrivacyNoticeChangedError");
        await MutationAsync(a, "startRefTest", new { token = browser, noticeReceiptId = initial },
            "PrivacyNoticeChangedError");
        Assert.Equal(unchanged.Id, Assert.Single(starts));
        Assert.Null((await db.RefTests.AsNoTracking().SingleAsync(t => t.Id == pending.Id, Ct)).StartedAt);
        Assert.Null((await db.RefTestNoticeEvidence.AsNoTracking().SingleAsync(e => e.Id == initial, Ct)).StartedAtUtc);
        if (linked)
            Assert.Equal(1, await db.ExamSessions.CountAsync(s => s.RosterLockedAtUtc == null, Ct));

        var fresh = await OfferedChoiceAsync(a, browser, newLanguage);
        var renewed = await ConfirmAsync(b, fresh);
        Assert.NotEqual(initial, renewed);
        var credential = await ExchangeAsync(a, browser);
        // A failed assertion must not print protected browser credentials.
        var existingSession = string.Equals(credential, browser, StringComparison.Ordinal);
        Assert.True(existingSession, "Re-exchange must reuse the protected session.");
        Assert.Equal(clock.NowUtc, await StartAsync(b, credential, renewed));
        Assert.Equal(clock.NowUtc, await StartAsync(a, credential, renewed));
        Assert.Equal([unchanged.Id, pending.Id], starts);
        Assert.Equal(2, await db.AuditEvents.CountAsync(e => e.Type == "RefTestStarted", Ct));
        Assert.Equal(3, await db.AuditEvents.CountAsync(e => e.Type == "RefTestPrivacyNoticeAccepted", Ct));
        Assert.False(await db.ExamSessions.AnyAsync(s => s.RosterLockedAtUtc == null, Ct));
        var proofs = await db.RefTestNoticeEvidence.AsNoTracking().ToDictionaryAsync(e => e.Id, Ct);
        Assert.Equal(2, proofs.Count);
        Assert.Equal(first.Id, proofs[bound].EditionId);
        Assert.Equal(originalLanguage, proofs[bound].Language);
        Assert.Equal(Now, proofs[bound].StartedAtUtc);
        Assert.Equal(staged.Id, proofs[renewed].EditionId);
        Assert.Equal(newLanguage, proofs[renewed].Language);
        Assert.Equal(clock.NowUtc, proofs[renewed].StartedAtUtc);
    }

    private static async Task<RefTest> SeedAsync(RefTestManagementContext db, bool linked, string name, bool running = false)
    {
        var created = Now.AddMinutes(-2);
        var title = RefTestTitle.Create(name);
        var schedule = new RefTestSchedule(InvitationMode.Disabled, null, created, Now.AddDays(1), "UTC");
        var policy = RefTestPublicationDefaults.Freeze(linked, created);
        var attempt = RefTest.Create(title.Id, "Synthetic", "Fixture", name + "@example.invalid",
            1, 30, ["q1"], false, false, now: created, schedule: schedule);
        db.AddRange(title, attempt);
        if (linked)
        {
            var request = Guid.NewGuid();
            var session = ExamSession.Create(request, name, title.Id, new ExamSessionSettings(
                1, 30, ExamQuestionSelection.SharedRandom, [], ["q1"], false, false, created, schedule,
                publicationPolicy: policy), created);
            var entry = session.AddEntry(request, Guid.NewGuid(), 1, created);
            entry.LinkAttempt(attempt, created);
            db.AddRange(session, entry, session.ConfirmSubmission(request, ExamSessionOperation.Create, [entry], created));
            if (running) session.LockRoster(created);
        }
        attempt.FreezePublication(policy);
        if (running)
        {
            attempt.AcceptPrivacyNotice("legacy", created);
            attempt.Start("legacy", created);
        }
        await db.SaveChangesAsync(Ct);
        return attempt;
    }

    private static Task<WebApplication> HostAsync(IDbContextFactory<RefTestManagementContext> factory,
        Clock clock, IDataProtectionProvider keys, List<Guid> starts, bool unavailable) =>
        StartApiTestServerAsync(factory, services =>
        {
            var disabled = FeatureCatalog.All.Aggregate(FeatureSelection.Defaults, (flags, entry) => flags.With(entry.Id, false));
            var access = unavailable ? FeatureCreationTests.Access(new UnavailableStore()) :
                FeatureCreationTests.Access(SettingsBaseline.Default.Values with { Features = disabled });
            services.AddSingleton(access);
            services.AddSingleton<ISettingsReader>(access);
            services.AddSingleton(Settings(new DateOnly(2030, 1, 1), unavailable ? "host-b" : "host-a"));
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(new RefTestExpirationConfiguration());
            services.AddSingleton<IRefTestSessionTokenService>(new RefTestSessionTokenService(keys, clock));
            services.AddScoped(_ => factory.CreateDbContext());
            services.AddScoped<IPrivacyNoticeAcceptanceUnitOfWork, EfPrivacyNoticeAcceptanceUnitOfWork>();
            services.AddScoped<IJobEnqueueService>(sp => new JobEnqueueService(
                sp.GetRequiredService<RefTestManagementContext>(), new RefTestInvitationTokenProtection(keys),
                NullLogger<JobEnqueueService>.Instance, clock));
            var notifications = DispatchProxy.Create<IRefTestSubscriptionService, ExamSessionFixture.ServiceProxy>();
            ((ExamSessionFixture.ServiceProxy)(object)notifications).Call = (method, args) =>
            {
                Assert.Equal(nameof(IRefTestSubscriptionService.PublishRefTestStartedAsync), method);
                starts.Add(Assert.IsType<Guid>(args[0]));
                return Task.CompletedTask;
            };
            services.AddSingleton(notifications);
        });

    private sealed class UnavailableStore : ISettingsStore
    {
        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) => throw new InvalidOperationException();
        public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    private static async Task<JsonElement> NoticeAsync(HttpClient client, string language, Guid? revision = null)
    {
        using var result = await ExecuteGraphQlWithVariablesAsync(client, """
            query($language: String!, $revision: String) {
              privacyNotice(language: $language, revision: $revision) {
                revision currentRevision superseded noticeVersion document { language consent updated }
              }
            }
            """, new { language, revision = revision?.ToString("D") }, Ct);
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty("privacyNotice").Clone();
    }

    private static async Task<Guid> ConfirmAsync(HttpClient client, object input) =>
        Guid.Parse((await MutationAsync(client, "acceptPrivacyNotice", input)).GetProperty("noticeReceiptId").GetString()!);

    private static async Task<string> ExchangeAsync(HttpClient client, string token)
    {
        var result = await MutationAsync(client, "createRefTestSession", new { token });
        var credential = result.GetProperty("sessionToken").GetString();
        Assert.True(RefTestSessionTokenService.HasSessionTokenFormat(credential));
        return credential!;
    }

    private static async Task<DateTime> StartAsync(HttpClient client, string token, Guid? noticeReceiptId = null)
    {
        var result = await MutationAsync(client, "startRefTest", new { token, noticeReceiptId });
        Assert.Equal("RUNNING", result.GetProperty("availability").GetString());
        return result.GetProperty("startedAt").GetDateTimeOffset().UtcDateTime;
    }

    private static async Task<JsonElement> MutationAsync(HttpClient client, string operation, object input, string? error = null)
    {
        var field = operation == "createRefTestSession" ? "participantSessionDto" : "participantRefTest";
        var projection = field == "participantSessionDto" ? "sessionToken" : "noticeReceiptId availability startedAt";
        using var result = await ExecuteGraphQlWithVariablesAsync(client, $$"""
            mutation($input: {{char.ToUpperInvariant(operation[0]) + operation[1..]}}Input!) {
              result: {{operation}}(input: $input) { {{field}} { {{projection}} } errors { __typename } }
            }
            """, new { input }, Ct);
        Assert.Empty(GraphQlErrors(result));
        var payload = result.RootElement.GetProperty("data").GetProperty("result");
        var view = payload.GetProperty(field);
        if (error == null)
            Assert.Equal(JsonValueKind.Object, view.ValueKind);
        else
        {
            Assert.Equal(JsonValueKind.Null, view.ValueKind);
            Assert.Equal(error, Assert.Single(payload.GetProperty("errors").EnumerateArray()).GetProperty("__typename").GetString());
        }
        return view.Clone();
    }
}
