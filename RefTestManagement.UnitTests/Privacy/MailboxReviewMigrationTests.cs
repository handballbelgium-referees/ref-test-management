using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewMigrationTests
{
    private const string Previous = "AddParticipantGroups";
    private const string Current = "AddMailboxReviewRequirements";
    private static readonly DateTime Now = new(2028, 2, 29, 10, 30, 0, DateTimeKind.Utc);

    [Fact]
    public async Task FreshInstallHasOneMinimalLookupAndRehearsesDowngradeWithoutLiveWork()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var db = database.Db;
        Assert.False(db.Database.HasPendingModelChanges());
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = Assert.Single(assembly.Migrations,
            entry => entry.Key.EndsWith("_" + Current, StringComparison.Ordinal));
        var operations = assembly.CreateMigration(migration.Value, db.Database.ProviderName!).UpOperations;
        var table = Assert.Single(operations.OfType<CreateTableOperation>());
        Assert.Equal("MailboxReviewRequirements", table.Name);
        Assert.Equal(["EmailLookupKey", "Id", "RaisedAtUtc", "Reason", "ReviewDueAtUtc", "Version"],
            table.Columns.Select(c => c.Name).Order());
        var indexes = operations.OfType<CreateIndexOperation>().Where(i => i.Table == table.Name).ToArray();
        Assert.Contains(indexes, i => i.IsUnique && i.Columns is ["EmailLookupKey"]);
        Assert.Contains(indexes, i => i.Columns is ["ReviewDueAtUtc", "Id"]);
        Assert.DoesNotContain(operations, o => o is DropTableOperation or DropColumnOperation);

        var history = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous, ct);
        Assert.DoesNotContain(migration.Key, await db.Database.GetAppliedMigrationsAsync(ct));
        await migrator.MigrateAsync(cancellationToken: ct);
        Assert.Equal(history, await db.Database.GetAppliedMigrationsAsync(ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(ct));
    }

    [Fact]
    public async Task PopulatedUpgradePreservesVerifiedWorkWithoutInferringASingleExamGrant()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, Previous);
        var db = database.Db;
        var batch = PrivacyWithdrawalBatch.Create(Now, 1);
        db.PrivacyWithdrawalBatches.Add(batch);
        await db.SaveChangesAsync(ct);
        var targetId = Guid.NewGuid();
        var examId = Guid.NewGuid();
        var requestId = Guid.NewGuid();
        var verified = Now.AddMinutes(1);
        var attempted = verified.AddMinutes(2);
        var next = attempted.AddMinutes(5);

        // Use the actual previous schema. Current EF inserts would require columns that do not exist yet.
        await InsertLegacyAsync(db, "PrivacyWithdrawalBatchTargets", ct,
            ("Id", targetId), ("BatchId", batch.Id), ("RefTestId", examId), ("Version", 4L),
            ("AttemptCount", 2), ("ErasureStartedAt", attempted), ("NextAttemptAt", next));
        await InsertLegacyAsync(db, "PersonalDataExportRequests", ct,
            ("Id", requestId), ("Email", "fixture@example.invalid"), ("Version", 3L),
            ("CreatedAt", Now), ("ExpiresAt", Now.AddHours(1)), ("VerifiedAt", verified),
            ("DeliveryAttemptCount", 1), ("LastDeliveryAttemptAt", attempted));

        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Current, ct);
        await migrator.MigrateAsync(Current, ct);
        await using var read = await database.Factory().CreateDbContextAsync(ct);
        Assert.False(await read.MailboxReviewRequirements.AnyAsync(ct));
        var target = await read.PrivacyWithdrawalBatchTargets.SingleAsync(ct);
        Assert.Equal(targetId, target.Id);
        Assert.Equal(batch.Id, target.BatchId);
        Assert.Equal(examId, target.RefTestId);
        Assert.Equal(4, target.Version);
        Assert.Equal(2, target.AttemptCount);
        Assert.Equal(attempted, target.ErasureStartedAt);
        Assert.Equal(next, target.NextAttemptAt);
        Assert.Null(target.CompletedAt);
        Assert.Equal(PrivacyWithdrawalAuthority.UnknownLegacy, target.Authority);
        Assert.Null(target.HeldAtUtc);
        Assert.Null(target.PrivatelyHandledAtUtc);
        Assert.Null(target.MailboxReviewRequirementId);
        var request = await read.PersonalDataExportRequests.SingleAsync(ct);
        Assert.Equal(requestId, request.Id);
        Assert.Equal(3, request.Version);
        Assert.Equal(verified, request.VerifiedAt);
        Assert.Equal(1, request.DeliveryAttemptCount);
        Assert.Equal(attempted, request.LastDeliveryAttemptAt);
        Assert.False(string.IsNullOrEmpty(request.Email));
        Assert.Null(request.KeyHash);
        Assert.Null(request.ProtectedDeliveryKey);
        Assert.Null(request.HeldAtUtc);
        Assert.Null(request.PrivatelyHandledAtUtc);
        Assert.Null(request.MailboxReviewRequirementId);
    }

    [Fact]
    public async Task LookupIsUniqueAndAStaleReviewerCannotOverwriteAnAnnualDecision()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var db = database.Db;
        var key = TokenService.HashBytes("fixture@example.invalid");
        var raised = Now.AddTicks(17);
        var marker = MailboxReviewRequirement.Raise(key, MailboxReviewReason.Dispute, raised);
        db.MailboxReviewRequirements.Add(marker);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        await using var stale = await database.Factory().CreateDbContextAsync(ct);
        var earlier = await stale.MailboxReviewRequirements.SingleAsync(m => m.EmailLookupKey == key, ct);
        Assert.Equal(raised, earlier.RaisedAtUtc);
        Assert.Equal(DateTimeKind.Utc, earlier.ReviewDueAtUtc.Kind);
        Assert.Equal(raised.AddMonths(12), earlier.ReviewDueAtUtc);
        var review = await db.MailboxReviewRequirements.SingleAsync(ct);
        var due = review.ReviewDueAtUtc;
        Assert.True(review.Retain(due));
        await db.SaveChangesAsync(ct);
        earlier.Clear(due.AddHours(1));
        stale.MailboxReviewRequirements.Remove(earlier);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => stale.SaveChangesAsync(ct));

        db.ChangeTracker.Clear();
        db.MailboxReviewRequirements.Add(MailboxReviewRequirement.Raise(key.ToArray(),
            MailboxReviewReason.ConfirmedSharing, due));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(ct));
        db.ChangeTracker.Clear();
        var saved = await db.MailboxReviewRequirements.SingleAsync(ct);
        Assert.Equal(marker.Id, saved.Id);
        Assert.Equal(2, saved.Version);
        Assert.Equal(due.AddMonths(12), saved.ReviewDueAtUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnresolvedWorkPreventsOrphaningTheReviewUntilPrivateDisposition(bool export)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        const string address = "fixture@example.invalid";
        var review = MailboxReviewRequirement.Raise(TokenService.HashBytes(address), MailboxReviewReason.Dispute, Now);
        var heldAt = Now.AddMinutes(2).AddTicks(33);
        var handledAt = heldAt.AddDays(1);
        var db = database.Db;
        db.MailboxReviewRequirements.Add(review);
        if (export)
        {
            var request = PersonalDataExportRequest.Create(address, "fixture", "protected-fixture", Now, Now.AddHours(1));
            Assert.True(request.TryConfirm("fixture", Now.AddMinutes(1)));
            Assert.True(request.HoldForReview(review.Id, heldAt));
            db.PersonalDataExportRequests.Add(request);
        }
        else
        {
            var batch = PrivacyWithdrawalBatch.Create(Now, 1);
            var target = PrivacyWithdrawalBatchTarget.Create(batch.Id, Guid.NewGuid(), PrivacyWithdrawalAuthority.Mailbox);
            Assert.True(target.HoldForReview(review.Id, heldAt));
            db.AddRange(batch, target);
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        // The database must protect the link even when EF knows about the dependent.
        // Optional FKs with client-side nulling would silently sever a tracked hold.
        foreach (var tracked in new[] { false, true })
        {
            await using var competing = await database.Factory().CreateDbContextAsync(ct);
            var marker = await competing.MailboxReviewRequirements.SingleAsync(ct);
            if (tracked)
            {
                if (export) await competing.PersonalDataExportRequests.LoadAsync(ct);
                else await competing.PrivacyWithdrawalBatchTargets.LoadAsync(ct);
            }
            competing.MailboxReviewRequirements.Remove(marker);
            await Assert.ThrowsAsync<DbUpdateException>(() => competing.SaveChangesAsync(ct));
        }

        if (export)
        {
            var request = await db.PersonalDataExportRequests.SingleAsync(ct);
            Assert.Equal(review.Id, request.MailboxReviewRequirementId);
            Assert.Equal(heldAt, request.HeldAtUtc);
            Assert.True(string.IsNullOrEmpty(request.Email));
            Assert.True(request.MarkPrivatelyHandled(handledAt));
        }
        else
        {
            var target = await db.PrivacyWithdrawalBatchTargets.SingleAsync(ct);
            Assert.Equal(PrivacyWithdrawalAuthority.Mailbox, target.Authority);
            Assert.Equal(review.Id, target.MailboxReviewRequirementId);
            Assert.Equal(heldAt, target.HeldAtUtc);
            Assert.True(target.MarkPrivatelyHandled(handledAt));
        }
        await db.SaveChangesAsync(ct);
        db.MailboxReviewRequirements.Remove(await db.MailboxReviewRequirements.SingleAsync(ct));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(ct));
        if (export)
        {
            var request = await db.PersonalDataExportRequests.SingleAsync(ct);
            Assert.Equal(handledAt, request.PrivatelyHandledAtUtc);
            Assert.Null(request.MailboxReviewRequirementId);
            Assert.False(request.TryStartPersonalDataExportDelivery(handledAt, TimeSpan.FromMinutes(1), true));
        }
        else
        {
            var target = await db.PrivacyWithdrawalBatchTargets.SingleAsync(ct);
            Assert.Equal(handledAt, target.PrivatelyHandledAtUtc);
            Assert.Null(target.MailboxReviewRequirementId);
            Assert.Null(target.CompletedAt);
            Assert.False(target.TryStartAttempt(handledAt));
        }
    }

    // Schema names are fixed by the test. The provider quotes identifiers and binds every fixture value.
    private static Task<int> InsertLegacyAsync(RefTestManagementContext db, string table, CancellationToken ct,
        params (string Name, object Value)[] fields)
    {
        var sql = db.GetService<ISqlGenerationHelper>();
        var columns = string.Join(", ", fields.Select(f => sql.DelimitIdentifier(f.Name)));
        var parameters = string.Join(", ", fields.Select((_, index) => $"{{{index}}}"));
        var statement = $"INSERT INTO {sql.DelimitIdentifier(table)} ({columns}) VALUES ({parameters})";
        return db.Database.ExecuteSqlRawAsync(statement, fields.Select(f => f.Value), ct);
    }
}
