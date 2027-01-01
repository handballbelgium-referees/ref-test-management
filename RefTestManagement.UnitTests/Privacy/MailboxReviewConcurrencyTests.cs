using System.Data;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.UnitTests.MailboxReviewDecisionTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewConcurrencyTests
{
    private const string Address = "fixture@example.invalid";
    private static readonly DateTime Now = new(2028, 2, 29, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task DiscoveryInterruptsOnlyAffectedWorkAndRollsBackWithTheOwningChange()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var seed = database.Db;
        var title = RefTestTitle.Create("Fixture");
        RefTest Exam(string firstName) =>
            RefTest.Create(title.Id, firstName, "Marker", Address, 1, 15, ["q"], false, false, now: Now);
        var first = Exam("Synthetic");
        var second = Exam("Different");
        var third = Exam("Other");
        var batch = PrivacyWithdrawalBatch.Create(Now, 3);
        var mailbox = PrivacyWithdrawalBatchTarget.Create(batch.Id, first.Id, PrivacyWithdrawalAuthority.Mailbox);
        var legacy = PrivacyWithdrawalBatchTarget.Create(batch.Id, second.Id);
        var direct = PrivacyWithdrawalBatchTarget.Create(batch.Id, third.Id, PrivacyWithdrawalAuthority.SingleExam);
        var hash = PrivacyWithdrawalChallenge.HashNormalizedEmail(PrivacyWithdrawalChallenge.NormalizeEmail(Address));
        var withdrawal = PrivacyWithdrawalChallenge.Create(Address, hash, "withdraw", "protected", Now, Now.AddHours(1), 3);
        var verified = PersonalDataExportRequest.Create(Address, "verified", "protected", Now, Now.AddHours(1));
        Assert.True(verified.TryConfirm("verified", Now.AddMinutes(1)));
        var pending = PersonalDataExportRequest.Create(Address, "pending", "protected", Now, Now.AddHours(1));
        var other = PersonalDataExportRequest.Create("other@example.invalid", "other", "protected", Now, Now.AddHours(1));
        var unrelatedJob = Job.Create(JobType.PersonalDataExportChallengeEmail,
            JsonSerializer.Serialize(new PersonalDataExportChallengeEmailPayload(other.Id)), now: Now);
        seed.AddRange(title, first, second, third, batch, mailbox, legacy, direct, withdrawal, verified, pending,
            other, unrelatedJob,
            Job.Create(JobType.PersonalDataExportChallengeEmail,
                JsonSerializer.Serialize(new PersonalDataExportChallengeEmailPayload(pending.Id)), now: Now),
            Job.Create(JobType.PersonalDataExportDeliveryEmail,
                JsonSerializer.Serialize(new PersonalDataExportDeliveryEmailPayload(verified.Id)), now: Now),
            Job.Create(JobType.PrivacyWithdrawalChallengeEmail,
                JsonSerializer.Serialize(new PrivacyWithdrawalChallengeEmailPayload(withdrawal.Id)), now: Now));
        seed.Entry(second).Property(t => t.EmailLookupKey).CurrentValue = null;
        await seed.SaveChangesAsync(ct);
        seed.ChangeTracker.Clear();

        var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
        var observed = Now.AddMinutes(2);
        await using (var write = await factory.CreateDbContextAsync(ct))
        {
            await write.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                await using var tx = await write.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var decision = await MailboxReviewService.StageAsync(write, Address, observed, ct);
                Assert.True(decision.Conflict);
                Assert.NotNull(decision.RequirementId);
                Assert.False(await write.MailboxReviewRequirements.AnyAsync(ct));
                await write.SaveChangesAsync(ct);
                Assert.Equal(2, await write.PrivacyWithdrawalBatchTargets.CountAsync(t => t.HeldAtUtc != null, ct));
                Assert.Equal(3, await write.Jobs.CountAsync(j => j.Status == JobStatus.Cancelled, ct));
                await tx.RollbackAsync(ct);
            });
        }

        Assert.False(await seed.MailboxReviewRequirements.AnyAsync(ct));
        Assert.False(await seed.AuditEvents.AnyAsync(e => e.Type == "MailboxReviewRaised", ct));
        Assert.False(await seed.PrivacyWithdrawalBatchTargets.AnyAsync(t => t.HeldAtUtc != null, ct));
        Assert.False(await seed.PersonalDataExportRequests.AnyAsync(r => r.HeldAtUtc != null, ct));
        Assert.True(await seed.Jobs.AllAsync(j => j.Status == JobStatus.Pending, ct));
        Assert.True((await seed.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(ct)).CanDeliverAt(observed));

        await using var retry = await factory.CreateDbContextAsync(ct);
        await CommitAsync(retry, async () =>
        {
            var decision = await MailboxReviewService.StageAsync(retry, Address, observed, ct);
            Assert.True(decision.RequiresReview);
        }, ct);
        var requirement = await seed.MailboxReviewRequirements.SingleAsync(ct);
        var targets = await seed.PrivacyWithdrawalBatchTargets.ToListAsync(ct);
        Assert.All(targets.Where(t => t.Id != direct.Id), t =>
        {
            Assert.Equal(requirement.Id, t.MailboxReviewRequirementId);
            Assert.Equal(observed, t.HeldAtUtc);
            Assert.False(t.TryStartAttempt(observed));
        });
        Assert.True(Assert.Single(targets, t => t.Id == direct.Id).TryStartAttempt(observed));
        var exports = await seed.PersonalDataExportRequests.ToListAsync(ct);
        var held = Assert.Single(exports, r => r.Id == verified.Id);
        Assert.Equal(requirement.Id, held.MailboxReviewRequirementId);
        Assert.Equal(observed, held.HeldAtUtc);
        Assert.Empty(held.Email);
        Assert.False(held.TryStartPersonalDataExportDelivery(observed, TimeSpan.FromMinutes(1), true));
        var cancelled = Assert.Single(exports, r => r.Id == pending.Id);
        Assert.Null(cancelled.MailboxReviewRequirementId);
        Assert.Null(cancelled.ProtectedDeliveryKey);
        Assert.False(cancelled.TryConfirm("pending", observed));
        Assert.False((await seed.PrivacyWithdrawalChallenges.SingleAsync(ct)).TryConfirm("withdraw", observed));
        Assert.True(Assert.Single(exports, r => r.Id == other.Id).CanDeliverAt(observed));
        Assert.Equal(unrelatedJob.Id, (await seed.Jobs.SingleAsync(j => j.Status == JobStatus.Pending, ct)).Id);
        Assert.Equal(3, await seed.Jobs.CountAsync(j => j.Status == JobStatus.Cancelled, ct));
    }

    [Fact]
    public async Task LosingAnAbsentRowRaceCannotResurrectAnOldKeyOrPostponeTheReview()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var seed = database.Db;
        var group = ParticipantGroup.Create("Fixture", Now);
        var contact = ParticipantContact.Create("Synthetic", "Marker", Address);
        group.Add(1, contact, true, false, Now);
        var request = PersonalDataExportRequest.Create(Address, "fixture", "protected", Now, Now.AddHours(1));
        seed.AddRange(group, request);
        await seed.SaveChangesAsync(ct);
        seed.ChangeTracker.Clear();

        var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
        await using var stale = await factory.CreateDbContextAsync(ct);
        await using var winner = await factory.CreateDbContextAsync(ct);
        // Pause after selection, before either save. Do not start a second writer inside a SQLite transaction.
        Assert.False((await MailboxReviewService.InspectAsync(stale, Address, ct)).RequiresReview);
        var selected = await stale.PersonalDataExportRequests.SingleAsync(ct);
        Assert.True(selected.TryConfirm("fixture", Now.AddMinutes(1)));
        var competing = MailboxReviewRequirement.Raise(TokenService.HashBytes(contact.MailboxKey),
            MailboxReviewReason.Dispute, Now);
        await CommitAsync(winner, async () =>
        {
            var raised = await MailboxReviewService.StageAsync(winner, Address, Now, ct, MailboxReviewReason.Dispute);
            var repeated = await MailboxReviewService.StageAsync(winner, contact.MailboxKey, Now, ct,
                MailboxReviewReason.Dispute);
            Assert.NotNull(raised.RequirementId);
            Assert.Equal(raised.RequirementId, repeated.RequirementId);
        }, ct);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync(ct));
        stale.ChangeTracker.Clear();
        stale.MailboxReviewRequirements.Add(competing);
        await Assert.ThrowsAsync<DbUpdateException>(() => stale.SaveChangesAsync(ct));
        stale.ChangeTracker.Clear();
        var later = Now.AddMonths(13);
        await CommitAsync(stale, async () =>
        {
            var again = await MailboxReviewService.StageAsync(stale, Address, later, ct, MailboxReviewReason.Dispute);
            Assert.True(again.RequiresReview);
            Assert.False(again.Conflict);
        }, ct);
        var retained = await seed.MailboxReviewRequirements.SingleAsync(ct);
        Assert.NotEqual(competing.Id, retained.Id);
        Assert.Equal(Now.AddMonths(12), retained.ReviewDueAtUtc);
        Assert.True(retained.IsDue(later));
        Assert.Equal(1, await seed.AuditEvents.CountAsync(e => e.Type == "MailboxReviewRaised", ct));
        var retired = await seed.PersonalDataExportRequests.SingleAsync(ct);
        Assert.Null(retired.VerifiedAt);
        Assert.Null(retired.KeyHash);
        Assert.False(retired.TryConfirm("fixture", Now.AddMinutes(2)));
    }
}
