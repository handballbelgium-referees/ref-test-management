using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupAuditTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ParticipantContact Contact =
        ParticipantContact.Create("MarkerGiven", "MarkerFamily", "marker@example.invalid");

    [Fact]
    public async Task OnlyTheGroupWritesAnEventAndNeitherAuditNorCommandLogsExposeContacts()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var accessor = new HttpContextAccessor();
        var group = ParticipantGroup.Create("MarkerGroup", Now);
        var markers = new List<string> { "Marker", group.NameKey, Contact.MailboxKey };
        var commands = 0;
        var leaked = false;
        bool ContainsMarker(string value) =>
            markers.Any(marker => value.Contains(marker, StringComparison.OrdinalIgnoreCase));

        var options = new DbContextOptionsBuilder<RefTestManagementContext>(database.Options)
            .AddInterceptors(new AuditSaveChangesInterceptor(accessor, new AuditLogOptions()))
            .LogTo(message =>
            {
                // Inspect diagnostics in memory. A failed assertion must not print SQL or values.
                commands++;
                leaked |= ContainsMarker(message);
            }, [DbLoggerCategory.Database.Command.Name], LogLevel.Information).Options;
        await using var db = new RefTestManagementContext(options);
        if (database.Db.Database.IsSqlite())
            db.Database.SetDbConnection(database.Db.Database.GetDbConnection());

        ParticipantGroupMember Add(ParticipantContact contact, DateTime now, bool distinct = false)
        {
            var member = group.Add(group.Version, contact, true, distinct, now);
            markers.Add(member.Id.ToString());
            markers.Add(Convert.ToHexString(member.EmailLookupKey));
            markers.Add(Convert.ToBase64String(member.EmailLookupKey));
            return member;
        }

        try
        {
            accessor.HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "editor")], "test"))
            };
            db.ParticipantGroups.Add(group);
            await db.SaveChangesAsync(ct);
            group.Rename(1, "MarkerRenamed", Now);
            markers.Add(group.NameKey);
            await db.SaveChangesAsync(ct);
            var first = Add(Contact, Now);
            await db.SaveChangesAsync(ct);
            group.Correct(3, first.Id, 1, Contact, true, false, Now);
            group.Rename(3, group.Name, Now);
            Assert.Equal(0, await db.SaveChangesAsync(ct));
            var correction = ParticipantContact.Create("MarkerEdited", "MarkerFamily", "marker2@example.invalid");
            group.Correct(3, first.Id, 1, correction, true, false, Now);
            await db.SaveChangesAsync(ct);
            group.Renew(4, first.Id, 2, true, Now.AddDays(1));
            await db.SaveChangesAsync(ct);
            group.Remove(5, first.Id, 3, Now.AddDays(2));
            await db.SaveChangesAsync(ct);
            Add(Contact, Now.AddDays(3));
            await db.SaveChangesAsync(ct);
            Add(ParticipantContact.Create("MarkerShared", "MarkerFamily", Contact.Email), Now.AddDays(3), true);
            await db.SaveChangesAsync(ct);
            accessor.HttpContext = null;
            Assert.Equal(2, group.Withdraw(Contact.MailboxKey, Now.AddDays(4)));
            await db.SaveChangesAsync(ct);
            var due = Add(Contact, Now.AddDays(5));
            await db.SaveChangesAsync(ct);
            Assert.True(group.Expire(due.Id, due.Version, due.ExpiresAtUtc));
            await db.SaveChangesAsync(ct);
            Add(Contact, due.ExpiresAtUtc);
            await db.SaveChangesAsync(ct);
            group.Retire(12, due.ExpiresAtUtc);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            accessor.HttpContext = null;
        }

        Assert.True(commands > 0);
        Assert.False(leaked);
        Assert.False(await database.Db.ParticipantGroupMembers.AnyAsync(ct));
        var events = await database.Db.AuditEvents.OrderBy(e => e.Version).ToArrayAsync(ct);
        (string Reason, int Count)[] expected =
        [
            ("Created", 0), ("Renamed", 0), ("Added", 1), ("Corrected", 1), ("Renewed", 1), ("Removed", 1),
            ("Added", 1), ("Added", 1), ("Withdrawn", 2), ("Added", 1), ("Expired", 1), ("Added", 1), ("Retired", 1)
        ];
        Assert.Equal(expected.Length, events.Length);
        for (var i = 0; i < events.Length; i++)
        {
            var entry = events[i];
            Assert.False(ContainsMarker(JsonSerializer.Serialize(entry)));
            Assert.Equal(group.Id.ToString(), entry.StreamId);
            Assert.Equal(i + 1, entry.Version);
            Assert.Equal(i < 8 ? "editor" : "System", entry.ActorName);
            Assert.Equal("ParticipantGroup" + expected[i].Reason, entry.Type);
            Assert.NotNull(entry.Data);
            using var document = JsonDocument.Parse(entry.Data);
            var data = document.RootElement;
            Assert.Equal(["count", "groupId", "reason", "revision"], data.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal(group.Id, data.GetProperty("groupId").GetGuid());
            Assert.Equal(entry.Version, data.GetProperty("revision").GetInt64());
            Assert.Equal(expected[i].Reason, data.GetProperty("reason").GetString());
            Assert.Equal(expected[i].Count, data.GetProperty("count").GetInt32());
        }
    }

    [Fact]
    public async Task AuditConstraintFailureRollsBackMemberDeletionAndGroupRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var audit = new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions());
        var group = ParticipantGroup.Create("MarkerGroup", Now);
        var member = group.Add(1, Contact, true, false, Now);
        await using (var seed = await database.Factory(audit).CreateDbContextAsync(ct))
        {
            seed.ParticipantGroups.Add(group);
            await seed.SaveChangesAsync(ct);
        }

        await using (var write = await database.Factory(audit, new DuplicateRevision()).CreateDbContextAsync(ct))
        {
            var tracked = await write.ParticipantGroups.Include(g => g.Members).SingleAsync(ct);
            tracked.Remove(2, member.Id, 1, Now.AddDays(1));
            await Assert.ThrowsAsync<DbUpdateException>(() => write.SaveChangesAsync(ct));
        }

        var stored = await database.Db.ParticipantGroups.AsNoTracking().Include(g => g.Members).SingleAsync(ct);
        Assert.Equal(2, stored.Version);
        Assert.Equal(member.Id, Assert.Single(stored.Members).Id);
        Assert.Equal(2, await database.Db.AuditEvents.CountAsync(ct));
    }

    private sealed class DuplicateRevision : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            // Violate the real stream/version constraint inside the same save as the member deletion.
            var audit = Assert.Single(eventData.Context!.ChangeTracker.Entries<AuditEvent>());
            audit.Property(e => e.Version).CurrentValue = 1;
            return ValueTask.FromResult(result);
        }
    }
}
