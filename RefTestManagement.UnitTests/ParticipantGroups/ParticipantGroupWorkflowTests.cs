using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ParticipantGroupApiHost;
using Exams = Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;
using Groups = Handball.Belgium.RefTestManagement.Security.Permissions.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupWorkflowTests
{
    [Fact]
    public async Task IssuedExamsKeepTheReviewedRosterAndInvitationRecipientsAfterBothLibrariesClose()
    {
        await using var exams = await ExamSessionMutationHost.StartAsync();
        var clock = exams.Fixture;
        var settings = new EfSettingsStore(clock, SettingsBaseline.Default);
        // Each schema uses the same disposable database. Maintenance and creation
        // resolve their own permissions and read the persisted switches independently.
        await using var groups = await StartApiTestServerAsync(clock, services =>
        {
            services.AddSingleton<ILivePermissionVerifier>(exams);
            services.AddSingleton<TimeProvider>(clock);
            services.AddScoped(_ => FeatureCreationTests.Access(settings));
            services.AddScoped<IParticipantGroupStore, EfParticipantGroupStore>();
            services.AddScoped<ParticipantGroupService>();
        });
        using var client = groups.GetTestClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        var maintenance = await settings.CommitAsync(0, [new(FeatureManageParticipantGroups, new(Flag: true))], Ct);
        var groupId = await EditAsync(client, "createParticipantGroup", new { name = PrivateMarker }, "1");
        foreach (var (version, next, label) in new[] { ("1", "2", "First"), ("2", "3", "Second") })
        {
            var id = await EditAsync(client, "addParticipantGroupMember", new
            {
                groupId, expectedVersion = version, firstName = label, lastName = "Fixture",
                email = $"{label}@example.invalid", storageAuthorized = true, confirmDistinct = false
            }, next);
            Assert.Equal(groupId, id);
        }

        const string expectedVersion = "3";
        Task<JsonDocument> MembersAsync(string purpose) => ExecuteGraphQlWithVariablesAsync(client, MembersQuery,
            new { groupId, expectedVersion, purpose }, Ct, Groups.View, Exams.All);
        using var early = await MembersAsync("SESSION");
        Assert.Equal(FeatureAccess.Disabled, Error(early));
        AssertPrivate(early);
        var active = await settings.CommitAsync(maintenance.Revision,
            [new(FeatureImportParticipantGroups, new(Flag: true)), new(FeatureTemplates, new(Flag: true))], Ct);
        using var standalonePage = await MembersAsync("STANDALONE");
        using var sessionPage = await MembersAsync("SESSION");
        var standaloneMember = Items(standalonePage)[0];
        var member = Items(sessionPage)[1];
        var standaloneId = standaloneMember.GetProperty("id").GetGuid();
        var memberId = member.GetProperty("id").GetGuid();
        Assert.NotEqual(standaloneId, memberId);
        await using var library = await TemplateApiHost.StartAsync(Ct, exams);
        library.Values = active.Values;
        var templateId = (await TemplateRequests.SaveAsync(library)).GetProperty("id").GetGuid();
        var preview = await TemplateRequests.PreviewAsync(library, templateId);
        Assert.Empty(preview.GetProperty("problems").EnumerateArray());
        var defaults = preview.GetProperty("defaults");
        await using var db = clock.CreateDbContext();
        Assert.Equal(0, exams.Draws);
        Assert.Equal(0, exams.Published);
        Assert.False(await db.RefTestTitles.AnyAsync(Ct));
        Assert.False(await db.RefTests.AnyAsync(Ct));
        Assert.False(await db.Jobs.AnyAsync(Ct));

        // One destination corrects the draft locally. The other combines the
        // selected member with a fixed-question template and its reviewed rules.
        const string edited = "edited@example.invalid";
        var standalone = new
        {
            title = new { name = "Individual" }, numberOfQuestions = 2, maxTimeInMinutes = 15,
            randomQuestionsForEachUser = false, sendAutomatedInvitations = true,
            users = new[] { new { firstName = standaloneMember.GetProperty("firstName"),
                lastName = standaloneMember.GetProperty("lastName"), email = edited } },
            groupRoster = new { bindings = new[] { new { groupId, expectedVersion, memberId = standaloneId,
                expectedMemberVersion = standaloneMember.GetProperty("version"), inputIndex = 0 } } }
        };
        Task<JsonDocument> StandaloneAsync() => ExecuteGraphQlWithVariablesAsync(exams.Client, """
            mutation Create($input: CreateRefTestsInput!) {
              createRefTests(input: $input) { createRefTestsResult { successfullyCreated failed } }
            }
            """, new { input = standalone }, Ct, Exams.All, Groups.View);
        using var batch = await StandaloneAsync();
        Assert.Empty(GraphQlErrors(batch));
        var result = batch.RootElement.GetProperty("data").GetProperty("createRefTests").GetProperty("createRefTestsResult");
        Assert.Equal(1, result.GetProperty("successfullyCreated").GetInt32());
        Assert.Equal(0, result.GetProperty("failed").GetInt32());
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(m => m.Email == edited, Ct));

        var rowKey = Guid.NewGuid();
        var session = new
        {
            requestId = Guid.NewGuid(), name = "Sitting", title = new { name = "Final" },
            rows = new[] { new { rowKey, firstName = member.GetProperty("firstName"),
                lastName = member.GetProperty("lastName"), email = member.GetProperty("mailbox") } },
            groupRoster = new { bindings = new[] { new { groupId, expectedVersion, memberId,
                expectedMemberVersion = member.GetProperty("version"), rowKey } } },
            selection = preview.GetProperty("selection"), numberOfQuestions = preview.GetProperty("numberOfQuestions"),
            specificQuestionNumbers = preview.GetProperty("specificQuestionNumbers"),
            maxTimeInMinutes = preview.GetProperty("maxTimeInMinutes"),
            sendAutomatedInvitations = true, sendAutomatedResults = preview.GetProperty("sendAutomatedResults"),
            expectedCreationMarker = defaults.GetProperty("marker"),
            expectedScoringDefaults = defaults.GetProperty("scoring"), scoringOverride = preview.GetProperty("scoringOverride"),
            expectedPublicationDefaults = defaults.GetProperty("publication"),
            publicationOverride = preview.GetProperty("publicationOverride")
        };
        using var submitted = await exams.SubmitAsync("createExamSession", session, Exams.All, Groups.View);
        var receipt = SessionReceipt(submitted);
        Assert.False(receipt.GetProperty("replayed").GetBoolean());
        Assert.Equal(2, exams.Draws);
        Assert.Equal(2, exams.Published);
        Assert.Equal(2, await db.RefTests.CountAsync(Ct));
        Assert.Equal(2, await db.Jobs.CountAsync(j => j.JobType == JobType.InvitationEmail, Ct));
        Assert.False(await db.RefTests.AnyAsync(t => t.PrivacyNoticeAcceptedAt != null, Ct));
        var issued = await db.RefTests.AsNoTracking().SingleAsync(t => t.ExamSessionEntryId != null, Ct);
        Assert.Equal(["fixed-02.b", "fixed-01-a"], issued.QuestionIds);
        Assert.Equal(81, issued.ScoringPolicy?.Rules.PassingPercentage);
        Assert.Equal(PublicationMode.Manual, issued.PublicationPolicy?.Rules.Score);
        var before = await SnapshotAsync(db);

        clock.Now = clock.Now.AddMinutes(1);
        await EditAsync(client, "renewParticipantGroupMember", new
        {
            groupId, expectedVersion, memberId, expectedMemberVersion = "1", storageAuthorized = true
        }, "4");
        await EditAsync(client, "correctParticipantGroupMember", new
        {
            groupId, expectedVersion = "4", memberId, expectedMemberVersion = "2", firstName = "Corrected",
            lastName = "Fixture", email = "changed@example.invalid", storageAuthorized = true, confirmDistinct = false
        }, "5");
        await EditAsync(client, "removeParticipantGroupMember", new
        {
            groupId, expectedVersion = "5", memberId = standaloneId, expectedMemberVersion = "1"
        }, "6");
        using var stale = await StandaloneAsync();
        Assert.Equal(GroupRosterException.Stale, Error(stale));
        AssertPrivate(stale);
        await EditAsync(client, "retireParticipantGroup", new { groupId, expectedVersion = "6" }, "7");
        await TemplateRequests.RetireAsync(library, templateId, "1");
        var closed = await settings.CommitAsync(active.Revision, [
            new(FeatureImportParticipantGroups, new(Flag: false)), new(FeatureManageParticipantGroups, new(Flag: false)),
            new(FeatureTemplates, new(Flag: false))
        ], Ct);
        library.Values = closed.Values;
        await TemplateRequests.PreviewAsync(library, templateId, expectedError: FeatureAccess.Disabled);
        using var refused = await StandaloneAsync();
        Assert.Equal(GroupRosterException.Unavailable, Error(refused));
        AssertPrivate(refused);
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(Ct));
        Assert.Equal(7, await db.AuditEvents.CountAsync(a => a.StreamId == groupId.ToString(), Ct));

        // Reconcile the original request with exam rights alone and no new draw.
        exams.FailDraw = true;
        using var repeated = await exams.SubmitAsync("createExamSession", session, Exams.All);
        var replay = SessionReceipt(repeated);
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(receipt.GetProperty("sessionId").GetGuid(), replay.GetProperty("sessionId").GetGuid());
        Assert.Equal(receipt.GetProperty("rows").GetRawText(), replay.GetProperty("rows").GetRawText());
        Assert.Equal(1, await db.ExamSessionSubmissions.CountAsync(Ct));
        Assert.Equal(2, exams.Draws);
        Assert.Equal(2, exams.Published);
        var after = await SnapshotAsync(db);
        Assert.True(before.SequenceEqual(after));
        await VerifyDeliveryAsync(exams, db, settings, issued.Id, member.GetProperty("mailbox").GetString()!, edited);
    }

    private static async Task<Guid> EditAsync(HttpClient client, string operation, object input, string next)
    {
        var type = char.ToUpperInvariant(operation[0]) + operation[1..] + "Input";
        using var response = await ExecuteGraphQlWithVariablesAsync(client, $$"""
            mutation Edit($input: {{type}}!) {
              receipt: {{operation}}(input: $input) { id version errorCode }
            }
            """, new { input }, Ct, Groups.All);
        var result = Receipt(response);
        Assert.Null(result.GetProperty("errorCode").GetString());
        Assert.Equal(next, result.GetProperty("version").GetString());
        return result.GetProperty("id").GetGuid();
    }

    private static JsonElement SessionReceipt(JsonDocument response)
    {
        Assert.Empty(GraphQlErrors(response));
        AssertPrivate(response);
        var receipt = response.RootElement.GetProperty("data").GetProperty("createExamSession").GetProperty("examSessionReceipt");
        Assert.Equal(1, receipt.GetProperty("accepted").GetInt32());
        Assert.Equal(0, receipt.GetProperty("failed").GetInt32());
        return receipt;
    }

    // Compare in memory only. Failures must never print contacts, credentials or job payloads.
    private static async Task<byte[]> SnapshotAsync(RefTestManagementContext db) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            attempts = await db.RefTests.AsNoTracking().OrderBy(t => t.Id).Select(t => new
            {
                t.Id, t.Version, t.FirstName, t.LastName, t.Email, t.Status, t.ExamSessionEntryId, t.TitleId,
                t.QuestionIds, t.MaxTimeInMinutes, t.ScoringPolicy, t.PublicationPolicy, t.ScheduledAt,
                t.StartBeforeUtc, t.Token, t.ProtectedInvitationToken, t.PrivacyNoticeAcceptedAt
            }).ToArrayAsync(Ct),
            entries = await db.ExamSessionEntries.AsNoTracking().Select(e => new
                { e.Id, e.RowKey, e.SessionId, e.Position, e.Version, e.Disposition }).ToArrayAsync(Ct),
            jobs = await db.Jobs.AsNoTracking().OrderBy(j => j.Id).Select(j => new
                { j.Id, j.Version, j.RefTestId, j.Status, j.ExecuteAfter, j.Payload }).ToArrayAsync(Ct)
        });

    private static async Task VerifyDeliveryAsync(ExamSessionMutationHost exams, RefTestManagementContext db,
        ISettingsStore settings, Guid sessionAttempt, string original, string edited)
    {
        var mail = DispatchProxy.Create<IEmailService, InvitationEmailJobHandlerTests.EmailServiceProxy>();
        var capture = (InvitationEmailJobHandlerTests.EmailServiceProxy)(object)mail;
        capture.WasAccepted = true;
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, InvitationEmailJobHandlerTests.NoOpSubscriptionProxy>();
        var clock = exams.Fixture;
        var receipts = new MailDispatchReceiptStore(clock, new EphemeralDataProtectionProvider(), clock);
        var handler = new InvitationEmailJobHandler(mail, db, subscriptions, exams.InvitationProtection,
            NullLogger<InvitationEmailJobHandler>.Instance, timeProvider: clock,
            features: FeatureCreationTests.Access(settings), receipts: receipts);
        var pending = await db.Jobs.Where(j => j.JobType == JobType.InvitationEmail).ToArrayAsync(Ct);
        foreach (var job in pending)
        {
            job.MarkAsProcessing(TimeSpan.FromMinutes(5), clock.Now.UtcDateTime);
            await db.SaveChangesAsync(Ct);
            await handler.HandleAsync(job, Ct);
            Assert.True(capture.Recipient == (job.RefTestId == sessionAttempt ? original : edited));
        }
        Assert.Equal(2, capture.Submissions);
        Assert.Equal(2, await db.RefTests.CountAsync(t => t.InvitationSentAt != null, Ct));
    }
}
