using System.Data.Common;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Handball.Belgium.RefTestManagement.UnitTests.MailboxReviewUpgradeTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewRetentionTests
{
    private const string Address = "retention@example.invalid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTime Raised = new(2028, 2, 29, 11, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Due = new(2029, 2, 28, 11, 0, 0, DateTimeKind.Utc);

    private static MailboxReviewRequirement Marker(string email = Address) =>
        MailboxReviewRequirement.Raise(Key(email), MailboxReviewReason.Dispute, Raised);

    [Fact]
    public async Task AnniversaryCountsTheLiveLegacySourceWithoutRenewingOrUnlockingIt()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var marker = Marker();
        var title = RefTestTitle.Create("Fixture");
        var exam = RefTest.Create(title.Id, "Synthetic", "Entry", Address.ToUpperInvariant(),
            1, 15, ["q"], false, false, now: Raised);
        db.AddRange(marker, title, exam);
        db.Entry(exam).Property(e => e.EmailLookupKey).CurrentValue = null;
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var maintenance = new MailboxReviewMaintenance(Audited(database));
        Assert.Equal(new MailboxReviewSweep(0, 0, 0, 0), await maintenance.SweepAsync(Due.AddDays(-1), Ct));
        Assert.Equal(new MailboxReviewSweep(1, 0, 0, 0), await maintenance.SweepAsync(Due, Ct));
        Assert.Equal(new MailboxReviewSweep(0, 1, 0, 0), await maintenance.SweepAsync(Due.AddTicks(1), Ct));
        var decision = await MailboxReviewService.InspectAsync(db, Address, Ct);
        Assert.True(decision.RequiresReview);
        Assert.Equal(marker.Id, decision.RequirementId);
        var saved = await db.MailboxReviewRequirements.SingleAsync(Ct);
        Assert.Equal(Due, saved.ReviewDueAtUtc);
        Assert.Equal(1, saved.Version);
        Assert.False(await db.AuditEvents.AnyAsync(Ct));

        var reviewed = Due.AddDays(1);
        Assert.True(saved.Retain(reviewed));
        await db.SaveChangesAsync(Ct);
        Assert.Equal(new MailboxReviewSweep(0, 0, 0, 0), await maintenance.SweepAsync(reviewed, Ct));
        Assert.Equal(new MailboxReviewSweep(1, 0, 0, 0), await maintenance.SweepAsync(reviewed.AddMonths(12), Ct));
    }

    [Fact]
    public async Task EachUnresolvedObligationProtectsTheLookupEvenWithoutAnyRemainingContact()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var marker = Marker();
        var export = PersonalDataExportRequest.Create(Address, "export", "protected", Raised, Raised.AddHours(1));
        Assert.True(export.TryConfirm("export", Raised));
        Assert.True(export.HoldForReview(marker.Id, Raised));
        var challenge = PrivacyWithdrawalChallenge.Create(Address,
            PrivacyWithdrawalChallenge.HashNormalizedEmail(PrivacyWithdrawalChallenge.NormalizeEmail(Address)),
            "withdraw", "protected", Raised, Raised.AddHours(1), 1);
        Assert.True(challenge.TryConfirm("withdraw", Raised));
        challenge.HoldVerifiedRequest(marker.Id);
        var batch = PrivacyWithdrawalBatch.Create(Raised, 1);
        var target = PrivacyWithdrawalBatchTarget.Create(batch.Id, Guid.NewGuid());
        Assert.True(target.HoldForReview(marker.Id, Raised));
        db.AddRange(marker, export, challenge, batch, target);
        await db.SaveChangesAsync(Ct);
        var maintenance = new MailboxReviewMaintenance(Audited(database));
        var stillHeld = new MailboxReviewSweep(0, 1, 0, 0);
        var now = Due.AddDays(1);
        Assert.Equal(stillHeld, await maintenance.SweepAsync(now, Ct));
        Assert.True(export.MarkPrivatelyHandled(now));
        await db.SaveChangesAsync(Ct);
        Assert.Equal(stillHeld, await maintenance.SweepAsync(now, Ct));
        Assert.True(target.MarkPrivatelyHandled(now));
        await db.SaveChangesAsync(Ct);
        Assert.Equal(stillHeld, await maintenance.SweepAsync(now, Ct));
        Assert.True(challenge.MarkPrivatelyHandled(marker.Id));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        Assert.Equal(new MailboxReviewSweep(0, 0, 1, 0), await maintenance.SweepAsync(now, Ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.Equal("MailboxReviewCleared", (await db.AuditEvents.SingleAsync(Ct)).Type);
        Assert.NotNull((await db.PersonalDataExportRequests.SingleAsync(Ct)).PrivatelyHandledAtUtc);
        Assert.NotNull((await db.PrivacyWithdrawalBatchTargets.SingleAsync(Ct)).PrivatelyHandledAtUtc);
    }

    [Fact]
    public async Task PendingChallengesKeepTheMarkerOnlyUntilTheLastExpiryCommit()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var marker = Marker();
        var export = PersonalDataExportRequest.Create(Address, "export", "protected", Raised, Raised.AddHours(2));
        var withdrawal = PrivacyWithdrawalChallenge.Create(Address,
            PrivacyWithdrawalChallenge.HashNormalizedEmail(PrivacyWithdrawalChallenge.NormalizeEmail(Address)),
            "withdraw", "protected", Raised, Raised.AddHours(1), 1);
        db.AddRange(marker, export, withdrawal);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var factory = Audited(database);
        await using var cleanup = await factory.CreateDbContextAsync(Ct);
        Assert.Equal(1, await PrivacyWithdrawalCleanupService.ClearExpiredChallengesAsync(cleanup, Raised.AddHours(1), Ct));
        Assert.True(await db.MailboxReviewRequirements.AnyAsync(Ct));
        var exports = new EfPersonalDataExportRequestCleanup(cleanup);
        Assert.Equal(1, await exports.ClearExpiredChallengesAsync(Raised.AddHours(2), Ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewCleared", Ct));
    }

    [Fact]
    public async Task FailedCandidateRollsBackWithoutSkippingTheNextPageOrReusingAContext()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        const int count = 102; // Cross the 100-row page with equal deadlines and deletions.
        db.MailboxReviewRequirements.AddRange(Enumerable.Range(0, count).Select(i => Marker($"row{i}@example.invalid")));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var failure = new FailFirstPurge();
        var maintenance = new MailboxReviewMaintenance(Audited(database, failure));
        var result = await maintenance.SweepAsync(Due, Ct);
        Assert.Equal(new MailboxReviewSweep(0, 0, count - 1, 1), result);
        Assert.Equal(count, failure.Contexts.Count);
        Assert.Equal(failure.FailedId, await db.MailboxReviewRequirements.Select(m => m.Id).SingleAsync(Ct));
        Assert.Equal(count - 1, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewCleared", Ct));
        var restarted = new MailboxReviewMaintenance(Audited(database));
        Assert.Equal(new MailboxReviewSweep(0, 0, 1, 0), await restarted.SweepAsync(Due.AddDays(1), Ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.Equal(count, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewCleared", Ct));
    }

    [Fact]
    public async Task CompetingWorkerRechecksNewlyRetainedContactAndOnlyOneWorkerPurgesTheOrphan()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        var kept = Marker();
        var orphan = Marker("orphan@example.invalid");
        db.AddRange(kept, orphan);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        MailboxReviewSweep? other = null;
        var race = new BeforeFirstTransaction(async ct =>
        {
            var group = ParticipantGroup.Create("Fixture", Due);
            group.Add(1, ParticipantContact.Create("Synthetic", "Entry", Address), true, false, Due);
            db.ParticipantGroups.Add(group);
            await db.SaveChangesAsync(ct);
            other = await new MailboxReviewMaintenance(Audited(database)).SweepAsync(Due, ct);
        });
        var first = await new MailboxReviewMaintenance(Audited(database, race)).SweepAsync(Due, Ct);
        Assert.Equal(new MailboxReviewSweep(1, 0, 1, 0), other);
        Assert.Equal(new MailboxReviewSweep(1, 0, 0, 0), first);
        Assert.Equal(kept.Id, await db.MailboxReviewRequirements.Select(m => m.Id).SingleAsync(Ct));
        var cleared = await db.AuditEvents.SingleAsync(e => e.Type == "MailboxReviewCleared", Ct);
        Assert.Equal(orphan.Id.ToString(), cleared.StreamId);
        Assert.Equal("System", cleared.ActorName);
        Assert.Empty(cleared.ActorEmail);
    }

    private sealed class FailFirstPurge : SaveChangesInterceptor
    {
        internal HashSet<Guid> Contexts { get; } = [];
        internal Guid? FailedId { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            var deleted = db.ChangeTracker.Entries<MailboxReviewRequirement>()
                .SingleOrDefault(e => e.State == EntityState.Deleted);
            if (deleted is not null)
            {
                Contexts.Add(db.ContextId.InstanceId);
                if (FailedId is null)
                {
                    FailedId = deleted.Entity.Id;
                    throw new InvalidOperationException("Simulated cleanup interruption.");
                }
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class BeforeFirstTransaction(Func<CancellationToken, Task> action) : DbTransactionInterceptor
    {
        private bool _fired;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (!_fired)
            {
                _fired = true;
                await action(cancellationToken);
            }
            return result;
        }
    }
}
