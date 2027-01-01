using System.Data.Common;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Simulates independent host leases and transaction order on one migrated database per test.</summary>
public sealed class ParticipantGroupReleaseTests
{
    private static IDbContextFactory<RefTestManagementContext> Factory(TemplateDatabase database,
        params IInterceptor[] interceptors) =>
        database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
            .. interceptors]);

    [Fact]
    public async Task SplitHostsRejectAnOlderWorkerBetweenPreviewAndCommitAndKeepLegacyClientsStable()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var factory = Factory(database);
        var clock = new GroupStoreFixture(database);
        var baseline = SettingsBaseline.Default with
        {
            ExpectedHosts = ["Api", "Api", "Worker", "Worker"],
            Values = SettingsBaseline.Default.Values with { Features = FeatureSelection.Defaults.With(FeatureTemplates, true) }
        };
        var hosts = baseline.ExpectedHosts.Select(role =>
            (Role: role, Lease: new SettingsHostStore(factory, baseline, clock))).ToArray();
        var stores = hosts.Select(host => new EfSettingsStore(factory, baseline, host.Lease)).ToArray();
        var startup = await stores[0].ReadAsync(ct);
        var protector = new EphemeralDataProtectionProvider().CreateProtector(nameof(ParticipantGroupReleaseTests));
        ChangeSettingsHandler Editor(int api) => new(stores[api], clock, "operator", _ => Task.FromResult(true),
            protector.Protect, protector.Unprotect, hosts[api].Lease.StatusAsync);
        async Task ReportAsync()
        {
            foreach (var (role, lease) in hosts)
                await lease.HeartbeatAsync(lease.ProcessId, role, startup, ct);
        }

        await ReportAsync();
        clock.Now = clock.Now.AddSeconds(30);
        await ReportAsync();
        Assert.Equal(4, SettingsHostStatus.CatalogVersion);
        Assert.Equal(4, await database.Db.SettingsHostObservations.CountAsync(h => h.CatalogVersion == 4, ct));
        // The fixture's audit interceptor records host lease changes during setup.
        // Compare the entire stream around the refused edit, before any more heartbeats.
        var audits = database.Db.AuditEvents.OrderBy(e => e.SeqId).Select(e => new { e.Id, e.Type });
        var before = await audits.ToArrayAsync(ct);
        Assert.DoesNotContain(before, e => e.Type == "ApplicationSettingsChanged");
        SettingsChange[] enable =
        [
            new(FeatureManageParticipantGroups, new(Flag: true)),
            new(FeatureImportParticipantGroups, new(Flag: true))
        ];
        var review = await Editor(0).PreviewAsync(0, enable, ct);
        Assert.Null(review.Queues);
        // A rolling deployment can leave a fresh lease from an incompatible worker.
        var worker = hosts[^1].Lease;
        await database.Db.SettingsHostObservations.Where(host => host.Id == worker.ProcessId)
            .ExecuteUpdateAsync(set => set.SetProperty(host => host.CatalogVersion, 3), ct);
        Assert.True((await hosts[0].Lease.StatusAsync(startup, ct)).Drift);
        var refusal = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            Editor(1).ApplyAsync(0, enable, review.Confirmation, ct));
        Assert.Equal("HOSTS", refusal.Code);
        Assert.Equal(0, (await stores[0].ReadAsync(ct)).Revision);
        Assert.Equal(before, await audits.ToArrayAsync(ct));
        Assert.False(await database.Db.ApplicationSettings.AnyAsync(ct));

        await worker.RemoveAsync(worker.ProcessId, ct);
        await ReportAsync();
        Assert.False((await hosts[1].Lease.StatusAsync(startup, ct)).CanEdit);
        clock.Now = clock.Now.AddSeconds(30);
        await ReportAsync();
        var fresh = await Editor(0).PreviewAsync(0, enable, ct);
        await Editor(1).ApplyAsync(0, enable, fresh.Confirmation, ct);
        Assert.Equal(1, await database.Db.AuditEvents.CountAsync(e => e.Type == "ApplicationSettingsChanged", ct));
        var grants = new HashSet<string> { Permissions.Superadmin };
        async Task<StaffCapabilities> Client(int api, int version) =>
            await StaffCapabilities.ForAsync(grants, (await stores[api].ReadAsync(ct)).Values.Features, version);
        var old = await Client(0, 2);
        var prior = await Client(1, 3);
        var current = await Client(0, 4);
        Assert.Equal(prior.Actions.Order(), old.Actions.Append("Templates").Order());
        Assert.Equal(current.Actions.Order(), prior.Actions.Concat(["ManageParticipantGroups", "ImportParticipantGroups"]).Order());
        foreach (var store in stores)
        {
            var active = await store.ReadAsync(ct);
            Assert.Equal(1, active.Revision);
            Assert.True(active.Values.Features.Available(FeatureManageParticipantGroups));
            Assert.True(active.Values.Features.Available(FeatureImportParticipantGroups));
        }

        SettingsChange[] rollback = [new(FeatureManageParticipantGroups, null), new(FeatureImportParticipantGroups, null)];
        var restore = await Editor(1).PreviewAsync(1, rollback, ct);
        await Editor(0).ApplyAsync(1, rollback, restore.Confirmation, ct);
        Assert.Equal(prior.Actions, (await Client(0, 4)).Actions);
        Assert.Equal(old.Actions, (await Client(1, 2)).Actions);
        Assert.Equal(2, await database.Db.AuditEvents.CountAsync(e => e.Type == "ApplicationSettingsChanged", ct));
        Assert.False(await database.Db.Jobs.AnyAsync(ct));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task WithdrawalAndTwoExpiryWorkersResolveEachMembershipOnceWithBothSwitchesOff(
        bool confirmFirst, bool becameShared)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var factory = Factory(database);
        var settings = await new EfSettingsStore(factory, SettingsBaseline.Default).ReadAsync(ct);
        Assert.False(settings.Values.Features[FeatureManageParticipantGroups]);
        Assert.False(settings.Values.Features[FeatureImportParticipantGroups]);
        var cutoff = new DateTime(2028, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var clock = new GroupStoreFixture(database) { Now = cutoff.AddMinutes(-1) };
        var provider = new EphemeralDataProtectionProvider();
        var protection = new PersonalDataExportKeyProtection(provider);
        await using var api = await factory.CreateDbContextAsync(ct);
        var withdrawal = new PrivacyWithdrawalRequestService(api,
            new JobEnqueueService(api, new RefTestInvitationTokenProtection(provider), NullLogger<JobEnqueueService>.Instance),
            protection, new RefTestSessionTokenService(provider, clock), new PrivacyChallengeConfiguration(),
            new BackgroundJobConfiguration(), NullLogger<PrivacyWithdrawalRequestService>.Instance, clock);
        var contact = ParticipantContact.Create("Synthetic", "Entry", "fixture@example.invalid");
        var expiring = ParticipantGroup.Create("First", cutoff.AddMonths(-12));
        expiring.Add(1, contact, true, false, cutoff.AddMonths(-12));
        api.ParticipantGroups.Add(expiring);
        await api.SaveChangesAsync(ct);
        await withdrawal.RequestAsync(contact.Email, ct);
        var delivery = await database.Db.PrivacyWithdrawalChallenges.AsNoTracking()
            .Select(c => c.ProtectedDeliveryKey).SingleAsync(ct);
        var key = protection.Unprotect(Assert.IsType<string>(delivery));

        // A new membership arrives after verification was requested. Expiry of the
        // original must never transfer the challenge to a different mailbox user.
        var recent = ParticipantGroup.Create("Second", clock.Now);
        var member = recent.Add(1, ParticipantContact.Create(becameShared ? "Another" : contact.FirstName,
            contact.LastName, contact.MailboxKey), true, false, clock.Now);
        api.ParticipantGroups.Add(recent);
        await api.SaveChangesAsync(ct);
        clock.Now = cutoff;
        var worker = new ParticipantGroupPrivacyService(factory, clock);
        var confirmed = false;
        var cleanup = (-1, -1);
        var barrier = new BeforeExpiry(async () =>
        {
            if (confirmFirst) confirmed = await withdrawal.ConfirmAsync(key, ct);
            cleanup = await worker.ExpireAsync(ct);
            if (!confirmFirst) confirmed = await withdrawal.ConfirmAsync(key, ct);
        });
        var staleWorker = new ParticipantGroupPrivacyService(Factory(database, barrier), clock);
        Assert.Equal((0, 0), await staleWorker.ExpireAsync(ct));
        Assert.Equal(!becameShared, confirmed);
        Assert.Equal((confirmFirst && !becameShared ? 0 : 1, 0), cleanup);
        Assert.False(await withdrawal.ConfirmAsync(key, ct));
        Assert.Equal((0, 0), await worker.ExpireAsync(ct));

        var read = database.Db;
        var survivors = await read.ParticipantGroupMembers.Select(m => m.Id).ToArrayAsync(ct);
        if (becameShared) Assert.Equal(member.Id, Assert.Single(survivors));
        else Assert.Empty(survivors);
        var outcomes = await read.AuditEvents.Where(e =>
            e.Type == "ParticipantGroupWithdrawn" || e.Type == "ParticipantGroupExpired").ToArrayAsync(ct);
        Assert.Equal(becameShared ? 1 : 2, outcomes.Length);
        Assert.Distinct(outcomes.Select(e => e.StreamId));
        Assert.Equal(cleanup.Item1, outcomes.Count(e => e.Type == "ParticipantGroupExpired"));
        Assert.All(outcomes.Where(e => e.Type == "ParticipantGroupWithdrawn"),
            e => Assert.Equal("Verified participant", e.ActorName));
        Assert.False(await read.PrivacyWithdrawalChallenges.AnyAsync(c =>
            c.KeyHash != null || c.ProtectedDeliveryKey != null || c.Email != string.Empty, ct));
        Assert.False(await read.PrivacyWithdrawalBatches.AnyAsync(ct));
        Assert.Equal(JobType.PrivacyWithdrawalChallengeEmail, await read.Jobs.Select(j => j.JobType).SingleAsync(ct));
    }

    // Let a second worker and the API commit after candidate discovery and before
    // the first worker opens its transaction. No provider-specific locks or sleeps.
    private sealed class BeforeExpiry(Func<Task> compete) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            await compete();
            return result;
        }
    }
}
