using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Handball.Belgium.RefTestManagement.Domain.ParticipantGroups.ParticipantGroupChange;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewEvidenceTests
{
    private static readonly ParticipantContact First = ParticipantContact.Create("First", "Fixture", "first@example.invalid");
    private static readonly ParticipantContact Second = ParticipantContact.Create("Second", "Fixture", First.MailboxKey);
    private static readonly ParticipantContact Namesake = ParticipantContact.Create("First", "Fixture", "other@example.invalid");

    [Fact]
    public async Task OnlyAnAcceptedSharedMailboxCreatesReviewAndRemovingOneMemberCannotClearIt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        var clock = new GroupStoreFixture(database);
        var store = clock.Store();
        var group = await store.CreateAsync("Fixture", ct);
        var original = new GroupRevision(group.Id, group.Version);
        group = await store.ChangeAsync(new(original, Added, Contact: First, StorageAuthorized: true), ct);
        group = await store.ChangeAsync(new(new(group.Id, group.Version), Added, Contact: Namesake,
            StorageAuthorized: true, ConfirmDistinct: true), ct);
        var current = new GroupRevision(group.Id, group.Version);
        var sharing = new ParticipantGroupCommand(current, Added, Contact: Second,
            StorageAuthorized: true, ConfirmDistinct: true);
        var stale = await Assert.ThrowsAsync<ParticipantGroupException>(() =>
            store.ChangeAsync(sharing with { Group = original }, ct));
        Assert.Equal("GROUP_STALE", stale.Code);
        var unconfirmed = await Assert.ThrowsAsync<ParticipantGroupException>(() =>
            store.ChangeAsync(sharing with { ConfirmDistinct = false }, ct));
        Assert.Equal("GROUP_CONFIRM_DISTINCT", unconfirmed.Code);
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(ct));

        var accessor = new HttpContextAccessor();
        try
        {
            accessor.HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([
                    new Claim(ClaimTypes.Name, "editor"), new Claim(ClaimTypes.Email, "editor@example.invalid")], "test"))
            };
            var factory = database.Factory(new AuditSaveChangesInterceptor(accessor, new AuditLogOptions()));
            group = await new EfParticipantGroupStore(factory, clock).ChangeAsync(sharing, ct);
        }
        finally
        {
            accessor.HttpContext = null;
        }
        Assert.True(await db.AuditEvents.AnyAsync(e => e.StreamId == group.Id.ToString() && e.ActorName == "editor", ct));
        var discovery = await db.AuditEvents.SingleAsync(e => e.Type == "MailboxReviewRaised", ct);
        Assert.Equal("System", discovery.ActorName);
        Assert.Empty(discovery.ActorEmail);
        var requirement = await db.MailboxReviewRequirements.AsNoTracking().SingleAsync(ct);
        Assert.Equal(MailboxReviewReason.ConfirmedSharing, requirement.Reason);
        Assert.False((await MailboxReviewService.InspectAsync(db, Namesake.Email, ct)).RequiresReview);
        var member = Assert.Single(group.Members, m => m.Contact == Second);
        clock.Now = clock.Now.AddDays(1);
        group = await store.ChangeAsync(new(new(group.Id, group.Version), Removed,
            Member: new(member.Id, member.Version)), ct);
        var remaining = await MailboxReviewService.InspectAsync(db, First.Email, ct);
        Assert.False(remaining.Conflict);
        Assert.Equal(requirement.Id, remaining.RequirementId);
        Assert.Equal(requirement.ReviewDueAtUtc, await db.MailboxReviewRequirements.Select(m => m.ReviewDueAtUtc)
            .SingleAsync(ct));
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "MailboxReviewRaised", ct));

        await store.ChangeAsync(new(new(group.Id, group.Version), Retired), ct);
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(ct));
    }

    [Theory]
    [InlineData(Corrected)]
    [InlineData(Retired)]
    [InlineData(Expired)]
    public async Task LegacyCrossGroupConflictIsCapturedBeforeAContactDisappears(ParticipantGroupChange change)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        var clock = new GroupStoreFixture(database);
        var earlier = change == Expired ? clock.Now.AddMonths(-12) : clock.Now;
        var one = ParticipantGroup.Create("First", clock.Now);
        one.Add(1, First, true, false, clock.Now);
        var two = ParticipantGroup.Create("Second", earlier);
        var member = two.Add(1, Second, true, false, earlier);
        // Simulate records that predate automatic capture. No challenge or prior inspection exists.
        db.AddRange(one, two);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        if (change == Expired)
        {
            var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
            Assert.Equal((1, 0), await new ParticipantGroupPrivacyService(factory, clock).ExpireAsync(ct));
        }
        else
        {
            await clock.Store().ChangeAsync(new(new(two.Id, two.Version), change,
                Member: change == Corrected ? new(member.Id, member.Version) : null,
                Contact: change == Corrected ? Namesake : null, StorageAuthorized: change == Corrected), ct);
        }
        var remaining = await MailboxReviewService.InspectAsync(db, First.Email, ct);
        Assert.True(remaining.HasRecords);
        Assert.False(remaining.Conflict);
        Assert.NotNull(remaining.RequirementId);
        Assert.Equal(MailboxReviewReason.ConflictingRecords, (await db.MailboxReviewRequirements.SingleAsync(ct)).Reason);
        var proposed = await MailboxReviewService.InspectAsync(db, Namesake.Email, ct);
        Assert.Equal(change == Corrected, proposed.HasRecords);
        Assert.False(proposed.RequiresReview);
    }

    [Fact]
    public async Task FailureAfterReviewSaveRollsBackTheMembershipRequirementAndAuditTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        var clock = new GroupStoreFixture(database);
        var store = clock.Store();
        var group = await store.CreateAsync("Fixture", ct);
        group = await store.ChangeAsync(new(new(group.Id, group.Version), Added, Contact: First,
            StorageAuthorized: true), ct);
        var revision = new GroupRevision(group.Id, group.Version);
        var sharing = new ParticipantGroupCommand(revision, Added, Contact: Second,
            StorageAuthorized: true, ConfirmDistinct: true);
        var before = await db.AuditEvents.CountAsync(ct);
        await Assert.ThrowsAsync<InterruptedWrite>(() => clock.Store(new InterruptAfterReviewSave()).ChangeAsync(sharing, ct));
        Assert.Equal(revision.Version, await db.ParticipantGroups.Select(g => g.Version).SingleAsync(ct));
        Assert.Equal(1, await db.ParticipantGroupMembers.CountAsync(ct));
        Assert.Equal(before, await db.AuditEvents.CountAsync(ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(ct));
        await store.ChangeAsync(sharing, ct);
        Assert.Equal(2, await db.ParticipantGroupMembers.CountAsync(ct));
        Assert.Equal(1, await db.MailboxReviewRequirements.CountAsync(ct));
    }

    private sealed class InterruptedWrite : Exception { }

    private sealed class InterruptAfterReviewSave : SaveChangesInterceptor
    {
        private bool _interrupted;

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            if (!_interrupted && db.ChangeTracker.Entries<MailboxReviewRequirement>().Any())
            {
                Assert.NotNull(db.Database.CurrentTransaction);
                _interrupted = true;
                throw new InterruptedWrite();
            }
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task OperatorErasureDiscardsRolledBackHoldsAndRechecksOnTheSameService()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        var clock = new GroupStoreFixture(database);
        var title = RefTestTitle.Create("Fixture");
        RefTest Exam(ParticipantContact person) => RefTest.Create(title.Id, person.FirstName, person.LastName,
            person.Email, 1, 15, ["q"], false, false, now: clock.Now);
        var first = Exam(First);
        var second = Exam(Second);
        var batch = PrivacyWithdrawalBatch.Create(clock.Now, 1);
        var target = PrivacyWithdrawalBatchTarget.Create(batch.Id, second.Id, PrivacyWithdrawalAuthority.Mailbox);
        var audit = new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions());
        var factory = database.Factory(audit);
        await using (var seed = await factory.CreateDbContextAsync(ct))
        {
            seed.AddRange(title, first, second, batch, target);
            await seed.SaveChangesAsync(ct);
        }
        await using var writer = await database.Factory(audit, new InterruptAfterReviewSave()).CreateDbContextAsync(ct);
        var erasure = new RefTestPrivacyErasureService(writer, clock);
        var attempt = await writer.RefTests.SingleAsync(t => t.Id == first.Id, ct);
        await Assert.ThrowsAsync<InterruptedWrite>(() => erasure.EraseAsync(attempt, ErasureInitiator.Operator, ct));
        Assert.Empty(writer.ChangeTracker.Entries<MailboxReviewRequirement>());
        Assert.Empty(writer.ChangeTracker.Entries<PrivacyWithdrawalBatchTarget>());
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(ct));
        Assert.False(await db.PrivacyWithdrawalBatchTargets.AnyAsync(t => t.HeldAtUtc != null, ct));
        Assert.False(await db.RefTests.AnyAsync(t => t.IsAnonymized, ct));
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == "MailboxReviewRaised", ct));

        var retry = await writer.RefTests.SingleAsync(t => t.Id == first.Id, ct);
        await erasure.EraseAsync(retry, ErasureInitiator.Operator, ct);
        var remaining = await MailboxReviewService.InspectAsync(db, First.Email, ct);
        Assert.True(remaining.HasRecords);
        Assert.False(remaining.Conflict);
        Assert.NotNull(remaining.RequirementId);
        Assert.Equal(1, await db.RefTests.CountAsync(t => t.IsAnonymized, ct));
        var held = await db.PrivacyWithdrawalBatchTargets.SingleAsync(ct);
        Assert.Equal(remaining.RequirementId, held.MailboxReviewRequirementId);
        Assert.True(held.MarkPrivatelyHandled(clock.Now.AddMinutes(1)));
        await db.SaveChangesAsync(ct);
        await using var final = await factory.CreateDbContextAsync(ct);
        clock.Now = clock.Now.AddMinutes(2);
        var last = await final.RefTests.SingleAsync(t => t.Id == second.Id, ct);
        await new RefTestPrivacyErasureService(final, clock).EraseAsync(last, ErasureInitiator.Operator, ct);
        Assert.Equal(2, await db.RefTests.CountAsync(t => t.IsAnonymized, ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(ct));
    }
}
