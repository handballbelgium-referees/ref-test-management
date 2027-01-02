using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.PrivacyNoticeTestData;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PrivacyNoticeStartTests
{
    private static readonly DateTime Now = new DateTime(2028, 2, 1, 22, 56, 0, DateTimeKind.Utc).AddTicks(1234567);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<RefTest> SeedAsync(RefTestManagementContext db)
    {
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var title = RefTestTitle.Create("Fixture");
        var attempt = RefTest.Create(title.Id, "Synthetic", "Candidate", "candidate@example.invalid",
            1, 30, ["q1"], false, false, now: Now.AddMinutes(-1));
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Ct);
        return attempt;
    }

    [Fact]
    public async Task CredentialsAloneCannotStartAcrossRolloverAndTheNewChoiceOwnsTheTimer()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var clock = new Clock(Now);
        var first = await PublishAsync(db, Now);
        var next = Create(first.EffectiveDate.AddDays(1), "v2");
        await PrivacyNoticeArchive.PublishAsync(db, next, next.Digest, Ct, clock);
        var attempt = await SeedAsync(db);
        var link = attempt.GetIssuedToken();
        var receipt = await ConfirmAsync(db, attempt, Now, "fr");
        var credentials = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), clock);
        var session = await RefTestLifecycleMutations.CreateRefTestSessionAsync(link, db, credentials, Ct, clock);
        var factory = database.Factory();
        await using var second = await factory.CreateDbContextAsync(Ct);
        clock.NowUtc = next.EffectiveAtUtc;
        foreach (var token in new[] { link, session.SessionToken })
        {
            await Assert.ThrowsAsync<PrivacyNoticeChangedException>(() =>
                RefTestLifecycleMutations.CreateRefTestSessionAsync(token, second, credentials, Ct, clock));
            await Assert.ThrowsAsync<PrivacyNoticeChangedException>(() =>
                ExamSessionLifecycle.StartAsync(second, token, credentials, receipt, TimeSpan.FromDays(7), clock, Ct));
        }
        Assert.Null((await db.RefTests.AsNoTracking().SingleAsync(Ct)).StartedAt);
        var renewed = await ConfirmAsync(db, attempt, clock.NowUtc, "de");
        Assert.NotEqual(receipt, renewed);
        clock.NowUtc = clock.NowUtc.AddTicks(17);
        var start = await ExamSessionLifecycle.StartAsync(second, session.SessionToken, credentials, renewed,
            TimeSpan.FromDays(7), clock, Ct);
        Assert.True(start.Changed);
        var bound = await db.RefTestNoticeEvidence.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(renewed, bound.Id);
        Assert.Equal("de", bound.Language);
        Assert.Equal(start.Attempt.StartedAt, bound.StartedAtUtc);
    }

    [Fact]
    public async Task LaterAcknowledgementAfterReloadAndResetDoNotRewriteTheFirstStart()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var clock = new Clock(Now);
        var first = await PublishAsync(db, Now);
        var next = Create(first.EffectiveDate.AddDays(1), "v2");
        var later = await PrivacyNoticeArchive.PublishAsync(db, next, next.Digest, Ct, clock);
        var attempt = await SeedAsync(db);
        var token = attempt.GetIssuedToken();
        var receipt = await ConfirmAsync(db, attempt, Now, "nl");
        var credentials = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), clock);
        var start = await ExamSessionLifecycle.StartAsync(db, token, credentials, receipt, TimeSpan.FromDays(7), clock, Ct);
        clock.NowUtc = next.EffectiveAtUtc;
        db.ChangeTracker.Clear();
        var resume = await ExamSessionLifecycle.StartAsync(db, token, credentials, null, TimeSpan.FromDays(7), clock, Ct);
        Assert.False(resume.Changed);
        Assert.Equal(start.Attempt.StartedAt, resume.Attempt.StartedAt);
        var choice = new PrivacyNoticeChoice(attempt.Id, resume.Attempt.Version, later.Id, "v2", "en",
            NoticePurpose.Acknowledgement);
        var handler = new AcceptPrivacyNoticeHandler(new EfPrivacyNoticeAcceptanceUnitOfWork(db, credentials), clock);
        Assert.Null((await handler.HandleAsync(token, choice, Ct)).Receipt);
        var (acknowledged, id) = await handler.HandleAsync(token, choice, Ct);
        Assert.Null(id);
        Assert.Equal("v1", acknowledged.PrivacyNoticeVersion);
        acknowledged.SoftReset();
        await db.SaveChangesAsync(Ct);
        await Assert.ThrowsAsync<RefTestValidationException>(() =>
            ExamSessionLifecycle.StartAsync(db, token, credentials, receipt, TimeSpan.FromDays(7), clock, Ct));
        var all = await db.RefTestNoticeEvidence.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(2, all.Count);
        Assert.Equal(start.Attempt.StartedAt, all.Single(e => e.Id == receipt).StartedAtUtc);
        Assert.Single(all, e => e.Purpose == NoticePurpose.Acknowledgement);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task SaveDelayCannotBackdateAnExpiredStartOrCredential(bool deadline, bool accepting, bool rollover)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var clock = new Clock(Now);
        var edition = await PublishAsync(db, Now);
        var next = Create(edition.EffectiveDate.AddDays(1), "v2");
        if (rollover)
            await PrivacyNoticeArchive.PublishAsync(db, next, next.Digest, Ct, clock);
        var attempt = await SeedAsync(db);
        var credentials = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), clock);
        var token = deadline ? attempt.GetIssuedToken() : credentials.Create(attempt);
        var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
            new Delay(clock, deadline ? (rollover ? next.EffectiveAtUtc : Now.AddMinutes(2)) : Now.AddHours(12)));
        await using var context = await factory.CreateDbContextAsync(Ct);
        if (accepting)
        {
            var choice = new PrivacyNoticeChoice(attempt.Id, attempt.Version, edition.Id, "v1", "fr");
            var handler = new AcceptPrivacyNoticeHandler(new EfPrivacyNoticeAcceptanceUnitOfWork(context, credentials), clock);
            await Assert.ThrowsAsync<RefTestNotFoundException>(() => handler.HandleAsync(token, choice, Ct));
            Assert.Empty(await db.RefTestNoticeEvidence.AsNoTracking().ToListAsync(Ct));
        }
        else
        {
            var receipt = await ConfirmAsync(db, attempt, Now);
            Task<(RefTest Attempt, DateTime Now, bool Changed)> Start() =>
                ExamSessionLifecycle.StartAsync(context, token, credentials, receipt,
                    deadline ? TimeSpan.FromMinutes(2) : TimeSpan.FromDays(7), clock, Ct);
            if (deadline)
                Assert.Equal(RefTestStatus.Expired, (await Start()).Attempt.Status);
            else
                await Assert.ThrowsAsync<RefTestNotFoundException>(Start);
        }
        Assert.DoesNotContain(context.AuditEvents.Local, e => e.Type == "RefTestStarted");
        Assert.False(await context.AuditEvents.AnyAsync(e => e.Type == "RefTestStarted", Ct));
        Assert.False(await db.RefTestNoticeEvidence.AnyAsync(e => e.StartedAtUtc != null, Ct));
        Assert.Null((await db.RefTests.AsNoTracking().SingleAsync(Ct)).StartedAt);
    }

    private sealed class Delay(Clock clock, DateTime after) : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData data, int result,
            CancellationToken cancellationToken = default)
        {
            clock.NowUtc = after;
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task PublicErrorsDistinguishMissingChangedAndUnavailableOnlyAfterAccessValidation()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var attempt = await SeedAsync(database.Db);
        var token = attempt.GetIssuedToken();
        var clock = new Clock(Now);
        var factory = database.Factory();
        var protection = new EphemeralDataProtectionProvider();
        await using var host = await StartApiTestServerAsync(factory, services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddSingleton(new RefTestExpirationConfiguration());
            services.AddSingleton(new PrivacyConfiguration { NoticeVersion = "local" });
            services.AddSingleton<IRefTestSessionTokenService>(new RefTestSessionTokenService(protection, clock));
            services.AddScoped(_ => factory.CreateDbContext());
            services.AddScoped<IPrivacyNoticeAcceptanceUnitOfWork, EfPrivacyNoticeAcceptanceUnitOfWork>();
            services.AddScoped<IJobEnqueueService>(sp => new JobEnqueueService(
                sp.GetRequiredService<RefTestManagementContext>(), new RefTestInvitationTokenProtection(protection),
                NullLogger<JobEnqueueService>.Instance, clock));
        });
        using var client = host.GetTestClient();
        using var participant = await ExecuteGraphQlWithVariablesAsync(client, """
            query($token: String!) { refTestByToken(token: $token) {
              ... on ParticipantRefTest { id noticeOfferRevision noticeReceiptId }
            } }
            """, new { token }, Ct);
        Assert.Empty(GraphQlErrors(participant));
        var view = participant.RootElement.GetProperty("data").GetProperty("refTestByToken");
        Assert.Equal(JsonValueKind.Null, view.GetProperty("noticeReceiptId").ValueKind);
        var input = new
        {
            token, noticeVersion = "v1", noticeRevision = Guid.NewGuid().ToString("D"), noticeLanguage = "en",
            expectedAttemptId = view.GetProperty("id").GetString(),
            noticeOfferRevision = view.GetProperty("noticeOfferRevision").GetString()
        };
        async Task<string?> Error(object choice)
        {
            using var response = await ExecuteGraphQlWithVariablesAsync(client, """
                mutation($input: AcceptPrivacyNoticeInput!) {
                  acceptPrivacyNotice(input: $input) { participantRefTest { noticeReceiptId } errors { __typename } }
                }
                """, new { input = choice }, Ct);
            Assert.Empty(GraphQlErrors(response));
            var outcome = response.RootElement.GetProperty("data").GetProperty("acceptPrivacyNotice");
            Assert.Equal(JsonValueKind.Null, outcome.GetProperty("participantRefTest").ValueKind);
            return Assert.Single(outcome.GetProperty("errors").EnumerateArray()).GetProperty("__typename").GetString();
        }

        Assert.Equal("RefTestNotFoundError", await Error(input with { token = new string('0', token.Length) }));
        Assert.Equal("RefTestValidationError", await Error(new { token, noticeVersion = "v1" }));
        Assert.Equal("PrivacyNoticeUnavailableError", await Error(input));
        var edition = await PublishAsync(database.Db, Now);
        Assert.Equal("PrivacyNoticeChangedError", await Error(input));
        Assert.Equal("PrivacyNoticeChangedError", await Error(input with
        {
            noticeRevision = edition.Id.ToString("D"), noticeLanguage = "unsupported"
        }));
        Assert.False(await database.Db.RefTestNoticeEvidence.AnyAsync(Ct));
    }
}
