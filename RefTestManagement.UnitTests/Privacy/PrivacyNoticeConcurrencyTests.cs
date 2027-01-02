using System.Data.Common;
using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PrivacyNoticeConcurrencyTests : IAsyncLifetime
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTime Now = new(2031, 2, 1, 22, 59, 0, DateTimeKind.Utc);
    private readonly PrivacyNoticeTestData.Clock _clock = new(Now);
    private readonly List<DateTime> _notifications = [];
    private readonly IRefTestSubscriptionService _subscriptions =
        DispatchProxy.Create<IRefTestSubscriptionService, ExamSessionFixture.ServiceProxy>();
    private TemplateDatabase _database = null!;
    private RefTestSessionTokenService _tokens = null!;
    private PrivacyNoticeChoice _offer = null!;
    private string _invitation = null!;
    private DateTime _boundary;

    public async ValueTask InitializeAsync()
    {
        _database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = _database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var first = await PrivacyNoticeTestData.EnsurePublishedAsync(db, Now);
        var next = PrivacyNoticeTestData.Create(new DateOnly(2031, 2, 2), "v2");
        _boundary = (await PrivacyNoticeArchive.PublishAsync(db, next, next.Digest, Ct, _clock)).EffectiveAtUtc;
        Assert.Equal(Now.AddMinutes(1), _boundary);

        var title = RefTestTitle.Create("Notice race");
        var request = Guid.NewGuid();
        var schedule = new RefTestSchedule(InvitationMode.Disabled, null, Now, Now.AddDays(1), "UTC");
        var policy = RefTestPublicationDefaults.Freeze(true, Now);
        var session = ExamSession.Create(request, "Fixture", title.Id, new ExamSessionSettings(
            1, 30, ExamQuestionSelection.SharedRandom, [], ["q1"], false, false, Now, schedule,
            publicationPolicy: policy), Now);
        var entry = session.AddEntry(request, Guid.NewGuid(), 1, Now);
        var attempt = RefTest.Create(title.Id, "Synthetic", "Fixture", "race@example.invalid",
            1, 30, ["q1"], false, false, now: Now, schedule: schedule);
        entry.LinkAttempt(attempt, Now);
        attempt.FreezePublication(policy);
        db.AddRange(title, attempt, session, entry, session.ConfirmSubmission(request, ExamSessionOperation.Create, [entry], Now));
        await db.SaveChangesAsync(Ct);
        _offer = new PrivacyNoticeChoice(attempt.Id, attempt.Version, first.Id, first.NoticeVersion, "nl");
        _invitation = attempt.GetIssuedToken();
        _tokens = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), _clock);
        ((ExamSessionFixture.ServiceProxy)(object)_subscriptions).Call = (method, args) =>
        {
            Assert.Equal(nameof(IRefTestSubscriptionService.PublishRefTestStartedAsync), method);
            _notifications.Add(Assert.IsType<DateTime>(args[2]));
            return Task.CompletedTask;
        };
        db.ChangeTracker.Clear();
    }

    public ValueTask DisposeAsync() => _database.DisposeAsync();

    private RefTestManagementContext Writer(params IInterceptor[] hooks) =>
        _database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()), .. hooks])
            .CreateDbContext();

    private async Task<Guid> AcceptAsync(RefTestManagementContext db, PrivacyNoticeChoice choice)
    {
        var handler = new AcceptPrivacyNoticeHandler(new EfPrivacyNoticeAcceptanceUnitOfWork(db, _tokens), _clock);
        var result = await handler.HandleAsync(_invitation, choice, Ct);
        return Assert.IsType<Guid>(result.Receipt);
    }

    private async Task<DateTime?> StartAsync(RefTestManagementContext db, Guid receipt) =>
        (await RefTestLifecycleMutations.StartRefTestAsync(_invitation, db, new RefTestExpirationConfiguration(),
            _tokens, _subscriptions, Ct, _clock, receipt)).StartedAt;

    [Theory]
    [InlineData("nl", false)]
    [InlineData("fr", false)]
    [InlineData("nl", true)]
    public async Task ConfirmationRaceRechecksTheWinningChoiceAndCurrentEdition(string language, bool crossBoundary)
    {
        Guid winner = default;
        var race = new BeforeWrite(async () =>
        {
            await using var other = Writer();
            _clock.NowUtc = Now.AddSeconds(1);
            winner = await AcceptAsync(other, _offer);
            _clock.NowUtc = crossBoundary ? _boundary : Now.AddSeconds(2);
        });
        await using var stale = Writer(race);
        var submitted = _offer with { Language = language };
        if (crossBoundary || language != _offer.Language)
            await Assert.ThrowsAsync<PrivacyNoticeChangedException>(() => AcceptAsync(stale, submitted));
        else
            Assert.True(await AcceptAsync(stale, submitted) == winner);

        Assert.Equal(1, race.Calls);
        var db = _database.Db;
        var row = await db.RefTests.SingleAsync(Ct);
        var proof = await db.RefTestNoticeEvidence.SingleAsync(Ct);
        Assert.True(winner == proof.Id);
        Assert.Equal(_offer.Language, proof.Language);
        Assert.Equal(_offer.EditionId, proof.EditionId);
        Assert.Equal(_offer.OfferedRevision + 1, row.Version);
        Assert.Equal(Now.AddSeconds(1), proof.AcceptedAtUtc);
        Assert.Equal(proof.AcceptedAtUtc, row.PrivacyNoticeAcceptedAt);
        Assert.Null(proof.StartedAtUtc);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "RefTestPrivacyNoticeAccepted", Ct));
        await AssertNoStartAsync();
    }

    [Fact]
    public async Task TwoStartsReturnOneWinningTimerRosterLockAndNotification()
    {
        await using var first = Writer();
        var receipt = await AcceptAsync(first, _offer);
        var winner = Now.AddSeconds(1);
        var race = new BeforeWrite(async () =>
        {
            await using var other = Writer();
            _clock.NowUtc = winner;
            Assert.Equal(winner, await StartAsync(other, receipt));
            _clock.NowUtc = _boundary; // The loser must reconcile the start even after the edition changes.
        });
        await using var stale = Writer(race);
        Assert.Equal(winner, await StartAsync(stale, receipt));
        Assert.Equal(1, race.Calls);
        Assert.Equal(winner, Assert.Single(_notifications));
        var db = _database.Db;
        Assert.Equal(winner, (await db.RefTests.SingleAsync(Ct)).StartedAt);
        Assert.Equal(winner, (await db.RefTestNoticeEvidence.SingleAsync(Ct)).StartedAtUtc);
        var session = await db.ExamSessions.SingleAsync(Ct);
        Assert.Equal(winner, session.RosterLockedAtUtc);
        Assert.Equal(2, session.PublicationRevision);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "RefTestStarted", Ct));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "ExamSessionRosterLocked", Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RolloverAfterSaveRollsBackTheAttemptProofAndAudit(bool start)
    {
        await using var seed = Writer();
        var receipt = start ? await AcceptAsync(seed, _offer) : Guid.Empty;
        var change = new AfterSave(() => _clock.NowUtc = _boundary);
        await using var stale = Writer(change);
        if (start)
            await Assert.ThrowsAsync<PrivacyNoticeChangedException>(() => StartAsync(stale, receipt));
        else
            await Assert.ThrowsAsync<PrivacyNoticeChangedException>(() => AcceptAsync(stale, _offer));

        Assert.Equal(1, change.Calls);
        Assert.False(stale.ChangeTracker.HasChanges());
        Assert.Empty(stale.RefTestNoticeEvidence.Local);
        Assert.Empty(stale.RefTests.Local);
        Assert.Empty(stale.ExamSessions.Local);
        var db = _database.Db;
        var row = await db.RefTests.SingleAsync(Ct);
        Assert.Equal(_offer.OfferedRevision + (start ? 1 : 0), row.Version);
        Assert.Equal(start ? Now : (DateTime?)null, row.PrivacyNoticeAcceptedAt);
        Assert.Equal(start ? "v1" : null, row.PrivacyNoticeVersion);
        Assert.Equal(start ? 1 : 0, await db.RefTestNoticeEvidence.CountAsync(Ct));
        Assert.Equal(start ? 1 : 0, await db.AuditEvents.CountAsync(e => e.Type == "RefTestPrivacyNoticeAccepted", Ct));
        await AssertNoStartAsync();
    }

    [Fact]
    public async Task StartRetryAfterACompetingWriteRechecksTheEdition()
    {
        await using var seed = Writer();
        var receipt = await AcceptAsync(seed, _offer);
        var race = new BeforeWrite(async () =>
        {
            await using var other = Writer();
            var attempt = await other.RefTests.SingleAsync(Ct);
            attempt.SendInvitation(Now);
            await other.SaveChangesAsync(Ct);
            _clock.NowUtc = _boundary;
        });
        await using var stale = Writer(race);
        await Assert.ThrowsAsync<PrivacyNoticeChangedException>(() => StartAsync(stale, receipt));
        Assert.Equal(1, race.Calls);
        var db = _database.Db;
        Assert.Equal(Now, (await db.RefTests.SingleAsync(Ct)).InvitationSentAt);
        Assert.Equal(1, await db.RefTestNoticeEvidence.CountAsync(Ct));
        await AssertNoStartAsync();
    }

    private async Task AssertNoStartAsync()
    {
        var db = _database.Db;
        var row = await db.RefTests.SingleAsync(Ct);
        Assert.Equal(RefTestStatus.Pending, row.Status);
        Assert.Null(row.StartedAt);
        var session = await db.ExamSessions.SingleAsync(Ct);
        Assert.Null(session.RosterLockedAtUtc);
        Assert.Equal(1, session.PublicationRevision);
        Assert.False(await db.RefTestNoticeEvidence.AnyAsync(e => e.StartedAtUtc != null, Ct));
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == "RefTestStarted" || e.Type == "ExamSessionRosterLocked", Ct));
        Assert.Empty(_notifications);
    }

    // Interleave after the candidate is staged, before SQLite could block the independent writer.
    private sealed class BeforeWrite(Func<Task> compete) : DbTransactionInterceptor
    {
        public int Calls { get; private set; }

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (++Calls == 1) await compete();
            return result;
        }
    }

    private sealed class AfterSave(Action change) : SaveChangesInterceptor
    {
        public int Calls { get; private set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Assert.NotNull(eventData.Context!.Database.CurrentTransaction);
            Calls++;
            change();
            return ValueTask.FromResult(result);
        }
    }
}
