using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureAuthorizationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(FeatureTemplates)]
    [InlineData(FeatureManageParticipantGroups)]
    [InlineData(FeatureImportParticipantGroups)]
    public async Task OptionalLibrariesRequireAnExplicitOptInAndDoNotSurviveAResetOrHostDrift(SettingId feature)
    {
        using var db = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(db), SettingsBaseline.Default);
        var status = Healthy;
        var access = new FeatureAccess(store, (_, _) => Task.FromResult(status));
        var initial = await access.ReadAsync(Ct);
        Assert.Equal(FeatureAccess.Disabled, Assert.Throws<SettingsValidationException>(() =>
            FeatureAccess.Require(initial.Values.Features, feature)).Code);
        await store.CommitAsync(0, [new(feature, new(Flag: true))], Ct);
        FeatureAccess.Require((await access.ReadAsync(Ct)).Values.Features, feature);
        status = Healthy with { Drift = true };
        Assert.Null(await access.TryReadAsync(Ct));
        status = Healthy;
        await store.CommitAsync(1, [new(feature, null)], Ct);
        var reset = await access.ReadAsync(Ct);
        Assert.False(reset.Values.Features.Available(feature));
        Assert.True(reset.Values.Features.Available(FeatureCreateStandalone));
    }

    [Fact]
    public async Task EachBoundaryObservesNewWritesButAnAdmittedBatchKeepsItsSnapshot()
    {
        using var db = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(db), SettingsBaseline.Default);
        var access = new FeatureAccess(store, (_, _) => Task.FromResult(Healthy));
        var admitted = await access.ReadAsync(Ct);
        await store.CommitAsync(0, [new(FeatureCreateStandalone, new(Flag: false))], Ct);
        var next = await access.ReadAsync(Ct);
        FeatureAccess.Require(admitted.Values.Features, FeatureCreateStandalone, FeatureCreateBatch);
        var refusal = Assert.Throws<SettingsValidationException>(() =>
            FeatureAccess.Require(next.Values.Features, FeatureCreateSessions, FeatureCreateBatch));
        Assert.Equal(FeatureAccess.Disabled, MutationErrorHandling.GetErrorCode(refusal));
        Assert.DoesNotContain("CreateBatch", MutationErrorHandling.GetUserSafeMessage(refusal));
        Assert.True(next.Values.Features[FeatureCreateBatch]);
        Assert.True(next.Values.Features.Available(FeatureCreateSessions));
        await store.CommitAsync(1, [new(FeatureCreateStandalone, null)], Ct);
        FeatureAccess.Require((await access.ReadAsync(Ct)).Values.Features, FeatureCreateBatch);
    }

    [Fact]
    public async Task UnconfirmedInventoryAndReadFailuresAreClosedEvenForAnInitiallyEnabledSwitch()
    {
        using var db = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(db), SettingsBaseline.Default);
        foreach (var inventory in new SettingsHostStatus?[]
                 { Healthy with { CanEdit = false }, Healthy with { Drift = true }, null })
        {
            var access = new FeatureAccess(store, (_, _) =>
                Task.FromResult(inventory ?? throw new InvalidOperationException("private provider failure")));
            var error = await Assert.ThrowsAsync<SettingsValidationException>(() => access.ReadAsync(Ct));
            Assert.Equal(FeatureAccess.Unavailable, error.Code);
            Assert.Null(error.InnerException);
            Assert.Null(await access.TryReadAsync(Ct));
        }
        var pendingRestart = new FeatureAccess(store, (_, _) => Task.FromResult(Healthy with { PendingRestart = true }));
        Assert.NotNull(await pendingRestart.TryReadAsync(Ct));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pendingRestart.TryReadAsync(new CancellationToken(true)));
    }

    private static SettingsHostStatus Healthy => new(true, false, 1, 1, 1, 1, 10, 5, false);
}
