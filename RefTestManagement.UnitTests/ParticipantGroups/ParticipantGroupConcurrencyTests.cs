using System.Data.Common;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Handball.Belgium.RefTestManagement.Domain.ParticipantGroups.ParticipantGroupChange;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupConcurrencyTests
{
    private sealed class LostAcknowledgement : SaveChangesInterceptor
    {
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default) => throw new DbUpdateException("Lost acknowledgement.");
    }

    [Fact]
    public async Task ACommitWithALostAcknowledgementCannotBeReportedAsARejectedEditOrReplayed()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var fixture = new GroupStoreFixture(database);
        var group = await fixture.Store().CreateAsync("Before", ct);
        var store = fixture.Store(new LostAcknowledgement());
        var failure = await Assert.ThrowsAsync<ParticipantGroupException>(() =>
            store.ChangeAsync(new(new(group.Id, group.Version), Renamed, "After"), ct));
        Assert.Equal("GROUP_OUTCOME_UNKNOWN", failure.Code);
        var current = await database.Db.ParticipantGroups.AsNoTracking().SingleAsync(ct);
        Assert.Equal("After", current.Name);
        Assert.Equal(2, current.Version);
        Assert.Equal(2, await database.Db.AuditEvents.CountAsync(ct));
    }

    // Both contexts have read the original revision. Commit the competing transaction after
    // the loser's audit entry has been staged, before its first SQL write takes a lock.
    private sealed class BeforeWrite(Func<CancellationToken, Task> competingWrite) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await competingWrite(cancellationToken);
            return result;
        }
    }

    // Changes which invalidate mail run inside a serializable transaction. Interleave
    // after reading the reviewed revision but before SQLite acquires its writer lock.
    private sealed class BeforeCleanupTransaction(Func<CancellationToken, Task> competingWrite) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            await competingWrite(cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task SimultaneousCreatesAndRenamesRespectNormalizedUniqueActiveNames()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var fixture = new GroupStoreFixture(database);
        var winner = fixture.Store();
        var create = fixture.Store(new BeforeWrite(token => winner.CreateAsync("Été", token)));
        var duplicate = await Assert.ThrowsAsync<ParticipantGroupException>(() =>
            create.CreateAsync(" e\u0301te\u0301 ", ct));
        Assert.Equal("GROUP_NAME_TAKEN", duplicate.Code);
        var first = await database.Db.ParticipantGroups.AsNoTracking().SingleAsync(ct);
        Assert.Equal("Été", first.Name);
        Assert.Equal(1, await database.Db.AuditEvents.CountAsync(ct));

        // Even accent-insensitive database collations must allow this distinct active name.
        var second = await winner.CreateAsync("Ete", ct);
        var rename = fixture.Store(new BeforeWrite(token =>
            winner.ChangeAsync(new(new(first.Id, first.Version), Renamed, "Final"), token)));
        var conflict = await Assert.ThrowsAsync<ParticipantGroupException>(() =>
            rename.ChangeAsync(new(new(second.Id, second.Version), Renamed, " FINAL "), ct));
        Assert.Equal("GROUP_NAME_TAKEN", conflict.Code);
        Assert.Equal(first.Id, Assert.Single((await winner.ListAsync("final", 0, 20, ct)).Items).Id);
        var unchanged = await database.Db.ParticipantGroups.AsNoTracking().SingleAsync(g => g.Id == second.Id, ct);
        Assert.Equal("Ete", unchanged.Name);
        Assert.Equal(1, unchanged.Version);
        Assert.Equal(2, await database.Db.ParticipantGroups.CountAsync(ct));
        Assert.Equal(3, await database.Db.AuditEvents.CountAsync(ct));
    }

    [Theory]
    [InlineData(Added, Added)]
    [InlineData(Corrected, Corrected)]
    [InlineData(Corrected, Removed)]
    [InlineData(Removed, Corrected)]
    [InlineData(Corrected, Retired)]
    [InlineData(Retired, Corrected)]
    public async Task OnlyTheWinningChangeAndItsAuditSurviveConcurrentMemberWrites(
        ParticipantGroupChange committed, ParticipantGroupChange rejected)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var fixture = new GroupStoreFixture(database);
        var winner = fixture.Store();
        var group = await winner.CreateAsync("Contested group", ct);
        var initial = ParticipantContact.Create("Initial", "Entry", "initial@example.invalid");
        var accepted = ParticipantContact.Create("First", "Entry", "first@example.invalid");
        var alternative = ParticipantContact.Create("Second", "Entry", "second@example.invalid");
        MemberRevision? member = null;
        if (committed != Added)
        {
            group = await winner.ChangeAsync(new(new(group.Id, group.Version), Added,
                Contact: initial, StorageAuthorized: true), ct);
            var row = Assert.Single(group.Members);
            member = new(row.Id, row.Version);
        }
        var revision = new GroupRevision(group.Id, group.Version);
        ParticipantGroupCommand Command(ParticipantGroupChange change, ParticipantContact contact) => change switch
        {
            Retired => new(revision, Retired),
            Removed => new(revision, Removed, Member: member),
            _ => new(revision, change, Member: member, Contact: contact, StorageAuthorized: true)
        };
        Task Compete(CancellationToken token) => winner.ChangeAsync(Command(committed, accepted), token);
        var loser = rejected == Added
            ? fixture.Store(new BeforeWrite(Compete))
            : fixture.Store(new BeforeCleanupTransaction(Compete));
        var attempt = Command(rejected, rejected == Added ? accepted : alternative);
        var conflict = await Assert.ThrowsAsync<ParticipantGroupException>(() => loser.ChangeAsync(attempt, ct));
        Assert.Equal("GROUP_STALE", conflict.Code);
        var retry = await Assert.ThrowsAsync<ParticipantGroupException>(() => winner.ChangeAsync(attempt, ct));
        Assert.Equal("GROUP_STALE", retry.Code);

        var stored = await database.Db.ParticipantGroups.AsNoTracking().SingleAsync(ct);
        Assert.Equal(revision.Version + 1, stored.Version);
        Assert.Equal(committed == Retired, stored.RetiredAtUtc.HasValue);
        if (committed is Removed or Retired)
            Assert.False(await database.Db.ParticipantGroupMembers.AnyAsync(ct));
        else
        {
            var saved = await database.Db.ParticipantGroupMembers.AsNoTracking().SingleAsync(ct);
            Assert.Equal(accepted, saved.Contact);
            Assert.Equal(committed == Added ? 1 : 2, saved.Version);
            Assert.Equal(stored.Id, saved.GroupId);
        }
        var history = await database.Db.AuditEvents.OrderBy(e => e.Version).Select(e => e.Type).ToArrayAsync(ct);
        Assert.Equal(stored.Version, history.LongLength);
        Assert.Equal("ParticipantGroupCreated", history[0]);
        Assert.Equal("ParticipantGroupAdded", history[1]);
        Assert.Equal($"ParticipantGroup{committed}", history[^1]);
        Assert.False(await database.Db.Jobs.AnyAsync(ct));
    }
}
