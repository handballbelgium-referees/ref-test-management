using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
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

public sealed class ParticipantGroupMigrationTests
{
    private const string Previous = "AddRefTestTemplates";
    private const string Current = "AddParticipantGroups";

    [Fact]
    public async Task FreshInstallAddsOnlyTheTwoRelatedTablesAndTheirIndexes()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.False(await db.ParticipantGroups.AnyAsync(ct));
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(ct));

        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = Assert.Single(assembly.Migrations,
            entry => entry.Key.EndsWith("_" + Current, StringComparison.Ordinal));
        var operations = assembly.CreateMigration(migration.Value, db.Database.ProviderName!);
        var tables = operations.UpOperations.OfType<CreateTableOperation>().ToDictionary(t => t.Name);
        Assert.Equal(["ParticipantGroupMembers", "ParticipantGroups"], tables.Keys.Order());
        Assert.Empty(tables["ParticipantGroups"].ForeignKeys);
        var members = tables["ParticipantGroupMembers"];
        var foreignKey = Assert.Single(members.ForeignKeys);
        Assert.Equal("ParticipantGroups", foreignKey.PrincipalTable);
        Assert.Equal(["GroupId"], foreignKey.Columns);
        Assert.False(Assert.Single(members.Columns, column => column.Name == "GroupId").IsNullable);
        Assert.All(operations.UpOperations, operation => Assert.True(operation is CreateTableOperation ||
            operation is CreateIndexOperation index && tables.ContainsKey(index.Table)));
        var indexes = operations.UpOperations.OfType<CreateIndexOperation>().ToArray();
        Assert.Contains(indexes, i => i.Table == "ParticipantGroups" && i.IsUnique && i.Columns is ["NameKey"]);
        Assert.Contains(indexes, i => i.Table == members.Name && i.Columns is ["GroupId", "Id"]);
        Assert.Contains(indexes, i => i.Table == members.Name && i.Columns is ["ExpiresAtUtc", "Id"]);
        Assert.Contains(indexes, i => i.Table == members.Name && i.Columns is ["EmailLookupKey"]);
        Assert.Equal(["ParticipantGroupMembers", "ParticipantGroups"],
            operations.DownOperations.Select(op => Assert.IsType<DropTableOperation>(op).Name));
    }

    [Fact]
    public async Task PopulatedUpgradeAndRehearsedDowngradeNeverInferOrRestoreMemberships()
    {
        var ct = TestContext.Current.CancellationToken;
        // The shared fixture uses ExamSessionPersistenceTests.MigrationOptions for each disposable provider.
        await using var database = await TemplateDatabase.OpenAsync(ct, Previous);
        var db = database.Db;
        var migrator = db.GetService<IMigrator>();
        var history = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
        var store = new EfSettingsStore(factory, SettingsBaseline.Default);
        await store.CommitAsync(0, [new(SettingId.PassingPercentage, new(Number: 71)),
            new(SettingId.FeatureDispatchReports, new(Flag: false))], ct);
        var settings = await db.ApplicationSettings.AsNoTracking().SingleAsync(ct);
        var audit = await db.AuditEvents.AsNoTracking().SingleAsync(ct);

        var now = new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var title = RefTestTitle.Create("Prior exam");
        var scoring = RefTestScoringPolicy.Confirm(new(), now);
        var exam = RefTest.Create(title.Id, "Synthetic", "Fixture", "test@example.invalid", 1, 15, ["q1"],
            false, false, requiresApproval: true, now: now, scoringPolicy: scoring);
        exam.FreezePublication(RefTestPublicationDefaults.Freeze(false, now));
        var job = Job.Create(JobType.RefTestExpiration, JsonSerializer.Serialize(
            new RefTestExpirationPayload(exam.Id, RefTestExpirationAction.MarkAsExpired)),
            now.AddDays(1), now: now, refTestId: exam.Id);
        var config = new ReusableExamConfiguration(new(ExamQuestionSelection.SharedRandom, 1),
            15, InvitationMode.Disabled, false);
        var template = RefTestTemplate.Create("Prior template", config, now);
        var session = ExamSession.Create(Guid.NewGuid(), "Prior session", title.Id,
            new ExamSessionSettings(1, 15, ExamQuestionSelection.SharedRandom, [], ["q2"],
                false, false, null, scoringPolicy: scoring,
                publicationPolicy: RefTestPublicationDefaults.Freeze(true, now)), now);
        var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, now);
        entry.RecordFailure(ExamEntryFailure.Invitation, "retry-marker", new byte[32], now);
        var receipt = session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [entry], now);
        db.AddRange(title, exam, job, template, session, entry, receipt);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        async Task AssertExistingDataAsync()
        {
            var actual = await db.ApplicationSettings.AsNoTracking().SingleAsync(ct);
            Assert.Equal(settings.Payload, actual.Payload);
            Assert.Equal(settings.Revision, actual.Revision);
            Assert.Equal(settings.LastReportPauseRevision, actual.LastReportPauseRevision);
            Assert.True(await db.AuditEvents.AnyAsync(e => e.Id == audit.Id && e.Version == audit.Version, ct));
            var prior = await db.RefTests.AsNoTracking().SingleAsync(ct);
            Assert.Equal(exam.Id, prior.Id);
            Assert.Equal(RefTestStatus.PendingApproval, prior.Status);
            Assert.Equal(exam.ScoringPolicy, prior.ScoringPolicy);
            Assert.Equal(exam.PublicationPolicy, prior.PublicationPolicy);
            var pending = await db.Jobs.AsNoTracking().SingleAsync(ct);
            Assert.Equal(job.Id, pending.Id);
            Assert.Equal(job.RefTestId, pending.RefTestId);
            Assert.Equal(job.Payload, pending.Payload);
            Assert.Equal(job.ExecuteAfter, pending.ExecuteAfter);
            Assert.Equal(JobStatus.Pending, pending.Status);
            var saved = await db.RefTestTemplates.AsNoTracking().SingleAsync(ct);
            Assert.Equal(template.Id, saved.Id);
            Assert.Equal(config, saved.ForDraft());
            var sitting = await db.ExamSessions.AsNoTracking().SingleAsync(ct);
            Assert.Equal(session.Id, sitting.Id);
            Assert.Equal(["q2"], sitting.Settings.SharedQuestionIds);
            var retry = await db.ExamSessionEntries.AsNoTracking().SingleAsync(ct);
            Assert.Equal(entry.Id, retry.Id);
            Assert.Equal(entry.ProtectedMatch, retry.ProtectedMatch);
            Assert.Equal(entry.RetryExpiresAtUtc, retry.RetryExpiresAtUtc);
            var committed = await db.ExamSessionSubmissions.AsNoTracking().SingleAsync(ct);
            Assert.Equal(receipt.Id, committed.Id);
            Assert.Equal(receipt.Outcomes, committed.Outcomes);
        }

        await migrator.MigrateAsync(Current, ct);
        await AssertExistingDataAsync();
        Assert.False(await db.ParticipantGroups.AnyAsync(ct));
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(ct));
        var group = ParticipantGroup.Create("New group", now);
        group.Add(1, ParticipantContact.Create("Synthetic", "Fixture", "test@example.invalid"), true, false, now);
        await using (var write = await factory.CreateDbContextAsync(ct))
        {
            write.ParticipantGroups.Add(group);
            await write.SaveChangesAsync(ct);
        }
        await migrator.MigrateAsync(Current, ct);
        Assert.True(await db.ParticipantGroupMembers.AnyAsync(m => m.GroupId == group.Id, ct));
        Assert.Equal(3, await db.AuditEvents.CountAsync(ct));

        // Only the disposable copy crosses the destructive boundary. Existing audit streams survive it.
        await migrator.MigrateAsync(Previous, ct);
        Assert.Equal(history, await db.Database.GetAppliedMigrationsAsync(ct));
        await AssertExistingDataAsync();
        await migrator.MigrateAsync(Current, ct);
        Assert.False(await db.ParticipantGroups.AnyAsync(ct));
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(ct));
        Assert.Equal(3, await db.AuditEvents.CountAsync(ct));
        await AssertExistingDataAsync();
    }
}
