using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ParticipantGroupApiHost;
using Groups = Handball.Belgium.RefTestManagement.Security.Permissions.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupQueryTests
{
    [Fact]
    public async Task PrivatePagesFilterBeforeCountingAndExposeOnlyTheSelectedGroupAtItsReviewedRevision()
    {
        await using var host = await StartAsync();
        var now = host.Clock.Now;
        var first = ParticipantGroup.Create("Team A", now.AddMonths(-13));
        first.Add(1, ParticipantContact.Create("Expired", "Fixture", "expired@example.invalid"),
            true, false, first.CreatedAtUtc);
        first.Add(2, ParticipantContact.Create("One", "Fixture", "one@example.invalid"), true, false, now);
        first.Add(3, ParticipantContact.Create("Two", "Fixture", "two@example.invalid"), true, false, now);
        var second = ParticipantGroup.Create("Team B", now);
        second.Add(1, ParticipantContact.Create("Other", "Team", "unrelated@example.invalid"), true, false, now);
        var retired = ParticipantGroup.Create("Team Z", now);
        retired.Retire(1, now);
        var db = host.Database.Db;
        db.AddRange(first, second, retired, ParticipantGroup.Create("Unrelated", now));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        const string purpose = "STANDALONE";
        string[] creator = [Groups.View, Permissions.RefTests.Create];
        using var list = await host.CallAsync(ListQuery, new { purpose, search = " teaM ", limit = 1 }, creator);
        var summary = Assert.Single(Items(list));
        Assert.Equal(first.Id, summary.GetProperty("id").GetGuid());
        Assert.Equal("Team A", summary.GetProperty("name").GetString());
        Assert.Equal("4", summary.GetProperty("version").GetString());
        Assert.Equal(2, summary.GetProperty("count").GetInt32());
        Assert.True(list.RootElement.GetProperty("data").GetProperty("page").GetProperty("hasMore").GetBoolean());
        Assert.DoesNotContain("@example.invalid", list.RootElement.GetRawText());
        using var tail = await host.CallAsync(ListQuery, new { purpose, search = "team", offset = 1, limit = 1 }, creator);
        Assert.Equal(second.Id, Assert.Single(Items(tail)).GetProperty("id").GetGuid());
        Assert.False(tail.RootElement.GetProperty("data").GetProperty("page").GetProperty("hasMore").GetBoolean());

        var addresses = new List<string>();
        for (var offset = 0; offset < 2; offset++)
        {
            using var page = await host.CallAsync(MembersQuery,
                new { purpose, groupId = first.Id, expectedVersion = "4", offset, limit = 1 }, creator);
            var member = Assert.Single(Items(page));
            Assert.Equal("1", member.GetProperty("version").GetString());
            Assert.Equal("Fixture", member.GetProperty("lastName").GetString());
            Assert.Equal(JsonValueKind.String, member.GetProperty("confirmedAtUtc").ValueKind);
            Assert.Equal(JsonValueKind.String, member.GetProperty("expiresAtUtc").ValueKind);
            addresses.Add(member.GetProperty("mailbox").GetString()!);
            Assert.Equal(offset == 0, page.RootElement.GetProperty("data").GetProperty("page")
                .GetProperty("hasMore").GetBoolean());
        }
        Assert.Equal(["one@example.invalid", "two@example.invalid"], addresses.Order());
        using var change = await host.WriteAsync("renameParticipantGroup",
            new { groupId = first.Id, expectedVersion = "4", name = "Reviewed again" }, Groups.All);
        Assert.Null(Receipt(change).GetProperty("errorCode").GetString());
        foreach (var groupId in new[] { first.Id, retired.Id, Guid.NewGuid() })
        {
            using var stale = await host.CallAsync(MembersQuery, new { purpose, groupId, expectedVersion = "4", offset = 1 }, creator);
            Assert.Equal("GROUP_STALE", Error(stale));
            AssertPrivate(stale);
        }
    }

    [Fact]
    public async Task MissingPurposeAndInvalidBoundsOrReferencesCannotReadContacts()
    {
        await using var host = await StartAsync();
        var group = await host.SeedAsync();
        const string purpose = "MAINTENANCE";
        foreach (var variables in new object[] { new { }, new { purpose = "ARCHIVE" }, new { purpose = 1 } })
        {
            using var result = await host.CallAsync(ListQuery, variables, Groups.All);
            Assert.NotEmpty(GraphQlErrors(result));
            AssertPrivate(result);
        }
        foreach (var variables in new object[]
                 {
                     new { purpose, offset = -1 }, new { purpose, offset = int.MaxValue },
                     new { purpose, limit = 0 }, new { purpose, limit = 51 },
                     new { purpose, search = new string('x', 101) }, new { purpose, search = "bad\nterm" }
                 })
        {
            using var result = await host.CallAsync(ListQuery, variables, Groups.All);
            Assert.Equal("GROUP_INVALID", Error(result));
            AssertPrivate(result);
        }

        foreach (var expectedVersion in new[] { "", "-1", "0", "02", " 2", "+2", "2.0", "9223372036854775808" })
        {
            using var result = await host.CallAsync(MembersQuery,
                new { purpose, groupId = group.Id, expectedVersion }, Groups.All);
            Assert.Equal("GROUP_INVALID", Error(result));
            AssertPrivate(result);
        }
        foreach (var variables in new object[]
                 {
                     new { purpose, groupId = Guid.Empty, expectedVersion = "2" },
                     new { purpose, groupId = group.Id, expectedVersion = "2", offset = -1 },
                     new { purpose, groupId = group.Id, expectedVersion = "2", limit = 51 }
                 })
        {
            using var result = await host.CallAsync(MembersQuery, variables, Groups.All);
            Assert.Equal("GROUP_INVALID", Error(result));
            AssertPrivate(result);
        }

        Assert.Equal(0, host.Reads);
    }

    [Fact]
    public async Task ExpiryAndSwitchChangesDuringAReadSuppressContactData()
    {
        await using var host = await StartAsync();
        var group = await host.SeedAsync();
        var variables = Page(group, "SESSION");
        host.AfterRead = () => host.Set(SettingId.FeatureImportParticipantGroups, false);
        using var paused = await host.CallAsync(MembersQuery, variables, Permissions.Superadmin);
        Assert.Equal(FeatureAccess.Disabled, Error(paused));
        AssertPrivate(paused);

        host.Set(SettingId.FeatureImportParticipantGroups, true);
        host.AfterRead = () => host.Clock.Now = Assert.Single(group.Members).ExpiresAtUtc;
        using var expired = await host.CallAsync(MembersQuery, variables, Permissions.Superadmin);
        Assert.Equal("GROUP_STALE", Error(expired));
        AssertPrivate(expired);
        host.AfterRead = null;
        using var refreshed = await host.CallAsync(MembersQuery, variables, Permissions.Superadmin);
        Assert.Empty(Items(refreshed));
        Assert.True(await host.Database.Db.ParticipantGroupMembers.AnyAsync(Ct));
    }

    [Fact]
    public async Task ManagersCanMaintainOneGroupWithoutAnyExamRightsOrEchoedContactDetails()
    {
        await using var host = await StartAsync();
        async Task<Guid> ApplyAsync(string operation, object input, string expected)
        {
            using var result = await host.WriteAsync(operation, input, Groups.View, Groups.Edit);
            var receipt = Receipt(result);
            Assert.Equal(["errorCode", "id", "version"], receipt.EnumerateObject().Select(p => p.Name).Order());
            Assert.Null(receipt.GetProperty("errorCode").GetString());
            Assert.Equal(expected, receipt.GetProperty("version").GetString());
            AssertPrivate(result);
            return receipt.GetProperty("id").GetGuid();
        }

        var groupId = await ApplyAsync("createParticipantGroup", new { name = PrivateMarker }, "1");
        Assert.NotEqual(Guid.Empty, groupId);
        Assert.Equal(groupId, await ApplyAsync("renameParticipantGroup",
            new { groupId, expectedVersion = "1", name = "Regional" }, "2"));
        Assert.Equal(groupId, await ApplyAsync("addParticipantGroupMember",
            new { groupId, expectedVersion = "2", firstName = PrivateMarker, lastName = "Member",
                email = "entry@example.invalid", storageAuthorized = true, confirmDistinct = false }, "3"));
        using var members = await host.CallAsync(MembersQuery,
            new { purpose = "MAINTENANCE", groupId, expectedVersion = "3" }, Groups.All);
        var memberId = Assert.Single(Items(members)).GetProperty("id").GetGuid();
        Assert.NotEqual(groupId, memberId);
        Assert.Equal(groupId, await ApplyAsync("correctParticipantGroupMember",
            new { groupId, expectedVersion = "3", memberId, expectedMemberVersion = "1",
                firstName = PrivateMarker, lastName = "Member", email = "revised@example.invalid",
                storageAuthorized = true, confirmDistinct = false }, "4"));
        host.Clock.Now = host.Clock.Now.AddDays(1);
        Assert.Equal(groupId, await ApplyAsync("renewParticipantGroupMember",
            new { groupId, expectedVersion = "4", memberId, expectedMemberVersion = "2", storageAuthorized = true }, "5"));
        Assert.Equal(groupId, await ApplyAsync("removeParticipantGroupMember",
            new { groupId, expectedVersion = "5", memberId, expectedMemberVersion = "3" }, "6"));
        Assert.Equal(groupId, await ApplyAsync("retireParticipantGroup", new { groupId, expectedVersion = "6" }, "7"));

        var db = host.Database.Db;
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(Ct));
        Assert.NotNull((await db.ParticipantGroups.SingleAsync(Ct)).RetiredAtUtc);
        Assert.Equal(7, await db.AuditEvents.CountAsync(Ct));
        Assert.False(await db.Jobs.AnyAsync(Ct));
        Assert.False(await db.RefTests.AnyAsync(Ct));
        Assert.False(await db.ExamSessions.AnyAsync(Ct));
        Assert.False(await db.ExamSessionEntries.AnyAsync(Ct));
        Assert.False(await db.PersonalDataExportRequests.AnyAsync(Ct));
    }

    [Fact]
    public async Task AttestationDuplicateAndConcurrencyErrorsNeverEchoOrPersistTheProposedContact()
    {
        await using var host = await StartAsync();
        var group = await host.SeedAsync();
        var groupId = group.Id;
        var memberId = Assert.Single(group.Members).Id;
        const string expectedVersion = "2";
        async Task RejectAsync(string operation, object input, string expected)
        {
            using var refused = await host.WriteAsync(operation, input, Groups.All);
            var receipt = Receipt(refused);
            Assert.Equal(expected, receipt.GetProperty("errorCode").GetString());
            Assert.Equal(JsonValueKind.Null, receipt.GetProperty("id").ValueKind);
            Assert.Equal(JsonValueKind.Null, receipt.GetProperty("version").ValueKind);
            AssertPrivate(refused);
        }

        object Add(string firstName, bool storageAuthorized, bool confirmDistinct) => new
        {
            groupId, expectedVersion, firstName, lastName = "Contact", email = "CONTACT@example.invalid",
            storageAuthorized, confirmDistinct
        };
        await RejectAsync("addParticipantGroupMember", Add("New", false, false), "GROUP_STORAGE_REQUIRED");
        await RejectAsync("addParticipantGroupMember", Add(PrivateMarker, true, true), "GROUP_DUPLICATE");
        await RejectAsync("addParticipantGroupMember", Add("Other", true, false), "GROUP_CONFIRM_DISTINCT");
        await RejectAsync("correctParticipantGroupMember",
            new { groupId, expectedVersion, memberId, expectedMemberVersion = "1", firstName = PrivateMarker,
                lastName = "Updated", email = "revised@example.invalid", storageAuthorized = false,
                confirmDistinct = false }, "GROUP_STORAGE_REQUIRED");
        await RejectAsync("renewParticipantGroupMember",
            new { groupId, expectedVersion, memberId, expectedMemberVersion = "1", storageAuthorized = false },
            "GROUP_STORAGE_REQUIRED");
        await RejectAsync("removeParticipantGroupMember",
            new { groupId, expectedVersion, memberId, expectedMemberVersion = "2" }, "GROUP_STALE");
        await RejectAsync("removeParticipantGroupMember",
            new { groupId, expectedVersion, memberId = Guid.NewGuid(), expectedMemberVersion = "1" }, "GROUP_STALE");
        await RejectAsync("retireParticipantGroup", new { groupId, expectedVersion = "1" }, "GROUP_STALE");
        await RejectAsync("renameParticipantGroup",
            new { groupId, expectedVersion = "02", name = PrivateMarker }, "GROUP_INVALID");
        await RejectAsync("createParticipantGroup", new { name = "contact@example.invalid" }, "GROUP_INVALID");
        await RejectAsync("createParticipantGroup", new { name = PrivateMarker }, "GROUP_NAME_TAKEN");
        Assert.False(await host.Database.Db.AuditEvents.AnyAsync(Ct));

        using var shared = await host.WriteAsync("addParticipantGroupMember", Add("Other", true, true), Groups.All);
        Assert.Equal("3", Receipt(shared).GetProperty("version").GetString());
        AssertPrivate(shared);
        Assert.Equal(2, await host.Database.Db.ParticipantGroupMembers.CountAsync(Ct));
        var events = await host.Database.Db.AuditEvents.ToListAsync(Ct);
        Assert.Equal(2, events.Count);
        var addition = Assert.Single(events, e => e.Type == "ParticipantGroupAdded");
        Assert.Equal(groupId.ToString(), addition.StreamId);
        var discovery = Assert.Single(events, e => e.Type == "MailboxReviewRaised");
        var requirement = await host.Database.Db.MailboxReviewRequirements.SingleAsync(Ct);
        Assert.Equal(requirement.Id.ToString(), discovery.StreamId);
        Assert.Equal("System", discovery.ActorName);
        Assert.Empty(discovery.ActorEmail);
        Assert.Null(discovery.Data);
        using var headers = JsonDocument.Parse(discovery.Headers!);
        var header = Assert.Single(headers.RootElement.EnumerateObject());
        Assert.Equal("entityType", header.Name);
        Assert.Equal("MailboxReviewRequirement", header.Value.GetString());
        Assert.False(await host.Database.Db.Jobs.AnyAsync(Ct));
    }

    [Fact]
    public async Task AliasesAndFragmentsCannotCombineSeveralEdits()
    {
        await using var host = await StartAsync();
        const string batch = """
            mutation Combined {
              first: createParticipantGroup(input: {name: "First"}) { id version errorCode }
              ...Another
            }
            fragment Another on Mutation {
              second: createParticipantGroup(input: {name: "Second"}) { id version errorCode }
            }
            """;
        using var response = await host.CallAsync(batch, null, Groups.All);
        Assert.Empty(GraphQlErrors(response));
        var data = response.RootElement.GetProperty("data");
        foreach (var alias in new[] { "first", "second" })
        {
            var refusal = data.GetProperty(alias);
            Assert.Equal("GROUP_INVALID", refusal.GetProperty("errorCode").GetString());
            Assert.Equal(JsonValueKind.Null, refusal.GetProperty("id").ValueKind);
            Assert.Equal(JsonValueKind.Null, refusal.GetProperty("version").ValueKind);
        }
        Assert.False(await host.Database.Db.ParticipantGroups.AnyAsync(Ct));
        Assert.False(await host.Database.Db.AuditEvents.AnyAsync(Ct));
    }
}
