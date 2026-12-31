using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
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
        await db.GetService<IMigrator>().MigrateAsync("AddApplicationSettings", Cancellation);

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
                loser.CommitAsync(revision, [new(SettingId.PassingPercentage, new(Number: 90))], Cancellation));
            Assert.Equal("STALE", conflict.Code);
            var saved = await OpenStore().ReadAsync(Cancellation);
            Assert.Equal(revision + 1, saved.Revision);
            Assert.Equal(value, saved.Values.Scoring.PassingPercentage);
            Assert.Equal(revision + 1, await db.AuditEvents.CountAsync(Cancellation));
        }

        // Force the audit INSERT to violate the real stream/version index on each provider.
        var rejected = OpenStore(new DuplicateAuditVersion());
        await Assert.ThrowsAsync<DbUpdateException>(() => rejected.CommitAsync(2,
            [new(SettingId.PassingPercentage, new(Number: 90))], Cancellation));
        var afterFailure = await OpenStore().ReadAsync(Cancellation);
        Assert.Equal(2, afterFailure.Revision);
        Assert.Equal(71, afterFailure.Values.Scoring.PassingPercentage);
        Assert.Equal(2, await db.AuditEvents.CountAsync(Cancellation));

        await winner.CommitAsync(2, [new(SettingId.PassingPercentage, null)], Cancellation);
        var reset = await OpenStore().ReadAsync(Cancellation);
        Assert.Empty(reset.Overrides);
        Assert.Equal(3, reset.Revision);
        Assert.Equal(SettingsBaseline.Default.Values.Scoring, reset.Values.Scoring);
        Assert.Equal(3, await db.AuditEvents.CountAsync(Cancellation));
    }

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
