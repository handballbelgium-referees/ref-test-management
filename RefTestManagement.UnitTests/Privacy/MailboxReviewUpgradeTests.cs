using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewUpgradeTests
{
    private const string Previous = "AddParticipantGroups";
    private const string Completion = "MailboxReviewReconciled";
    private const string Address = "upgrade@example.invalid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTime Now = new(2028, 2, 29, 11, 0, 0, DateTimeKind.Utc);

    internal static IDbContextFactory<RefTestManagementContext> Audited(TemplateDatabase database,
        params IInterceptor[] interceptors) =>
        database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
            .. interceptors]);

    internal static byte[] Key(string email) => TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(email));

    internal static ExamSessionEntry AddRetry(RefTestManagementContext db, string email, DateTime now)
    {
        var title = RefTestTitle.Create(Guid.NewGuid().ToString("N"));
        var session = ExamSession.Create(Guid.NewGuid(), "Fixture", title.Id,
            new ExamSessionSettings(1, 15, ExamQuestionSelection.SharedRandom, [], ["q"], false, false, null), now);
        var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, now);
        entry.RecordFailure(ExamEntryFailure.Invitation, "retry-fixture", Key(email), now);
        var receipt = session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [entry], now);
        db.AddRange(title, session, entry, receipt);
        return entry;
    }

    [Fact]
    public async Task InitialProviderSchemaCanUpgradeEvenBeforeTheAuditEventsTableExists()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, "Initial");
        await using var services = new ServiceCollection().AddSingleton(Audited(database)).BuildServiceProvider();
        await services.MigrateRefTestManagementDatabase(Ct);
        await services.EnsureMailboxReviewReadyAsync(Ct);
        Assert.Single(await database.Db.AuditEvents.Where(e => e.Type == Completion).ToListAsync(Ct));
    }

    [Fact]
    public async Task SplitAndCombinedStartupRequireCurrentSchemaAndAnIdempotentCompletionEvenWhenEmpty()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, Previous);
        await using var services = new ServiceCollection().AddSingleton(Audited(database)).BuildServiceProvider();
        await Assert.ThrowsAsync<InvalidOperationException>(() => services.EnsureMailboxReviewReadyAsync(Ct));
        await database.Db.Database.MigrateAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => services.EnsureMailboxReviewReadyAsync(Ct));
        await services.MigrateRefTestManagementDatabase(Ct);
        await services.EnsureMailboxReviewReadyAsync(Ct);
        await services.MigrateRefTestManagementDatabase(Ct);
        await services.EnsureMailboxReviewReadyAsync(Ct);

        var db = database.Db;
        var completion = await db.AuditEvents.AsNoTracking().SingleAsync(e => e.Type == Completion, Ct);
        Assert.Equal("mailbox-review-initialization", completion.StreamId);
        Assert.Equal(1, completion.Version);
        Assert.Equal("System", completion.ActorName);
        Assert.Empty(completion.ActorEmail);
        Assert.Null(completion.Data);
        Assert.Null(completion.Headers);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        // A restored completion record cannot make an older schema safe.
        await db.GetService<IMigrator>().MigrateAsync(Previous, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => services.EnsureMailboxReviewReadyAsync(Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => services.MigrateRefTestManagementDatabase(Ct));
    }

    [Fact]
    public async Task PopulatedMigrationRecognizesNormalizedLegacyConflictsAndRetiresOnlyAffectedDelivery()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, Previous);
        var db = database.Db;
        var group = ParticipantGroup.Create("Legacy", Now);
        group.Add(1, ParticipantContact.Create("Other", "Entry", Address), true, false, Now);
        var title = RefTestTitle.Create("Fixture");
        var legacy = RefTest.Create(title.Id, "Synthetic", "Entry", Address.ToUpperInvariant(),
            1, 15, ["q"], false, false, now: Now);
        var other = RefTest.Create(title.Id, "Synthetic", "Entry", "unrelated@example.invalid",
            1, 15, ["q"], false, false, now: Now);
        db.AddRange(title, group, legacy, other);
        db.Entry(legacy).Property(t => t.EmailLookupKey).CurrentValue = null;
        db.Entry(other).Property(t => t.EmailLookupKey).CurrentValue = null;
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await db.Database.MigrateAsync(Ct);

        // Legacy deliveries have no review link. Their original job must be disarmed
        // even if an old queue entry is processed immediately after the restart.
        var export = PersonalDataExportRequest.Create(Address, "fixture", "protected", Now, Now.AddHours(1));
        Assert.True(export.TryConfirm("fixture", Now.AddMinutes(1)));
        var delivery = PersonalDataExportDeliveryTests.DeliveryJob(export.Id);
        delivery.MarkAsProcessing(TimeSpan.FromMinutes(10), Now);
        var independent = PersonalDataExportRequest.Create(other.Email, "other", "protected", Now, Now.AddHours(1));
        Assert.True(independent.TryConfirm("other", Now.AddMinutes(1)));
        var unaffected = PersonalDataExportDeliveryTests.DeliveryJob(independent.Id);
        var challenge = PrivacyWithdrawalChallenge.Create(Address,
            PrivacyWithdrawalChallenge.HashNormalizedEmail(PrivacyWithdrawalChallenge.NormalizeEmail(Address)),
            "withdraw", "protected", Now, Now.AddHours(1), 1);
        db.AddRange(export, delivery, challenge, independent, unaffected);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        await using var migration = await Audited(database).CreateDbContextAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MailboxReviewMaintenance.EnsureReadyAsync(migration, Ct));
        await MailboxReviewMaintenance.ReconcileAsync(migration, Now.AddMinutes(2), Ct);
        await MailboxReviewMaintenance.EnsureReadyAsync(migration, Ct);
        await MailboxReviewMaintenance.ReconcileAsync(migration, Now.AddDays(1), Ct);
        var marker = await db.MailboxReviewRequirements.SingleAsync(Ct);
        Assert.Equal(Key(Address), marker.EmailLookupKey);
        Assert.Equal(MailboxReviewReason.ConflictingRecords, marker.Reason);
        Assert.Equal(Now.AddMinutes(2).AddMonths(12), marker.ReviewDueAtUtc);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == Completion, Ct));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "PersonalDataExportFollowUpRequired", Ct));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewRaised", Ct));
        var held = await db.PersonalDataExportRequests.SingleAsync(r => r.Id == export.Id, Ct);
        Assert.Equal(marker.Id, held.MailboxReviewRequirementId);
        Assert.NotNull(held.VerifiedAt);
        Assert.Empty(held.Email);
        var retired = await db.PrivacyWithdrawalChallenges.SingleAsync(Ct);
        Assert.Empty(retired.Email);
        Assert.Null(retired.ProtectedDeliveryKey);
        Assert.Null(retired.KeyHash);
        var staleJob = await db.Jobs.SingleAsync(j => j.Id == delivery.Id, Ct);
        Assert.Equal(JobStatus.Cancelled, staleJob.Status);
        Assert.Empty(staleJob.Payload);
        Assert.Equal(JobStatus.Pending, (await db.Jobs.SingleAsync(j => j.Id == unaffected.Id, Ct)).Status);
        Assert.Null((await db.PersonalDataExportRequests.SingleAsync(r => r.Id == independent.Id, Ct)).HeldAtUtc);
    }

    [Fact]
    public async Task InterruptedReconciliationCannotPassReadinessAndRestartDoesNotReclassifyDirectAuthority()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var title = RefTestTitle.Create("Fixture");
        var first = RefTest.Create(title.Id, "Synthetic", "Entry", Address, 1, 15, ["q"], false, false, now: Now);
        var second = RefTest.Create(title.Id, "Synthetic", "Entry", Address, 1, 15, ["q"], false, false, now: Now);
        var batch = PrivacyWithdrawalBatch.Create(Now, 2);
        var legacy = PrivacyWithdrawalBatchTarget.Create(batch.Id, first.Id);
        var authorized = PrivacyWithdrawalBatchTarget.Create(batch.Id, second.Id, PrivacyWithdrawalAuthority.SingleExam);
        db.AddRange(title, first, second, batch, legacy, authorized);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var interruption = new InterruptCompletion();
        await using (var broken = await Audited(database, interruption).CreateDbContextAsync(Ct))
            await Assert.ThrowsAsync<InvalidOperationException>(() => MailboxReviewMaintenance.ReconcileAsync(broken, Now, Ct));
        Assert.True(interruption.Reached);
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == Completion, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => MailboxReviewMaintenance.EnsureReadyAsync(db, Ct));

        await using var retry = await Audited(database).CreateDbContextAsync(Ct);
        await MailboxReviewMaintenance.ReconcileAsync(retry, Now.AddMinutes(1), Ct);
        await MailboxReviewMaintenance.EnsureReadyAsync(retry, Ct);
        var marker = await db.MailboxReviewRequirements.SingleAsync(Ct);
        var held = await db.PrivacyWithdrawalBatchTargets.SingleAsync(t => t.Id == legacy.Id, Ct);
        Assert.Equal(PrivacyWithdrawalAuthority.UnknownLegacy, held.Authority);
        Assert.Equal(marker.Id, held.MailboxReviewRequirementId);
        Assert.NotNull(held.HeldAtUtc);
        Assert.Equal(0, held.AttemptCount);
        var direct = await db.PrivacyWithdrawalBatchTargets.SingleAsync(t => t.Id == authorized.Id, Ct);
        Assert.Equal(PrivacyWithdrawalAuthority.SingleExam, direct.Authority);
        Assert.Null(direct.HeldAtUtc);
        Assert.Null(direct.MailboxReviewRequirementId);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == Completion, Ct));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewRaised", Ct));
    }

    [Fact]
    public async Task LegacyRetriesWithOtherEvidenceRequireAssistanceButAnUncontestedRetryStaysUsable()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, Previous);
        var db = database.Db;
        const string mixed = "mixed@example.invalid";
        const string repeated = "repeated@example.invalid";
        var single = AddRetry(db, Address, Now);
        AddRetry(db, repeated, Now);
        AddRetry(db, repeated, Now);
        AddRetry(db, mixed, Now);
        var title = RefTestTitle.Create("Fixture");
        db.AddRange(title, RefTest.Create(title.Id, "Synthetic", "Entry", mixed, 1, 15, ["q"], false, false, now: Now));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await db.Database.MigrateAsync(Ct);
        await using var upgrade = await Audited(database).CreateDbContextAsync(Ct);
        await MailboxReviewMaintenance.ReconcileAsync(upgrade, Now.AddHours(1), Ct);
        await MailboxReviewMaintenance.EnsureReadyAsync(upgrade, Ct);
        Assert.False((await MailboxReviewService.InspectAsync(db, Address, Ct)).RequiresReview);
        Assert.True((await MailboxReviewService.InspectAsync(db, mixed, Ct)).RequiresReview);
        Assert.True((await MailboxReviewService.InspectAsync(db, repeated, Ct)).RequiresReview);
        Assert.Equal(2, await db.MailboxReviewRequirements.CountAsync(Ct));
        var retained = await db.ExamSessionEntries.SingleAsync(e => e.Id == single.Id, Ct);
        Assert.Equal(single.RetryExpiresAtUtc, retained.RetryExpiresAtUtc);
        Assert.NotNull(retained.ProtectedMatch);
    }

    [Fact]
    public async Task MissingLegacyRetryLookupBlocksStartupWithoutDiscardingTheUnresolvedEntry()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, Previous);
        var db = database.Db;
        var retry = AddRetry(db, Address, Now);
        db.Entry(retry).Property(e => e.EmailLookupKey).CurrentValue = null;
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await db.Database.MigrateAsync(Ct);
        await using var upgrade = await Audited(database).CreateDbContextAsync(Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => MailboxReviewMaintenance.ReconcileAsync(upgrade, Now, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => MailboxReviewMaintenance.EnsureReadyAsync(db, Ct));
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == Completion, Ct));
        Assert.NotNull((await db.ExamSessionEntries.SingleAsync(Ct)).ProtectedMatch);
    }

    private sealed class InterruptCompletion : SaveChangesInterceptor
    {
        internal bool Reached { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<AuditEvent>()
                .Any(e => e.State == EntityState.Added && e.Entity.Type == Completion))
            {
                Reached = true;
                throw new InvalidOperationException("Simulated interruption before recording completion.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
