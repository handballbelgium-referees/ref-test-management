using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PrivacyNoticeMigrationTests
{
    private const string Previous = "AddMailboxReviewRequirements";
    private const string Current = "AddPrivacyNoticeEditions";

    [Fact]
    public async Task EmptyInstallCreatesOnlyTheArchiveAndEvidenceAndCanBeRehearsedAgain()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        AssertProvider(db);
        Assert.False(db.Database.HasPendingModelChanges());
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = Assert.Single(assembly.Migrations,
            entry => entry.Key.EndsWith("_" + Current, StringComparison.Ordinal));
        var operations = assembly.CreateMigration(migration.Value, db.Database.ProviderName!).UpOperations;
        var tables = operations.OfType<CreateTableOperation>().ToDictionary(t => t.Name);
        Assert.Equal(["PrivacyNoticeEditions", "RefTestNoticeEvidence"], tables.Keys.Order());
        Assert.All(operations, o => Assert.True(o is CreateTableOperation ||
            o is CreateIndexOperation index && tables.ContainsKey(index.Table)));
        var editions = tables["PrivacyNoticeEditions"];
        Assert.Empty(editions.ForeignKeys);
        var evidence = tables["RefTestNoticeEvidence"];
        Assert.Equal(["AcceptedAtUtc", "EditionId", "Id", "Language", "OfferedRevision", "Purpose", "RefTestId",
                "ReplayKey", "StartedAtUtc", "Version"],
            evidence.Columns.Select(c => c.Name).Order(StringComparer.Ordinal));
        Assert.False(Assert.Single(evidence.Columns, c => c.Name == "ReplayKey").IsNullable);
        Assert.True(Assert.Single(evidence.Columns, c => c.Name == "OfferedRevision").IsNullable);
        Assert.Contains(evidence.ForeignKeys, fk => fk.PrincipalTable == editions.Name &&
            fk.Columns is ["EditionId"] && fk.OnDelete is ReferentialAction.Restrict or ReferentialAction.NoAction);
        Assert.Contains(evidence.ForeignKeys, fk => fk.PrincipalTable == "RefTests" &&
            fk.Columns is ["RefTestId"] && fk.OnDelete == ReferentialAction.Cascade);
        var indexes = operations.OfType<CreateIndexOperation>().ToArray();
        Assert.Contains(indexes, i => i.Table == editions.Name && i.IsUnique && i.Columns is ["NoticeVersion"]);
        Assert.Contains(indexes, i => i.Table == editions.Name && i.IsUnique && i.Columns is ["EffectiveDate"]);
        Assert.Contains(indexes, i => i.Table == evidence.Name && i.IsUnique && i.Columns is ["RefTestId", "ReplayKey"]);
        Assert.Contains(indexes, i => i.Table == evidence.Name &&
            i.Columns is ["RefTestId", "Purpose", "OfferedRevision"]);

        // Only exercise the lossy reverse migration before either table holds any evidence.
        Assert.False(await db.PrivacyNoticeEditions.AnyAsync(ct));
        Assert.False(await db.RefTestNoticeEvidence.AnyAsync(ct));
        var history = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous, ct);
        Assert.DoesNotContain(migration.Key, await db.Database.GetAppliedMigrationsAsync(ct));
        await migrator.MigrateAsync(cancellationToken: ct);
        Assert.Equal(history, await db.Database.GetAppliedMigrationsAsync(ct));
        Assert.False(await db.PrivacyNoticeEditions.AnyAsync(ct));
        Assert.False(await db.RefTestNoticeEvidence.AnyAsync(ct));
    }

    [Fact]
    public async Task UpgradePreservesPendingRunningAndCompletedAttemptsWithoutInventingEvidence()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, Previous);
        var db = database.Db;
        AssertProvider(db);
        var now = new DateTime(2028, 2, 29, 10, 30, 0, DateTimeKind.Utc);
        var title = RefTestTitle.Create("Legacy fixture");
        RefTest Attempt()
        {
            var attempt = RefTest.Create(title.Id, "Synthetic", "Exam", "exam@example.invalid",
                1, 15, ["q1"], false, false, now: now, scoringPolicy: RefTestScoringPolicy.Confirm(new(), now));
            attempt.FreezePublication(RefTestPublicationDefaults.Freeze(false, now));
            attempt.AcceptPrivacyNotice("legacy", now);
            return attempt;
        }

        var pending = Attempt();
        var running = Attempt();
        var completed = Attempt();
        running.Start("legacy", now);
        completed.Start("legacy", now);
        completed.Complete(1, 1, 1, 100, [], [], [], now: now.AddMinutes(1));
        var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
        await using (var seed = await factory.CreateDbContextAsync(ct))
        {
            seed.AddRange(title, pending, running, completed);
            await seed.SaveChangesAsync(ct);
        }

        var audits = db.AuditEvents.AsNoTracking().OrderBy(e => e.Id)
            .Select(e => new { e.Id, e.StreamId, e.Version, e.Type, e.Timestamp });
        var before = await audits.ToListAsync(ct);
        Assert.NotEmpty(before);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Current, ct);
        await migrator.MigrateAsync(Current, ct);
        Assert.Equal(before, await audits.ToListAsync(ct));
        Assert.False(await db.PrivacyNoticeEditions.AnyAsync(ct));
        Assert.False(await db.RefTestNoticeEvidence.AnyAsync(ct));
        var stored = await db.RefTests.AsNoTracking().ToDictionaryAsync(t => t.Id, ct);
        Assert.Equal(3, stored.Count);
        foreach (var original in new[] { pending, running, completed })
        {
            var read = stored[original.Id];
            Assert.Equal(original.Version, read.Version);
            Assert.Equal(original.Status, read.Status);
            Assert.Equal(original.StartedAt, read.StartedAt);
            Assert.Equal(original.CompletedAt, read.CompletedAt);
            Assert.Equal(original.CompletionId, read.CompletionId);
            Assert.Equal(original.ScoringPolicy, read.ScoringPolicy);
            Assert.Equal(original.PublicationPolicy, read.PublicationPolicy);
            Assert.True(original.Token == read.Token);
            Assert.Equal("legacy", read.PrivacyNoticeVersion);
            Assert.Equal(now, read.PrivacyNoticeAcceptedAt);
        }
    }

    internal static void AssertProvider(RefTestManagementContext db)
    {
        var selected = Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER") ?? "SQLite";
        var expected = selected switch
        {
            "SQLite" => "Microsoft.EntityFrameworkCore.Sqlite",
            "SqlServer" => "Microsoft.EntityFrameworkCore.SqlServer",
            "PostgreSQL" => "Npgsql.EntityFrameworkCore.PostgreSQL",
            "MySQL" => "MySql.EntityFrameworkCore",
            _ => throw new InvalidOperationException("Unknown test provider.")
        };
        Assert.Equal(expected, db.Database.ProviderName);
        Assert.Equal($"RefTestManagement.Migrations.{selected}", db.GetService<IMigrationsAssembly>().Assembly.GetName().Name);
    }
}
