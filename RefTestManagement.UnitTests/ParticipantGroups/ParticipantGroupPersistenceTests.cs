using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using static Handball.Belgium.RefTestManagement.Domain.ParticipantGroups.ParticipantGroupChange;

namespace Handball.Belgium.RefTestManagement.UnitTests;

internal sealed class GroupStoreFixture(TemplateDatabase database) : TimeProvider
{
    internal DateTime Now { get; set; } = new DateTime(2028, 2, 29, 12, 0, 0, DateTimeKind.Utc).AddTicks(123);
    public override DateTimeOffset GetUtcNow() => new(Now);

    internal EfParticipantGroupStore Store(params IInterceptor[] interceptors) =>
        new(database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
            .. interceptors]), this);
}

public sealed class ParticipantGroupPersistenceTests
{
    private static GroupRevision Revision(ParticipantGroup group) => new(group.Id, group.Version);

    [Fact]
    public async Task ContactsAndUtcTicksRoundTripAndExpiryFiltersBothPagesBeforeCleanup()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var clock = new GroupStoreFixture(database);
        var store = clock.Store();
        var start = clock.Now;
        var group = await store.CreateAsync(new string('É', 98) + "\U00010400", ct);
        var contact = ParticipantContact.Create(new string('é', 256), "D'Art  Van", "part@example.invalid");
        group = await store.ChangeAsync(new(Revision(group), Added, Contact: contact, StorageAuthorized: true), ct);
        var first = Assert.Single((await clock.Store().MembersAsync(Revision(group), 0, 10, ct)).Items);
        Assert.Equal(contact.FirstName, first.FirstName);
        Assert.Equal(contact.LastName, first.LastName);
        Assert.Equal(contact.Email, first.Email);
        Assert.Equal(1, first.Version);
        Assert.Equal(start, first.ConfirmedAtUtc);
        Assert.Equal(start.AddMonths(12), first.ExpiresAtUtc);
        Assert.Equal(DateTimeKind.Utc, first.ConfirmedAtUtc.Kind);
        Assert.Equal(DateTimeKind.Utc, first.ExpiresAtUtc.Kind);

