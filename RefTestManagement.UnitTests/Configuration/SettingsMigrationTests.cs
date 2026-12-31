using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsMigrationTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task UpgradeAndIsolatedDowngradeOnlyTouchTheTwoSettingsTables()
    {
        await using var db = new RefTestManagementContext(ExamSessionPersistenceTests.MigrationOptions());
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(Cancellation);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("AddResultPublication", Cancellation);
        var prior = (await db.Database.GetAppliedMigrationsAsync(Cancellation)).ToArray();

        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = Assert.Single(assembly.Migrations,
            entry => entry.Key.EndsWith("_AddApplicationSettings", StringComparison.Ordinal));
        var operations = assembly.CreateMigration(migration.Value, db.Database.ProviderName!);
        string[] tables = ["ApplicationSettings", "SettingsHostObservations"];
        Assert.Equal(tables, operations.UpOperations.OfType<CreateTableOperation>().Select(o => o.Name).Order());
        Assert.All(operations.UpOperations, operation =>
            Assert.True(operation is CreateTableOperation || operation is CreateIndexOperation index
                && tables.Contains(index.Table)));
        Assert.Equal(tables, operations.DownOperations.Select(o => Assert.IsType<DropTableOperation>(o).Name).Order());

        await migrator.MigrateAsync("AddApplicationSettings", Cancellation);
        Assert.False(await db.ApplicationSettings.AnyAsync(Cancellation));
        Assert.False(await db.SettingsHostObservations.AnyAsync(Cancellation));
        await migrator.MigrateAsync("AddResultPublication", Cancellation);
        Assert.Equal(prior, await db.Database.GetAppliedMigrationsAsync(Cancellation));
        await migrator.MigrateAsync("AddApplicationSettings", Cancellation);
        Assert.False(await db.ApplicationSettings.AnyAsync(Cancellation));
        Assert.False(await db.SettingsHostObservations.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task FreshDatabaseAcceptsOnlyOneWriterPerRevisionAndRetainsResetOnRestart()
    {
        var options = ExamSessionPersistenceTests.MigrationOptions();
        await using var db = new RefTestManagementContext(options);
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(Cancellation);
        await db.GetService<IMigrator>().MigrateAsync(cancellationToken: Cancellation);

        EfSettingsStore OpenStore(params IInterceptor[] interceptors)
        {
            var audited = new DbContextOptionsBuilder<RefTestManagementContext>(options)
                .AddInterceptors(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()))
                .AddInterceptors(interceptors)
                .Options;
            return new EfSettingsStore(new SettingsTestFactory(() =>
            {
                var context = new RefTestManagementContext(audited);
                if (db.Database.IsSqlite())
                    context.Database.SetDbConnection(db.Database.GetDbConnection());
                return context;
            }), SettingsBaseline.Default);
        }

        var winner = OpenStore();
        Assert.Equal(0, (await winner.ReadAsync(Cancellation)).Revision);
        // Force competing INSERTs first, then competing UPDATEs against the same revision.
        for (var revision = 0; revision <= 1; revision++)
        {
            var value = 70 + revision;
            var loser = OpenStore(new BeforeWrite(ct =>
                winner.CommitAsync(revision, [new(SettingId.PassingPercentage, new(Number: value))], ct)));
            var conflict = await Assert.ThrowsAsync<SettingsValidationException>(() =>
                loser.CommitAsync(revision,
                    [new(SettingId.PassingPercentage, new(Number: 90)),
                     new(SettingId.FeatureDispatchReports, new(Flag: false))], Cancellation));
            Assert.Equal("STALE", conflict.Code);
            var saved = await OpenStore().ReadAsync(Cancellation);
            Assert.Equal(revision + 1, saved.Revision);
            Assert.Equal(value, saved.Values.Scoring.PassingPercentage);
            Assert.Equal(0, saved.LastReportPauseRevision);
            Assert.Equal(revision + 1, await db.AuditEvents.CountAsync(Cancellation));
        }

        // Force the audit INSERT to violate the real stream/version index on each provider.
        var rejected = OpenStore(new DuplicateAuditVersion());
        await Assert.ThrowsAsync<DbUpdateException>(() => rejected.CommitAsync(2,
            [new(SettingId.PassingPercentage, new(Number: 90)),
             new(SettingId.FeatureDispatchReports, new(Flag: false))], Cancellation));
        var afterFailure = await OpenStore().ReadAsync(Cancellation);
        Assert.Equal(2, afterFailure.Revision);
        Assert.Equal(71, afterFailure.Values.Scoring.PassingPercentage);
        Assert.True(afterFailure.Values.Features[SettingId.FeatureDispatchReports]);
        Assert.Equal(0, afterFailure.LastReportPauseRevision);
        Assert.Equal(2, await db.AuditEvents.CountAsync(Cancellation));

        await winner.CommitAsync(2, [new(SettingId.PassingPercentage, null)], Cancellation);
        var reset = await OpenStore().ReadAsync(Cancellation);
        Assert.Empty(reset.Overrides);
        Assert.Equal(3, reset.Revision);
        Assert.Equal(SettingsBaseline.Default.Values.Scoring, reset.Values.Scoring);
        Assert.Equal(3, await db.AuditEvents.CountAsync(Cancellation));

        // The largest legal combination of current names and values must fit on every provider.
        // Include every enum member so future settings cannot silently outgrow the format.
        var changes = Enum.GetValues<SettingId>().Select(id => new SettingsChange(id, WidestValue(id))).ToArray();
        var written = await winner.CommitAsync(3, changes, Cancellation);
        var restarted = await OpenStore().ReadAsync(Cancellation);
        Assert.Equal(changes.Length, restarted.Overrides.Count);
        Assert.Equal(4, restarted.Revision);
        Assert.Equal(4, restarted.LastReportPauseRevision);
        Assert.Equal(written.LastReportPauseRevision, restarted.LastReportPauseRevision);
        Assert.Equal(written.Values.Features, restarted.Values.Features);
        Assert.Empty(SettingsCommit.Differences(written, restarted));
        var row = await db.ApplicationSettings.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(1, row.FormatVersion);
        Assert.InRange(row.Payload.Length, 1, ApplicationSettings.MaximumPayloadLength);
        var resets = changes.Select(c => new SettingsChange(c.Id, null)).ToArray();
        await winner.CommitAsync(4, resets, Cancellation);
        var restored = await OpenStore().ReadAsync(Cancellation);
        Assert.Empty(restored.Overrides);
        Assert.Equal(5, restored.Revision);
        Assert.Equal(4, restored.LastReportPauseRevision);
        Assert.True(restored.Values.Features[SettingId.FeatureDispatchReports]);
        Assert.Equal(5, await db.AuditEvents.CountAsync(Cancellation));
    }

    private static SettingValue WidestValue(SettingId id) => id switch
    {
        SettingId.EnabledLanguages => new(Languages: ["en", "nl", "de", "fr"]),
        SettingId.StandaloneScore or SettingId.StandaloneReview => new(Mode: PublicationMode.Immediate),
        SettingId.SessionScore or SettingId.SessionReview => new(Mode: PublicationMode.SessionClose),
        SettingId.InCorrect or SettingId.NotAnswered => new(Number: -1),
        _ when SettingCatalog.Get(id).Kind == SettingKind.Boolean => new(Flag: false),
        _ when SettingCatalog.Get(id).Kind == SettingKind.Number => new(Number: SettingCatalog.Get(id).Maximum),
        _ => throw new InvalidOperationException("Specify the largest legal value for the new setting.")
    };

    private sealed class DuplicateAuditVersion : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var audit = Assert.Single(eventData.Context!.ChangeTracker.Entries<AuditEvent>());
            audit.Property(entry => entry.Version).CurrentValue = 1;
            return ValueTask.FromResult(result);
        }
    }

    // Both contexts have read the original version before either one writes. No timing assumptions.
    private sealed class BeforeWrite(Func<CancellationToken, Task> competingWrite) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await competingWrite(cancellationToken);
            return result;
        }
    }
}
