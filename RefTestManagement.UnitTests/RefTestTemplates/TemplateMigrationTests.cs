using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplateMigrationTests
{
    private const string Previous = "AddFeatureDeliveryControls";
    private const string Current = "AddRefTestTemplates";

    [Fact]
    public async Task IsolatedUpgradeAndDowngradeOnlyAffectTheTemplateLibrary()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, Previous);
        var db = database.Db;
        var migrator = db.GetService<IMigrator>();
        var before = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = Assert.Single(assembly.Migrations,
            entry => entry.Key.EndsWith("_" + Current, StringComparison.Ordinal));
        var operations = assembly.CreateMigration(migration.Value, db.Database.ProviderName!);
        var table = Assert.Single(operations.UpOperations.OfType<CreateTableOperation>());
        Assert.Equal("RefTestTemplates", table.Name);
        Assert.Empty(table.ForeignKeys);
        Assert.All(operations.UpOperations, operation => Assert.True(operation is CreateTableOperation ||
            operation is CreateIndexOperation index && index.Table == table.Name));
        Assert.Contains(operations.UpOperations.OfType<CreateIndexOperation>(),
            index => index.IsUnique && index.Columns is ["NameKey"]);
        Assert.Equal(RefTestTemplate.NameKeyLength, Assert.Single(table.Columns, c => c.Name == "NameKey").MaxLength);
        Assert.Equal(table.Name, Assert.IsType<DropTableOperation>(Assert.Single(operations.DownOperations)).Name);

        var now = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc);
        var settings = new EfSettingsStore(database.Factory(
            new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions())), SettingsBaseline.Default);
        await settings.CommitAsync(0, [new(SettingId.PassingPercentage, new(Number: 71)),
            new(SettingId.FeatureDispatchReports, new(Flag: false))], ct);
        var originalSettings = await db.ApplicationSettings.AsNoTracking().SingleAsync(ct);
        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(ct);

        var title = RefTestTitle.Create("Prior exam");
        var scoring = RefTestScoringPolicy.Confirm(new(), now);
        var exam = RefTest.Create(title.Id, "Synthetic", "Fixture", "test@example.invalid", 1, 15, ["q1"],
            false, false, requiresApproval: true, now: now, scoringPolicy: scoring);
        exam.FreezePublication(RefTestPublicationDefaults.Freeze(false, now));
        var session = ExamSession.Create(Guid.NewGuid(), "Prior session", title.Id,
            new ExamSessionSettings(1, 15, ExamQuestionSelection.SharedRandom, [], ["q2"],
                false, false, null, scoringPolicy: scoring,
                publicationPolicy: RefTestPublicationDefaults.Freeze(true, now)), now);
        var job = Job.Create(JobType.RefTestExpiration, JsonSerializer.Serialize(
            new RefTestExpirationPayload(exam.Id, RefTestExpirationAction.MarkAsExpired)),
            now.AddDays(1), now: now, refTestId: exam.Id);
        db.AddRange(title, exam, session, job);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        async Task AssertExistingDataAsync()
        {
            var row = await db.ApplicationSettings.AsNoTracking().SingleAsync(ct);
            Assert.Equal(originalSettings.Payload, row.Payload);
            Assert.Equal(originalSettings.Revision, row.Revision);
            Assert.Equal(1, row.LastReportPauseRevision);
            Assert.True(await db.AuditEvents.AnyAsync(e => e.Id == audit.Id && e.Version == audit.Version, ct));
            var prior = await db.RefTests.AsNoTracking().SingleAsync(ct);
            Assert.Equal(exam.Id, prior.Id);
            Assert.Equal(RefTestStatus.PendingApproval, prior.Status);
            Assert.Equal(exam.ScoringPolicy, prior.ScoringPolicy);
            Assert.Equal(exam.PublicationPolicy, prior.PublicationPolicy);
            var sitting = await db.ExamSessions.AsNoTracking().SingleAsync(ct);
            Assert.Equal(session.Id, sitting.Id);
            Assert.Equal(["q2"], sitting.Settings.SharedQuestionIds);
            var queued = await db.Jobs.AsNoTracking().SingleAsync(ct);
            Assert.Equal(job.Id, queued.Id);
            Assert.Equal(exam.Id, queued.RefTestId);
            Assert.Equal(job.ExecuteAfter, queued.ExecuteAfter);
            Assert.Equal(JobStatus.Pending, queued.Status);
            Assert.Equal(job.Payload, queued.Payload);
        }

        await migrator.MigrateAsync(Current, ct);
        Assert.False(await db.RefTestTemplates.AnyAsync(ct));
        await AssertExistingDataAsync();

        // A schema downgrade loses the reusable configurations but must preserve audit history.
        var configuration = new ReusableExamConfiguration(new(ExamQuestionSelection.SharedRandom, 5),
            20, InvitationMode.AsSoonAsEligible, true);
        await database.Store().CreateAsync(RefTestTemplate.Create("New", configuration, now), ct);
        Assert.True(await db.RefTestTemplates.AnyAsync(ct));
        await migrator.MigrateAsync(Previous, ct);
        Assert.Equal(before, await db.Database.GetAppliedMigrationsAsync(ct));
        await AssertExistingDataAsync();
        await migrator.MigrateAsync(Current, ct);
        Assert.False(await db.RefTestTemplates.AnyAsync(ct));
        Assert.Equal(2, await db.AuditEvents.CountAsync(ct));
        await AssertExistingDataAsync();
    }
}