        clock.Now = start.AddTicks(1);
        var next = ParticipantContact.Create("Second", "Entry", "other@example.invalid");
        group = await store.ChangeAsync(new(Revision(group), Added, Contact: next, StorageAuthorized: true), ct);
        var persisted = await database.Db.ParticipantGroups.AsNoTracking().SingleAsync(ct);
        Assert.Equal(group.Name, persisted.Name);
        Assert.Equal(start, persisted.CreatedAtUtc);
        Assert.Equal(clock.Now, persisted.UpdatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, persisted.CreatedAtUtc.Kind);
        Assert.Equal(DateTimeKind.Utc, persisted.UpdatedAtUtc.Kind);
        var revision = Revision(group);
        clock.Now = first.ExpiresAtUtc.AddTicks(-1);
        var leading = await store.MembersAsync(revision, 0, 1, ct);
        var trailing = await store.MembersAsync(revision, 1, 1, ct);
        Assert.True(leading.HasMore);
        Assert.False(trailing.HasMore);
        Assert.Equal([Assert.Single(leading.Items).Id, Assert.Single(trailing.Items).Id],
            (await store.MembersAsync(revision, 0, 2, ct)).Items.Select(m => m.Id));
        Assert.Equal(2, Assert.Single((await store.ListAsync(null, 0, 1, ct)).Items).Count);
        clock.Now = first.ExpiresAtUtc;
        var current = await store.MembersAsync(revision, 0, 1, ct);
        Assert.False(current.HasMore);
        Assert.Equal(next.Email, Assert.Single(current.Items).Email);
        Assert.Equal(1, Assert.Single((await store.ListAsync(null, 0, 1, ct)).Items).Count);
        clock.Now = clock.Now.AddTicks(1);
        Assert.Empty((await store.MembersAsync(revision, 0, 1, ct)).Items);
        Assert.Equal(0, Assert.Single((await store.ListAsync(null, 0, 1, ct)).Items).Count);
        Assert.Equal(2, await database.Db.ParticipantGroupMembers.CountAsync(ct));
        Assert.Equal(3, await database.Db.AuditEvents.CountAsync(ct));
    }

    [Fact]
    public async Task EditsAreLocalAndRetirementErasesContactsAndReleasesTheName()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var clock = new GroupStoreFixture(database);
        var store = clock.Store();
        var contact = ParticipantContact.Create("First", "Entry", "PART@example.invalid");
        var correction = ParticipantContact.Create("First", "Entry", "part+tag@example.invalid");
        var one = await store.CreateAsync("Group A", ct);
        var two = await store.CreateAsync("Group B", ct);
        one = await store.ChangeAsync(new(Revision(one), Added, Contact: contact, StorageAuthorized: true), ct);
        two = await store.ChangeAsync(new(Revision(two), Added, Contact: contact, StorageAuthorized: true), ct);
        var member = Assert.Single((await store.MembersAsync(Revision(one), 0, 1, ct)).Items);
        var original = new MemberRevision(member.Id, member.Version);
        var other = Assert.Single((await store.MembersAsync(Revision(two), 0, 1, ct)).Items);
        var stale = Revision(one);
        clock.Now = clock.Now.AddDays(1);
        one = await store.ChangeAsync(new(stale, Corrected, Member: original, Contact: correction,
            StorageAuthorized: true), ct);
        Assert.Equal("GROUP_STALE", (await Assert.ThrowsAsync<ParticipantGroupException>(() =>
            store.MembersAsync(stale, 0, 1, ct))).Code);
        foreach (var invalid in new[] { original, new MemberRevision(other.Id, other.Version) })
            Assert.Equal("GROUP_STALE", (await Assert.ThrowsAsync<ParticipantGroupException>(() =>
                store.ChangeAsync(new(Revision(one), Removed, Member: invalid), ct))).Code);
        var key = (await database.Db.ParticipantGroupMembers.AsNoTracking().SingleAsync(m => m.Id == other.Id, ct))
            .EmailLookupKey;
        Assert.Equal(other.Id, await database.Db.ParticipantGroupMembers
            .Where(m => m.EmailLookupKey == key).Select(m => m.Id).SingleAsync(ct));
        var edited = Assert.Single((await store.MembersAsync(Revision(one), 0, 1, ct)).Items);
        Assert.Equal(2, edited.Version);
        Assert.Equal(correction.Email, edited.Email);
        Assert.Equal(clock.Now, edited.ConfirmedAtUtc);
        clock.Now = clock.Now.AddDays(1);
        var current = new MemberRevision(edited.Id, edited.Version);
        var noOp = await store.ChangeAsync(new(Revision(one), Corrected, Member: current, Contact: correction,
            StorageAuthorized: true), ct);
        Assert.Equal(one.Version, noOp.Version);
        Assert.Equal(edited, Assert.Single((await store.MembersAsync(Revision(one), 0, 1, ct)).Items));
        one = await store.ChangeAsync(new(Revision(one), Renewed, Member: current, StorageAuthorized: true), ct);
        var renewed = Assert.Single((await store.MembersAsync(Revision(one), 0, 1, ct)).Items);
        Assert.Equal(3, renewed.Version);
        Assert.Equal(clock.Now.AddMonths(12), renewed.ExpiresAtUtc);
        one = await store.ChangeAsync(new(Revision(one), Retired), ct);
        Assert.Equal("GROUP_STALE", (await Assert.ThrowsAsync<ParticipantGroupException>(() =>
            store.MembersAsync(Revision(one), 0, 1, ct))).Code);
        var retired = await database.Db.ParticipantGroups.AsNoTracking().SingleAsync(g => g.Id == one.Id, ct);
        Assert.Empty(retired.Name);
        Assert.Empty(retired.SearchName);
        Assert.Equal(clock.Now, retired.RetiredAtUtc);
        Assert.Equal(DateTimeKind.Utc, retired.RetiredAtUtc!.Value.Kind);
        Assert.Empty((await store.ListAsync("Group A", 0, 10, ct)).Items);
        Assert.NotEqual(one.Id, (await store.CreateAsync(" GROUP a ", ct)).Id);
        Assert.Equal(other, Assert.Single((await store.MembersAsync(Revision(two), 0, 1, ct)).Items));
        Assert.Equal(other.Id, await database.Db.ParticipantGroupMembers.Select(m => m.Id).SingleAsync(ct));
        Assert.Equal(8, await database.Db.AuditEvents.CountAsync(ct));
        Assert.False(await database.Db.RefTests.AnyAsync(ct));
        Assert.False(await database.Db.ExamSessions.AnyAsync(ct));
        Assert.False(await database.Db.Jobs.AnyAsync(ct));
    }

    [Fact]
    public async Task SearchAndPagingAreBoundedLiteralAndCancellable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var store = new GroupStoreFixture(database).Store();
        var third = await store.CreateAsync("Team C", ct);
        var first = await store.CreateAsync("Team A", ct);
        var second = await store.CreateAsync("Team B", ct);
        var literal = await store.CreateAsync("Été %_[", ct);
        foreach (var filter in new[] { "%", "_", "[", "e\u0301te\u0301" })
            Assert.Equal(literal.Id, Assert.Single((await store.ListAsync(filter, 0, 20, ct)).Items).Id);
        var page = await store.ListAsync(" tEaM ", 0, 2, ct);
        Assert.True(page.HasMore);
        Assert.Equal([first.Id, second.Id], page.Items.Select(item => item.Id));
        var tail = await store.ListAsync("TEAM", 2, 2, ct);
        Assert.False(tail.HasMore);
        Assert.Equal(third.Id, Assert.Single(tail.Items).Id);

        foreach (var (offset, limit) in new[] { (-1, 1), (int.MaxValue, 1), (0, 0), (0, 51) })
        {
            Assert.Equal("GROUP_INVALID", (await Assert.ThrowsAsync<ParticipantGroupException>(() =>
                store.ListAsync(null, offset, limit, ct))).Code);
            Assert.Equal("GROUP_INVALID", (await Assert.ThrowsAsync<ParticipantGroupException>(() =>
                store.MembersAsync(Revision(first), offset, limit, ct))).Code);
        }
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.ListAsync(null, 0, 1, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.MembersAsync(Revision(first), 0, 1, cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.CreateAsync("Cancelled", cancelled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.ChangeAsync(new(Revision(first), Retired), cancelled.Token));
        Assert.Equal(4, await database.Db.AuditEvents.CountAsync(ct));
        Assert.Equal(4, await database.Db.ParticipantGroups.CountAsync(g => g.RetiredAtUtc == null, ct));
    }
}
