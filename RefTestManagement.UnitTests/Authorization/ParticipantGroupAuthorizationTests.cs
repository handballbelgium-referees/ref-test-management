using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ParticipantGroupApiHost;
using Groups = Handball.Belgium.RefTestManagement.Security.Permissions.ParticipantGroups;
using Exams = Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupAuthorizationTests
{
    private const string StandaloneMutation = """
        mutation Create($input: CreateRefTestsInput!) {
          createRefTests(input: $input) { createRefTestsResult { successfullyCreated failed errors { inputIndex } } }
        }
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GroupedCreationRequiresLiveImportBeforeAnyReviewOrDraw(bool session)
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var input = await GroupedInputAsync(host, session, shared: true);
        async Task RefusedAsync(params string[] grants)
        {
            using var refused = await SubmitAsync(host, session, input, grants);
            Assert.Equal(GroupRosterException.Unavailable, Error(refused));
            Assert.False(Assert.Single(GraphQlErrors(refused)).GetProperty("extensions").TryGetProperty("problems", out _));
            AssertPrivate(refused);
        }

        await RefusedAsync(Exams.All);
        host.Revoked.Add(Groups.View);
        await RefusedAsync(Permissions.Superadmin);
        host.Revoked.Clear();
        host.Values = host.Values with { Features = host.Values.Features.With(FeatureImportParticipantGroups, false) };
        await RefusedAsync(Permissions.Superadmin);
        host.Values = host.Values with { Features = host.Values.Features.With(FeatureImportParticipantGroups, true) };
        using var review = await SubmitAsync(host, session, input, Exams.All, Groups.View);
        Assert.Equal(GroupRosterException.ReviewRequired, Error(review));
        AssertPrivate(review);
        var details = Assert.Single(GraphQlErrors(review)).GetProperty("extensions");
        var problem = Assert.Single(details.GetProperty("problems").EnumerateArray());
        Assert.Equal(["code", "positions"], problem.EnumerateObject().Select(pair => pair.Name).Order(StringComparer.Ordinal));
        Assert.Equal(RosterValidation.SharedMailbox, problem.GetProperty("code").GetString());
        Assert.Equal([0, 1], problem.GetProperty("positions").EnumerateArray().Select(p => p.GetInt32()));
        Assert.DoesNotContain("groupId", review.RootElement.GetRawText());
        Assert.DoesNotContain("memberId", review.RootElement.GetRawText());
        Assert.Equal(0, host.Draws);
        Assert.Equal(0, host.Published);
        await using var db = host.Fixture.CreateDbContext();
        Assert.False(await db.RefTestTitles.AnyAsync(Ct));
        Assert.False(await db.RefTests.AnyAsync(Ct));
        Assert.False(await db.Jobs.AnyAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MistypedReferencesAndStaleSourcesCannotBeUsedAsManualRows(bool session)
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var input = await GroupedInputAsync(host, session);
        var binding = input["groupRoster"]!["bindings"]![0]!.AsObject();
        var wrongKey = session ? "inputIndex" : "rowKey";
        if (session) binding[wrongKey] = 0;
        else binding[wrongKey] = Guid.NewGuid();
        using var mixed = await SubmitAsync(host, session, input, Exams.All, Groups.View);
        Assert.Equal(GroupRosterException.ReviewRequired, Error(mixed));
        AssertPrivate(mixed);
        binding.Remove(wrongKey);
        binding["expectedVersion"] = "02";
        using var malformed = await SubmitAsync(host, session, input, Exams.All, Groups.View);
        Assert.Equal(GroupRosterException.ReviewRequired, Error(malformed));
        AssertPrivate(malformed);
        binding["expectedVersion"] = "1";
        using var stale = await SubmitAsync(host, session, input, Exams.All, Groups.View);
        Assert.Equal(GroupRosterException.Stale, Error(stale));
        Assert.False(Assert.Single(GraphQlErrors(stale)).GetProperty("extensions").TryGetProperty("problems", out _));
        AssertPrivate(stale);
        Assert.Equal(0, host.Draws);
        Assert.Equal(0, host.Published);
        await using var db = host.Fixture.CreateDbContext();
        Assert.False(await db.RefTestTitles.AnyAsync(Ct));
        Assert.False(await db.ExamSessionSubmissions.AnyAsync(Ct));
        Assert.False(await db.RefTests.AnyAsync(Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplicitReviewBindsToTheSubmittedRowsAndOnlyFirstCreationRequiresImports(bool session)
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var input = await GroupedInputAsync(host, session, shared: true);
        var reviewed = input[session ? "rows" : "users"]!.DeepClone().AsArray();
        if (!session)
            for (var i = 0; i < reviewed.Count; i++) reviewed[i]!["inputIndex"] = i;
        input["groupRoster"]!["resolutions"] = new JsonArray(new JsonObject
        {
            ["code"] = RosterValidation.SharedMailbox, ["rows"] = reviewed
        });
        reviewed[1]!["firstName"] = "Different";
        using var forged = await SubmitAsync(host, session, input, Exams.All, Groups.View);
        Assert.Equal(GroupRosterException.ReviewRequired, Error(forged));
        AssertPrivate(forged);
        Assert.Equal(0, host.Draws);
        reviewed[1]!["firstName"] = "Manual";
        if (!session) host.FailInvitation = 2;
        using var created = await SubmitAsync(host, session, input, Exams.All, Groups.View);
        Assert.Empty(GraphQlErrors(created));
        AssertPrivate(created);
        var data = created.RootElement.GetProperty("data");
        if (session)
        {
            var receipt = data.GetProperty("createExamSession").GetProperty("examSessionReceipt");
            Assert.Equal(2, receipt.GetProperty("accepted").GetInt32());
            host.Values = host.Values with { Features = host.Values.Features.With(FeatureImportParticipantGroups, false) };
            using var again = await SubmitAsync(host, session, input, Exams.All);
            Assert.Empty(GraphQlErrors(again));
            var replay = again.RootElement.GetProperty("data").GetProperty("createExamSession").GetProperty("examSessionReceipt");
            Assert.True(replay.GetProperty("replayed").GetBoolean());
            Assert.Equal(receipt.GetProperty("sessionId").GetString(), replay.GetProperty("sessionId").GetString());
        }
        else
        {
            var batch = data.GetProperty("createRefTests").GetProperty("createRefTestsResult");
            Assert.Equal(1, batch.GetProperty("successfullyCreated").GetInt32());
            Assert.Equal(1, Assert.Single(batch.GetProperty("errors").EnumerateArray()).GetProperty("inputIndex").GetInt32());
        }
        Assert.Equal(1, host.Draws);
        Assert.Equal(session ? 2 : 1, host.Published);
    }

    [Fact]
    public async Task FailedStandaloneNotificationNeverClaimsARefusalAfterCommit()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var grouped = await GroupedInputAsync(host, session: false);
        host.FailPublication = true;
        using var result = await SubmitAsync(host, false, grouped, Exams.All, Groups.View);
        Assert.Equal("REFTEST_OUTCOME_UNKNOWN", Error(result));
        AssertPrivate(result);
        Assert.Equal(1, host.Published);
        await using var db = host.Fixture.CreateDbContext();
        Assert.Equal(1, await db.RefTests.CountAsync(Ct));
        Assert.Equal(1, await db.Jobs.CountAsync(Ct));
    }

    [Fact]
    public async Task AllRowFailureCannotLeakAStagedTitleIntoTheNextMutation()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var grouped = await GroupedInputAsync(host, session: false);
        var manual = grouped.DeepClone().AsObject();
        manual.Remove("groupRoster");
        manual["title"]!["name"] = "Second";
        host.FailInvitation = 1;
        const string query = """
            mutation Create($grouped: CreateRefTestsInput!, $manual: CreateRefTestsInput!) {
              first: createRefTests(input: $grouped) { createRefTestsResult { failed } }
              second: createRefTests(input: $manual) { createRefTestsResult { successfullyCreated } }
            }
            """;
        using var result = await ExecuteGraphQlWithVariablesAsync(host.Client, query, new { grouped, manual }, Ct,
            Exams.All, Groups.View);
        Assert.Empty(GraphQlErrors(result));
        var data = result.RootElement.GetProperty("data");
        Assert.Equal(1, data.GetProperty("first").GetProperty("createRefTestsResult").GetProperty("failed").GetInt32());
        Assert.Equal(1, data.GetProperty("second").GetProperty("createRefTestsResult").GetProperty("successfullyCreated").GetInt32());
        Assert.Equal(1, host.Published);
        await using var db = host.Fixture.CreateDbContext();
        Assert.Equal("Second", (await db.RefTestTitles.SingleAsync(Ct)).Value);
        Assert.Equal(1, await db.Jobs.CountAsync(Ct));
    }

    private static Task<JsonDocument> SubmitAsync(ExamSessionMutationHost host, bool session,
        JsonObject input, params string[] grants) => session
        ? host.SubmitAsync("createExamSession", input, grants)
        : ExecuteGraphQlWithVariablesAsync(host.Client, StandaloneMutation, new { input }, Ct, grants);

    private static async Task<JsonObject> GroupedInputAsync(ExamSessionMutationHost host, bool session, bool shared = false)
    {
        host.Values = host.Values with { Features = host.Values.Features.With(FeatureImportParticipantGroups, true) };
        await using var db = host.Fixture.CreateDbContext();
        var group = ParticipantGroup.Create(PrivateMarker, host.Fixture.Now.UtcDateTime);
        var contact = ParticipantContact.Create(PrivateMarker, "Contact", "contact@example.invalid");
        group.Add(1, contact, true, false, host.Fixture.Now.UtcDateTime);
        db.Add(group);
        await db.SaveChangesAsync(Ct);

        var input = JsonSerializer.SerializeToNode(ExamSessionMutationHost.CreateInput(shared ? 2 : 1))!.AsObject();
        var rows = input["rows"]!.AsArray();
        rows[0]!["firstName"] = PrivateMarker;
        if (shared) rows[1]!["firstName"] = "Manual";
        var binding = new JsonObject
        {
            ["groupId"] = group.Id, ["expectedVersion"] = "2",
            ["memberId"] = Assert.Single(group.Members).Id, ["expectedMemberVersion"] = "1"
        };
        if (session)
            binding["rowKey"] = rows[0]!["rowKey"]!.DeepClone();
        else
        {
            binding["inputIndex"] = 0;
            foreach (var row in rows) row!.AsObject().Remove("rowKey");
            input.Remove("rows");
            input.Remove("requestId");
            input.Remove("name");
            input.Remove("selection");
            input["randomQuestionsForEachUser"] = false;
            input["users"] = rows;
        }
        input["groupRoster"] = new JsonObject { ["bindings"] = new JsonArray(binding) };
        return input;
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BothSwitchesGateOnlyTheirOwnPurposes(bool manage, bool import)
    {
        await using var host = await StartAsync();
        var group = await host.SeedAsync();
        host.Set(FeatureManageParticipantGroups, manage);
        host.Set(FeatureImportParticipantGroups, import);
        foreach (var purpose in new[] { "MAINTENANCE", "STANDALONE", "SESSION" })
        {
            var allowed = purpose == "MAINTENANCE" ? manage : import;
            using var list = await host.CallAsync(ListQuery, new { purpose }, Permissions.Superadmin);
            using var members = await host.CallAsync(MembersQuery, Page(group, purpose), Permissions.Superadmin);
            if (allowed)
            {
                Assert.Single(Items(list));
                Assert.Single(Items(members));
            }
            else
            {
                Assert.Equal(FeatureAccess.Disabled, Error(list));
                Assert.Equal(FeatureAccess.Disabled, Error(members));
                AssertPrivate(list);
                AssertPrivate(members);
            }
        }

        using var created = await host.WriteAsync("createParticipantGroup", new { name = "New group" }, Groups.All);
        Assert.Equal(manage ? null : FeatureAccess.Disabled, Receipt(created).GetProperty("errorCode").GetString());
        Assert.Equal(manage ? 2 : 1, await host.Database.Db.ParticipantGroups.CountAsync(Ct));
        Assert.Equal(manage ? 1 : 0, await host.Database.Db.AuditEvents.CountAsync(Ct));
        Assert.False(await host.Database.Db.Jobs.AnyAsync(Ct));
    }

    [Fact]
    public async Task DeniedCallersCannotProbeGroupsOrMutateThem()
    {
        await using var host = await StartAsync();
        var group = await host.SeedAsync();
        var otherId = Guid.NewGuid();
        foreach (var grants in new string[][]
                 {
                     [], [Groups.Edit], [Groups.View], [Exams.ViewDetail], [Exams.ViewList, Exams.ViewExamSession],
                     [Permissions.Settings.All], [Permissions.Templates.All], [Permissions.AuditLogs.All],
                     [Exams.All], [Groups.Edit, Exams.All], [Groups.View, Exams.ViewDetail]
                 })
        {
            foreach (var purpose in new[] { "MAINTENANCE", "STANDALONE", "SESSION" })
            {
                using var list = await host.CallAsync(ListQuery, new { purpose }, grants);
                using var actual = await host.CallAsync(MembersQuery, Page(group, purpose), grants);
                using var missing = await host.CallAsync(MembersQuery,
                    new { purpose, groupId = otherId, expectedVersion = "1" }, grants);
                Assert.NotEmpty(GraphQlErrors(list));
                Assert.NotEmpty(GraphQlErrors(actual));
                Assert.Equal(Error(actual), Error(missing));
                AssertPrivate(list);
                AssertPrivate(actual);
                AssertPrivate(missing);
            }
        }
        Assert.Equal(0, host.Reads);
        Assert.False(await host.Database.Db.AuditEvents.AnyAsync(Ct));
    }

    [Fact]
    public async Task EveryWriteRequiresBothLiveGrants()
    {
        await using var host = await StartAsync();
        var group = await host.SeedAsync();
        var groupId = group.Id;
        var memberId = Assert.Single(group.Members).Id;
        const string expectedVersion = "2", expectedMemberVersion = "1";
        var changes = new Dictionary<string, object>
        {
            ["createParticipantGroup"] = new { name = "New group" },
            ["renameParticipantGroup"] = new { groupId, expectedVersion, name = "Rename" },
            ["retireParticipantGroup"] = new { groupId, expectedVersion },
            ["addParticipantGroupMember"] = new { groupId, expectedVersion, firstName = "Other", lastName = "Name",
                email = "other@example.invalid", storageAuthorized = true, confirmDistinct = false },
            ["correctParticipantGroupMember"] = new { groupId, expectedVersion, memberId, expectedMemberVersion,
                firstName = "New", lastName = "Name", email = "other@example.invalid",
                storageAuthorized = true, confirmDistinct = false },
            ["renewParticipantGroupMember"] = new { groupId, expectedVersion, memberId, expectedMemberVersion,
                storageAuthorized = true },
            ["removeParticipantGroupMember"] = new { groupId, expectedVersion, memberId, expectedMemberVersion }
        };
        foreach (var (operation, input) in changes)
        {
            foreach (var grants in new string[][] { [], [Groups.View, Exams.All], [Groups.Edit], [Permissions.Settings.All] })
            {
                using var refused = await host.WriteAsync(operation, input, grants);
                Assert.NotEmpty(GraphQlErrors(refused));
                AssertPrivate(refused);
            }

            foreach (var revoked in new[] { Groups.Edit, Groups.View })
            {
                host.Revoked.Add(revoked);
                using var blocked = await host.WriteAsync(operation, input, Permissions.Superadmin);
                Assert.NotEmpty(GraphQlErrors(blocked));
                AssertPrivate(blocked);
                host.Revoked.Clear();
            }
        }
        Assert.Equal(0, host.Reads);
        Assert.Equal(group.Version, await host.Database.Db.ParticipantGroups.Select(g => g.Version).SingleAsync(Ct));
        Assert.False(await host.Database.Db.AuditEvents.AnyAsync(Ct));
    }

    [Fact]
    public async Task DestinationAndApprovalChecksStayIndependentOfManagementAndOptionalExamFeatures()
    {
        await using var host = await StartAsync();
        var group = await host.SeedAsync();
        foreach (var optional in new[] { FeatureTemplates, FeatureCreateBatch, FeatureAddSessionEntries,
                     FeatureDispatchInvitations, FeatureDispatchResults })
            host.Set(optional, false);

        async Task CheckAsync(string purpose, string? denied, params string[] permissions)
        {
            using var result = await host.CallAsync(MembersQuery, Page(group, purpose), permissions);
            if (denied is null) Assert.Single(Items(result));
            else
            {
                Assert.Equal(denied, Error(result));
                AssertPrivate(result);
            }
        }

        await CheckAsync("MAINTENANCE", null, Groups.View, Groups.Edit);
        await CheckAsync("MAINTENANCE", null, Groups.All);
        await CheckAsync("MAINTENANCE", "GROUP_FORBIDDEN", Groups.View, Exams.All);
        await CheckAsync("STANDALONE", "GROUP_FORBIDDEN", Groups.All);
        await CheckAsync("SESSION", "GROUP_FORBIDDEN", Groups.View, Exams.Create);
        await CheckAsync("SESSION", "GROUP_FORBIDDEN", Groups.View, Exams.CreateExamSession);
        await CheckAsync("STANDALONE", null, Groups.View, Exams.Create);
        await CheckAsync("SESSION", null, Groups.View, Exams.Create, Exams.CreateExamSession);
        host.Set(FeatureSubmitForApproval, false);
        await CheckAsync("STANDALONE", FeatureAccess.Disabled, Groups.View, Exams.Create);
        await CheckAsync("SESSION", FeatureAccess.Disabled, Groups.View, Exams.Create, Exams.CreateExamSession);
        await CheckAsync("SESSION", null, Groups.View, Exams.Create, Exams.CreateExamSession, Exams.Approve);
        host.Revoked.Add(Exams.Approve);
        await CheckAsync("SESSION", FeatureAccess.Disabled, Permissions.Superadmin);
        host.Revoked.Clear();
        host.Set(FeatureCreateStandalone, false);
        await CheckAsync("STANDALONE", FeatureAccess.Disabled, Permissions.Superadmin);
        await CheckAsync("SESSION", null, Permissions.Superadmin);
        host.Set(FeatureCreateSessions, false);
        await CheckAsync("SESSION", FeatureAccess.Disabled, Permissions.Superadmin);
        await CheckAsync("MAINTENANCE", null, Groups.All);
    }

    [Theory]
    [InlineData("MAINTENANCE", Groups.Edit)]
    [InlineData("STANDALONE", Exams.Create)]
    [InlineData("SESSION", Exams.CreateExamSession)]
    [InlineData("SESSION", Groups.View)]
    public async Task RevocationDuringAReadSuppressesTheWholeProjection(string purpose, string grant)
    {
        await using var host = await StartAsync();
        var group = await host.SeedAsync();
        host.AfterRead = () => host.Revoked.Add(grant);
        using var list = await host.CallAsync(ListQuery, new { purpose }, Permissions.Superadmin);
        Assert.Equal("GROUP_FORBIDDEN", Error(list));
        AssertPrivate(list);
        host.Revoked.Clear();
        using var members = await host.CallAsync(MembersQuery, Page(group, purpose), Permissions.Superadmin);
        Assert.Equal("GROUP_FORBIDDEN", Error(members));
        AssertPrivate(members);
        Assert.True(host.Reads >= 2);
    }

    [Fact]
    public async Task FailedSettingsOrLiveVerificationOrAStoreErrorCannotRevealPrivateData()
    {
        await using var host = await StartAsync();
        var group = await host.SeedAsync();
        var variables = Page(group, "MAINTENANCE");
        host.SettingsUnavailable = true;
        using var closed = await host.CallAsync(MembersQuery, variables, Groups.All);
        Assert.Equal(FeatureAccess.Unavailable, Error(closed));
        AssertPrivate(closed);
        using var write = await host.WriteAsync("createParticipantGroup", new { name = "Forbidden" }, Groups.All);
        Assert.Equal(FeatureAccess.Unavailable, Receipt(write).GetProperty("errorCode").GetString());
        host.SettingsUnavailable = false;
        host.FailingGrant = Groups.Edit;
        using var failed = await host.CallAsync(MembersQuery, variables, Groups.All);
        Assert.Equal("GROUP_UNAVAILABLE", Error(failed));
        AssertPrivate(failed);
        Assert.Equal(0, host.Reads);
        host.FailingGrant = null;
        host.AfterRead = () => throw new InvalidOperationException(PrivateMarker);
        using var outage = await host.CallAsync(MembersQuery, variables, Groups.All);
        Assert.Equal("GROUP_UNAVAILABLE", Error(outage));
        AssertPrivate(outage);
        Assert.True(host.Reads > 0);
        Assert.False(await host.Database.Db.AuditEvents.AnyAsync(Ct));
    }
}

/// <summary>Real API schema and audited persistence with controllable live grants, settings and clock.</summary>
internal sealed class ParticipantGroupApiHost : DbCommandInterceptor, ILivePermissionVerifier, ISettingsStore, IAsyncDisposable
{
    internal static CancellationToken Ct => TestContext.Current.CancellationToken;
    internal const string PrivateMarker = "SensitiveFixture";
    internal const string ListQuery = """
        query Groups($purpose: ParticipantGroupPurpose!, $offset: Int! = 0, $limit: Int! = 20, $search: String) {
          page: participantGroups(purpose: $purpose, offset: $offset, limit: $limit, search: $search) {
            items { id name version count } hasMore
          }
        }
        """;
    internal const string MembersQuery = """
        query Members($groupId: UUID!, $expectedVersion: String!, $purpose: ParticipantGroupPurpose!,
                      $offset: Int! = 0, $limit: Int! = 20) {
          page: participantGroupMembers(groupId: $groupId, expectedVersion: $expectedVersion, purpose: $purpose,
                                        offset: $offset, limit: $limit) {
            items { ...Contact } hasMore
          }
        }
        fragment Contact on ParticipantGroupMemberItem {
          id version firstName lastName mailbox: email confirmedAtUtc expiresAtUtc
        }
        """;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private SettingsValues _values = SettingsBaseline.Default.Values;
    internal TemplateDatabase Database { get; private set; } = null!;
    internal GroupStoreFixture Clock { get; private set; } = null!;
    internal HashSet<string> Revoked { get; } = [];
    internal string? FailingGrant { get; set; }
    internal bool SettingsUnavailable { get; set; }
    internal int Reads { get; private set; }
    internal Action? AfterRead { get; set; }

    internal static async Task<ParticipantGroupApiHost> StartAsync()
    {
        var host = new ParticipantGroupApiHost { Database = await TemplateDatabase.OpenAsync(Ct) };
        host.Clock = new GroupStoreFixture(host.Database);
        host.Set(FeatureManageParticipantGroups, true);
        host.Set(FeatureImportParticipantGroups, true);
        var factory = host.Database.Factory(
            new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()), host);
        host._app = await StartApiTestServerAsync(factory, services =>
        {
            services.AddSingleton<ILivePermissionVerifier>(host);
            services.AddSingleton<TimeProvider>(host.Clock);
            services.AddScoped(_ => FeatureCreationTests.Access(host));
            services.AddScoped<IParticipantGroupStore, EfParticipantGroupStore>();
            services.AddScoped<ParticipantGroupService>();
        });
        host._client = host._app.GetTestClient();
        host._client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return host;
    }

    internal async Task<ParticipantGroup> SeedAsync()
    {
        var group = ParticipantGroup.Create(PrivateMarker, Clock.Now);
        var contact = ParticipantContact.Create(PrivateMarker, "Contact", "contact@example.invalid");
        group.Add(1, contact, true, false, Clock.Now);
        Database.Db.Add(group);
        await Database.Db.SaveChangesAsync(Ct);
        Database.Db.ChangeTracker.Clear();
        return group;
    }

    internal void Set(SettingId id, bool enabled) =>
        _values = _values with { Features = _values.Features.With(id, enabled) };

    public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) => SettingsUnavailable
        ? throw new InvalidOperationException(PrivateMarker)
        : FeatureCreationTests.Access(_values).ReadAsync(ct);

    public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct) =>
        throw new NotSupportedException();

    public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission, CancellationToken cancellationToken) =>
        requiredPermission == FailingGrant ? throw new InvalidOperationException(PrivateMarker)
            : Task.FromResult(!Revoked.Contains(requiredPermission));

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command,
        CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
    {
        Reads++;
        AfterRead?.Invoke();
        return ValueTask.FromResult(result);
    }

    internal static object Page(ParticipantGroup group, string purpose) =>
        new { purpose, groupId = group.Id, expectedVersion = group.Version.ToString(System.Globalization.CultureInfo.InvariantCulture) };

    internal Task<JsonDocument> WriteAsync(string name, object input, params string[] grants)
    {
        var type = char.ToUpperInvariant(name[0]) + name[1..] + "Input";
        var mutation = $$"""
            mutation Edit($input: {{type}}!) {
              receipt: {{name}}(input: $input) { id version errorCode }
            }
            """;
        return CallAsync(mutation, new { input }, grants);
    }

    internal async Task<JsonDocument> CallAsync(string query, object? variables, params string[] grants)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new { query, variables })
        };
        if (grants.Length != 0) request.Headers.Add("X-Permissions", grants);
        using var response = await _client.SendAsync(request, Ct);
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest);
        var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Ct), cancellationToken: Ct);
        if (GraphQlErrors(result).Length == 0)
        {
            Assert.True(response.Headers.CacheControl?.Private);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
        return result;
    }

    internal static string? Error(JsonDocument document) =>
        Assert.Single(GraphQlErrors(document)).GetProperty("extensions").GetProperty("code").GetString();

    internal static void AssertPrivate(JsonDocument document)
    {
        var body = document.RootElement.GetRawText();
        Assert.DoesNotContain(PrivateMarker, body);
        Assert.DoesNotContain("@example.invalid", body);
        Assert.DoesNotContain("\"items\":", body);
    }

    internal static JsonElement Receipt(JsonDocument result)
    {
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty("receipt");
    }

    internal static JsonElement[] Items(JsonDocument result)
    {
        Assert.Empty(GraphQlErrors(result));
        return [.. result.RootElement.GetProperty("data").GetProperty("page").GetProperty("items").EnumerateArray()];
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        await Database.DisposeAsync();
    }
}
