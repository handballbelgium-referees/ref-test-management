using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Approval;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.SessionStartFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercises the switch boundary across the editor, durable store and existing work.</summary>
public sealed class FeatureReleaseTests
{
    private static SettingsChange[] Switches(bool reset) => FeatureCatalog.All
        .Select(feature => new SettingsChange(feature.Id, reset ? null : new(Flag: false))).ToArray();

    [Fact]
    public void BothReportProducersAndDispatchersRequireTheRecipientPolicy()
    {
        var recipients = Assert.Single(SettingCatalog.All, item => item.Key == "ReportConfiguration:RecipientEmails");
        Assert.Equal(SettingConsumer.Both, recipients.Consumer);
        Assert.Equal(SettingAccess.Impact, recipients.Access);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SingleDecisionsRemainAvailableWithAllOptionalFeaturesOff(bool disable)
    {
        await using var api = await ExamSessionMutationHost.StartAsync();
        var clock = api.Fixture;
        using var created = await api.SubmitAsync("createExamSession", ExamSessionMutationHost.CreateInput(2),
            Permissions.RefTests.Create, Permissions.RefTests.CreateExamSession);
        Assert.Empty(GraphQlErrors(created));
        await using var db = clock.CreateDbContext();
        var pending = await db.RefTests.Where(r => r.Status == RefTestStatus.PendingApproval).ToArrayAsync(Cancellation);
        Assert.Equal(2, pending.Length);
        // Ensure both decisions have a notification destination, independent of the test identity.
        foreach (var row in pending)
            db.Entry(row).Property(r => r.CreatorEmail).CurrentValue = Participant.Email;
        await db.SaveChangesAsync(Cancellation);

        var store = new EfSettingsStore(clock, SettingsBaseline.Default);
        if (disable) await store.CommitAsync(0, Switches(false), Cancellation);
        var features = FeatureCreationTests.Access(store);
        var jobs = new JobEnqueueService(db, api.InvitationProtection, NullLogger<JobEnqueueService>.Instance, clock);
        var http = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        var approved = await RefTestApprovalMutations.ApproveRefTestsAsync(new([pending[0].Id]), db,
            jobs, Subscriptions(), http, NullLoggerFactory.Instance, Cancellation, clock, features: features);
        var rejected = await RefTestApprovalMutations.RejectRefTestsAsync(new([pending[1].Id], "Fixture decision"), db,
            jobs, Subscriptions(), http, NullLoggerFactory.Instance, Cancellation, clock, features);
        Assert.Equal(1, approved.SuccessfullyApproved);
        Assert.Equal(1, rejected.SuccessfullyRejected);

        await using var read = clock.CreateDbContext();
        Assert.Equal(1, await read.RefTests.CountAsync(t => t.Status == RefTestStatus.Pending, Cancellation));
        Assert.Equal(1, await read.RefTests.CountAsync(t => t.Status == RefTestStatus.Rejected, Cancellation));
        Assert.Equal(disable ? 0 : 2, await read.Jobs.CountAsync(j => j.JobType == JobType.ApprovalDecisionEmail, Cancellation));
        // Enrollment predates the pause. The invitation is owed even while handoff is held.
        var invite = await read.Jobs.SingleAsync(j => j.JobType == JobType.InvitationEmail, Cancellation);
        Assert.Equal(pending[0].Id, invite.RefTestId);
    }

    [Fact]
    public async Task ReviewedShutdownAndRestorePreserveExistingExamRetryAndOrdinaryOverrides()
    {
        await using var api = await ExamSessionMutationHost.StartAsync();
        var clock = api.Fixture;
        var hosts = new SettingsHostStore(clock, SettingsBaseline.Default, clock);
        var store = new EfSettingsStore(clock, SettingsBaseline.Default, hosts);
        var startup = await store.ReadAsync(Cancellation);
        await hosts.HeartbeatAsync(hosts.ProcessId, "All", startup, Cancellation);
        clock.Now = clock.Now.AddSeconds(30);
        await hosts.HeartbeatAsync(hosts.ProcessId, "All", startup, Cancellation);
        var protector = new EphemeralDataProtectionProvider().CreateProtector(nameof(FeatureReleaseTests));
        var editor = new ChangeSettingsHandler(store, clock, "operator", _ => Task.FromResult(true),
            protector.Protect, protector.Unprotect, hosts.StatusAsync);

        async Task ReviewAsync(long revision, SettingsChange[] changes)
        {
            var preview = await editor.PreviewAsync(revision, changes, Cancellation);
            await editor.ApplyAsync(revision, changes, preview.Confirmation, Cancellation);
        }

        await ReviewAsync(0, [new(SettingId.PassingPercentage, new(Number: 71))]);
        api.FailInvitation = 2;
        var input = ExamSessionMutationHost.CreateInput(2);
        using var response = await api.SubmitAsync("createExamSession", input, Permissions.RefTests.All);
        Assert.Empty(GraphQlErrors(response));
        var original = response.RootElement.GetProperty("data").GetProperty("createExamSession")
            .GetProperty("examSessionReceipt");
        var failed = original.GetProperty("rows")[1];
        Assert.Equal("INVITATION", failed.GetProperty("failure").GetString());

        await ReviewAsync(1, Switches(false));
        var stopped = await store.ReadAsync(Cancellation);
        Assert.All(FeatureCatalog.All, f => Assert.False(stopped.Values.Features[f.Id]));
        Assert.Equal(2, stopped.LastReportPauseRevision);
        Assert.False((await hosts.StatusAsync(stopped, Cancellation)).PendingRestart);

        using var replay = await api.SubmitAsync("createExamSession", input, Permissions.RefTests.All);
        Assert.Empty(GraphQlErrors(replay));
        Assert.True(replay.RootElement.GetProperty("data").GetProperty("createExamSession")
            .GetProperty("examSessionReceipt").GetProperty("replayed").GetBoolean());
        var retry = new
        {
            sessionId = original.GetProperty("sessionId").GetGuid(), requestId = Guid.NewGuid(),
            rows = new[] { new { entryId = failed.GetProperty("entryId").GetGuid(), expectedVersion = 1L,
                firstName = Participant.FirstName, lastName = Participant.LastName, email = Participant.Email } }
        };
        using var recovered = await api.SubmitAsync("retryExamSessionEntries", retry, Permissions.RefTests.All);
        Assert.Empty(GraphQlErrors(recovered));
        Assert.Equal(1, recovered.RootElement.GetProperty("data").GetProperty("retryExamSessionEntries")
            .GetProperty("examSessionReceipt").GetProperty("accepted").GetInt32());

        await ReviewAsync(2, Switches(true));
        var restored = await new EfSettingsStore(clock, SettingsBaseline.Default).ReadAsync(Cancellation);
        Assert.Equal(3, restored.Revision);
        Assert.Equal(2, restored.LastReportPauseRevision);
        Assert.Equal(FeatureSelection.Defaults, restored.Values.Features);
        Assert.Equal(SettingId.PassingPercentage, Assert.Single(restored.Overrides).Key);
        await using var read = clock.CreateDbContext();
        var attempts = await read.RefTests.ToListAsync(Cancellation);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, t => Assert.Equal(71, t.ScoringPolicy!.Rules.PassingPercentage));
        Assert.Equal(3, await read.AuditEvents.CountAsync(e => e.Type == "ApplicationSettingsChanged", Cancellation));
    }
}
