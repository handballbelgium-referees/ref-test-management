using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

internal sealed class SettingsTestFactory(Func<RefTestManagementContext> create)
    : IDbContextFactory<RefTestManagementContext>
{
    public RefTestManagementContext CreateDbContext() => create();

    internal static SettingsTestFactory Audited(SqliteTestDatabase database) => new(() =>
        database.CreateContext(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions())));
}

public sealed class SettingsPersistenceTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task OnlyCommittedEffectiveDispatchStopsInvalidatePreviousReports()
    {
        using var database = SqliteTestDatabase.Create();
        const SettingId id = SettingId.FeatureDispatchReports;
        var defaults = SettingsBaseline.Default;
        var deployment = defaults with
        {
            Values = defaults.Values with { Features = defaults.Values.Features.With(id, false) }
        };
        var factory = SettingsTestFactory.Audited(database);
        var store = new EfSettingsStore(factory, deployment);
        Assert.Equal(0, (await store.ReadAsync(Cancellation)).LastReportPauseRevision);
        var pinned = await store.CommitAsync(0, [new(id, new(Flag: false))], Cancellation);
        Assert.Equal(0, pinned.LastReportPauseRevision);
        var started = await store.CommitAsync(1, [new(id, new(Flag: true))], Cancellation);
        Assert.Equal(0, started.LastReportPauseRevision);

        SettingsChange[] reset = [new(id, null)];
        await Assert.ThrowsAsync<SettingsValidationException>(() =>
            store.CommitReviewedAsync(2, reset, (_, _, _) => throw new SettingsValidationException("FORBIDDEN"),
                Cancellation));
        Assert.Equal(0, (await store.ReadAsync(Cancellation)).LastReportPauseRevision);
        var paused = await store.CommitAsync(2, reset, Cancellation);
        Assert.Empty(paused.Overrides);
        Assert.Equal(3, paused.LastReportPauseRevision);
        var resumed = await store.CommitAsync(3, [new(id, new(Flag: true))], Cancellation);
        Assert.Equal(3, resumed.LastReportPauseRevision);
        await store.CommitAsync(4, [new(SettingId.BatchSize, new(Number: 38))], Cancellation);
        var restarted = new EfSettingsStore(factory, deployment);
        Assert.Equal(3, (await restarted.ReadAsync(Cancellation)).LastReportPauseRevision);
        var secondPause = await restarted.CommitAsync(5, [new(id, new(Flag: false))], Cancellation);
        Assert.Equal(6, secondPause.LastReportPauseRevision);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(2)]
    public async Task InvalidReportPauseRevisionCannotMasqueradeAsAValidSetting(long invalid)
    {
        using var database = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(database), SettingsBaseline.Default);
        await store.CommitAsync(0, [new(SettingId.BatchSize, new(Number: 25))], Cancellation);
        await using var db = database.CreateContext();
        await db.ApplicationSettings.ExecuteUpdateAsync(b =>
            b.SetProperty(s => s.LastReportPauseRevision, invalid), Cancellation);
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() => store.ReadAsync(Cancellation));
        Assert.Equal("CORRUPT", error.Code);
    }

    [Fact]
    public void OversizePayloadIsRejectedBeforeAdvancingTheRevision()
    {
        var row = new ApplicationSettings();
        var payload = new string('x', ApplicationSettings.MaximumPayloadLength + 1);
        Assert.Throws<ArgumentOutOfRangeException>(() => row.Replace(payload,
            [new("Features:DispatchReports", "Set", "True", "False")], pausedReports: true));
        Assert.Equal(0, row.Revision);
        Assert.Equal(0, row.LastReportPauseRevision);
        Assert.Empty(row.DomainEvents);
    }

    [Fact]
    public async Task RestartRetainsOnlyExplicitOverridesAndResetKeepsTheRevision()
    {
        using var database = SqliteTestDatabase.Create();
        var factory = SettingsTestFactory.Audited(database);
        var defaults = SettingsBaseline.Default;
        var store = new EfSettingsStore(factory, defaults);
        var initial = await store.ReadAsync(Cancellation);
        Assert.Equal(0, initial.Revision);
        Assert.Empty(initial.Overrides);
        await using var db = database.CreateContext();
        Assert.False(await db.ApplicationSettings.AnyAsync(Cancellation));

        SettingsChange[] changes =
        [
            new(SettingId.ScheduledDelayMinutes, new(Number: 0)),
            new(SettingId.NegativeScore, new(Flag: false)),
            new(SettingId.EnabledLanguages, new(Languages: ["fr", "en"]))
        ];
        var saved = await store.CommitAsync(0, changes, Cancellation);
        Assert.Equal(1, saved.Revision);
        var stored = await db.ApplicationSettings.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(ApplicationSettings.Stream, stored.Id);
        Assert.Equal(1, stored.FormatVersion);
        using var payload = JsonDocument.Parse(stored.Payload);
        Assert.Equal(changes.Length, payload.RootElement.GetArrayLength());

        var updated = defaults with { Values = defaults.Values with { DelayMinutes = 30 } };
        var restarted = new EfSettingsStore(factory, updated);
        var read = await restarted.ReadAsync(Cancellation);
        Assert.Equal(1, read.Revision);
        Assert.Equal(0, read.Values.DelayMinutes);
        Assert.False(read.Overrides[SettingId.NegativeScore].Flag);
        Assert.Equal(new[] { "fr", "en" }, read.Values.EnabledLanguages);
        Assert.Equal(1, (await restarted.CommitAsync(1, changes, Cancellation)).Revision);

        var resets = changes.Select(c => new SettingsChange(c.Id, null)).ToArray();
        await restarted.CommitAsync(1, resets, Cancellation);
        var reset = await new EfSettingsStore(factory, updated).ReadAsync(Cancellation);
        Assert.Equal(2, reset.Revision);
        Assert.Empty(reset.Overrides);
        Assert.Equal(30, reset.Values.DelayMinutes);
        Assert.Equal("[]", (await db.ApplicationSettings.SingleAsync(Cancellation)).Payload);
        Assert.Equal(2, await db.AuditEvents.CountAsync(Cancellation));
    }

    [Fact]
    public async Task LockShadowsTheStoredOverrideUntilItIsRemoved()
    {
        using var database = SqliteTestDatabase.Create();
        var factory = SettingsTestFactory.Audited(database);
        const SettingId id = SettingId.BatchSize;
        var defaults = SettingsBaseline.Default;
        var unlocked = new EfSettingsStore(factory, defaults);
        await unlocked.CommitAsync(0, [new(id, new(Number: 31))], Cancellation);
        var locked = new EfSettingsStore(factory, defaults with { Locks = defaults.Locks.Add(id) });
        var masked = await locked.ReadAsync(Cancellation);
        Assert.Equal(defaults.Values.BatchSize, masked.Values.BatchSize);
        Assert.Equal(SettingSource.Locked, masked.Source(id));
        await Assert.ThrowsAsync<SettingsValidationException>(() =>
            locked.CommitAsync(1, [new(id, null)], Cancellation));
        await locked.CommitAsync(1, [new(SettingId.PassingPercentage, new(Number: 75))], Cancellation);
        var restored = await unlocked.ReadAsync(Cancellation);
        Assert.Equal(2, restored.Revision);
        Assert.Equal(31, restored.Values.BatchSize);
    }

    [Theory]
    [InlineData("invalid")]
    [InlineData("null")]
    [InlineData("[null]")]
    [InlineData("[{}]")]
    [InlineData("[{\"Id\":999,\"Value\":{\"Number\":42}}]")]
    [InlineData("[{\"Id\":\"Unknown\",\"Value\":{\"Number\":42}}]")]
    [InlineData("[{\"Id\":\"PassingPercentage,InCorrect\",\"Value\":{\"Number\":0}}]")]
    [InlineData("[{\"Id\":\"SessionScore\",\"Value\":{\"Mode\":\"Immediate,Manual\"}}]")]
    [InlineData("[{\"Id\":\"PassingPercentage\",\"Value\":null}]")]
    [InlineData("[{\"Id\":\"BatchSize\",\"Value\":{\"Number\":101}}]")]
    [InlineData("[{\"Id\":\"BatchSize\",\"Value\":{\"Number\":1,\"Number\":2}}]")]
    public async Task MalformedPayloadBlocksReadsAndCannotBeOverwritten(string payload)
    {
        using var database = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(database), SettingsBaseline.Default);
        await store.CommitAsync(0, [new(SettingId.PassingPercentage, new(Number: 60))], Cancellation);
        await using var db = database.CreateContext();
        await db.ApplicationSettings.ExecuteUpdateAsync(b => b.SetProperty(s => s.Payload, payload), Cancellation);
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() => store.ReadAsync(Cancellation));
        Assert.Equal("CORRUPT", error.Code);
        await Assert.ThrowsAsync<SettingsValidationException>(() =>
            store.CommitAsync(1, [new(SettingId.PassingPercentage, null)], Cancellation));
        var unchanged = await db.ApplicationSettings.SingleAsync(Cancellation);
        Assert.Equal(payload, unchanged.Payload);
        Assert.Equal(1, unchanged.Revision);
        Assert.Equal(1, await db.AuditEvents.CountAsync(Cancellation));
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("format")]
    public async Task InvalidStoredShapeFailsClosedEvenWithAValidEntry(string defect)
    {
        using var database = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(database), SettingsBaseline.Default);
        await store.CommitAsync(0, [new(SettingId.BatchSize, new(Number: 25))], Cancellation);
        await using var db = database.CreateContext();
        var saved = await db.ApplicationSettings.SingleAsync(Cancellation);
        if (defect == "format")
            await db.ApplicationSettings.ExecuteUpdateAsync(b => b.SetProperty(s => s.FormatVersion, 999), Cancellation);
        else
        {
            using var document = JsonDocument.Parse(saved.Payload);
            var entry = document.RootElement[0].GetRawText();
            var payload = defect == "duplicate"
                ? $"[{entry},{entry}]"
                : $"[{entry[..^1]},\"unexpected\":true}}]";
            await db.ApplicationSettings.ExecuteUpdateAsync(b => b.SetProperty(s => s.Payload, payload), Cancellation);
        }
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() => store.ReadAsync(Cancellation));
        Assert.Equal("CORRUPT", error.Code);
    }
}
