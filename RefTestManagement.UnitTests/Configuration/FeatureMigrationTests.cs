using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureMigrationTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private static readonly DateTime Now = new(2026, 12, 31, 10, 0, 0, DateTimeKind.Utc);
    private const string Override = """[{"Id":"PassingPercentage","Value":{"Number":71}}]""";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OriginalColumnListsWorkBeforeAndAfterUpgrade(bool insertBeforeUpgrade)
    {
        var options = ExamSessionPersistenceTests.MigrationOptions();
        await using var db = new RefTestManagementContext(options);
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(Cancellation);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(insertBeforeUpgrade ? "AddApplicationSettings" : "AddFeatureDeliveryControls",
            Cancellation);

        var jobId = Guid.NewGuid();
        var attemptId = Guid.NewGuid();
        var payload = JsonSerializer.Serialize(new InvitationEmailPayload(attemptId, new string('A', 64)));
        await InsertLegacyAsync(db, "ApplicationSettings", ("Id", ApplicationSettings.Stream),
            ("Revision", 7L), ("FormatVersion", 1), ("Payload", Override));
        await InsertLegacyAsync(db, "Jobs", ("Id", jobId), ("Version", 3L), ("JobType", "InvitationEmail"),
            ("Payload", payload), ("Status", "Pending"), ("Attempts", 2), ("CreatedAt", Now),
            ("ExecuteAfter", Now.AddMinutes(10)), ("RefTestId", attemptId));

        if (insertBeforeUpgrade)
            await migrator.MigrateAsync("AddFeatureDeliveryControls", Cancellation);

        var row = await db.ApplicationSettings.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(0, row.LastReportPauseRevision);
        Assert.Equal(Override, row.Payload);
        var store = new EfSettingsStore(new SettingsTestFactory(() =>
        {
            var context = new RefTestManagementContext(options);
            if (db.Database.IsSqlite())
                context.Database.SetDbConnection(db.Database.GetDbConnection());
            return context;
        }), SettingsBaseline.Default);
        var snapshot = await store.ReadAsync(Cancellation);
        Assert.Equal(7, snapshot.Revision);
        Assert.Equal(71, snapshot.Values.Scoring.PassingPercentage);
        Assert.Single(snapshot.Overrides);
        Assert.All(FeatureCatalog.All, feature =>
            Assert.Equal(feature.DefaultEnabled, snapshot.Values.Features[feature.Id]));
        Assert.False(snapshot.Values.Features[SettingId.FeatureTemplates]);
        Assert.False(snapshot.Values.Features[SettingId.FeatureManageParticipantGroups]);
        Assert.False(snapshot.Values.Features[SettingId.FeatureImportParticipantGroups]);

        var job = await db.Jobs.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(jobId, job.Id);
        Assert.Equal(3, job.Version);
        Assert.Equal(JobType.InvitationEmail, job.JobType);
        Assert.Equal(payload, job.Payload);
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(2, job.Attempts);
        Assert.Equal(Now, job.CreatedAt);
        Assert.Equal(Now.AddMinutes(10), job.ExecuteAfter);
        Assert.Equal(attemptId, job.RefTestId);
        Assert.Equal(JobDisposition.None, job.Disposition);
        Assert.Null(job.HeldUntil);
        Assert.Null(job.ProtectedRecipientKey);
        Assert.False(await db.MailDispatchReceipts.AnyAsync(Cancellation));

        // Clear tracking between attempts to test the database constraint and cascade independently of EF.
        var slot = new string('B', 64);
        db.MailDispatchReceipts.Add(MailDispatchReceipt.Create(jobId, slot, Now));
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();
        db.MailDispatchReceipts.Add(MailDispatchReceipt.Create(jobId, slot, Now.AddMinutes(1)));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(Cancellation));
        db.ChangeTracker.Clear();
        await using (var competing = new RefTestManagementContext(options))
        {
            if (db.Database.IsSqlite())
                competing.Database.SetDbConnection(db.Database.GetDbConnection());
            var winner = await db.MailDispatchReceipts.SingleAsync(Cancellation);
            var loser = await competing.MailDispatchReceipts.SingleAsync(Cancellation);
            winner.Transition(DispatchState.Reserved, Now.AddMinutes(2));
            loser.Transition(DispatchState.Reserved, Now.AddMinutes(2));
            await db.SaveChangesAsync(Cancellation);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => competing.SaveChangesAsync(Cancellation));
        }

        var bound = await db.Jobs.SingleAsync(Cancellation);
        db.Entry(bound).Property(item => item.ProtectedRecipientKey).CurrentValue = "synthetic-binding";
        await db.SaveChangesAsync(Cancellation);
        await db.Entry(bound).ReloadAsync(Cancellation);
        Assert.NotNull(bound.ProtectedRecipientKey);
        bound.Cancel("ERASURE", Now.AddMinutes(3));
        await db.SaveChangesAsync(Cancellation);
        await db.Entry(bound).ReloadAsync(Cancellation);
        Assert.Null(bound.ProtectedRecipientKey);
        Assert.Empty(bound.Payload);
        db.MailDispatchReceipts.Add(MailDispatchReceipt.Create(jobId, new string('C', 64), Now));
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.MailDispatchReceipts.CountAsync(Cancellation));
        Assert.Equal(1, await db.Jobs.Where(x => x.Id == jobId).ExecuteDeleteAsync(Cancellation));
        Assert.False(await db.MailDispatchReceipts.AnyAsync(Cancellation));

        // This fixture now has no handoffs or overrides incompatible with the earlier reader.
        await migrator.MigrateAsync("AddApplicationSettings", Cancellation);
        await migrator.MigrateAsync("AddFeatureDeliveryControls", Cancellation);
        Assert.Equal(Override, (await db.ApplicationSettings.SingleAsync(Cancellation)).Payload);
        Assert.False(await db.MailDispatchReceipts.AnyAsync(Cancellation));
    }

    // Pin the original writer's columns independently of the current model. Only test-owned identifiers
    // enter the SQL text. Each provider delimits its own names and binds all values as parameters.
    private static Task<int> InsertLegacyAsync(RefTestManagementContext db, string table,
        params (string Name, object Value)[] fields)
    {
        var sql = db.GetService<ISqlGenerationHelper>();
        var columns = string.Join(", ", fields.Select(field => sql.DelimitIdentifier(field.Name)));
        var parameters = string.Join(", ", fields.Select((_, index) => $"{{{index}}}"));
        var statement = $"INSERT INTO {sql.DelimitIdentifier(table)} ({columns}) VALUES ({parameters})";
        return db.Database.ExecuteSqlRawAsync(statement, fields.Select(field => field.Value), Cancellation);
    }
}
