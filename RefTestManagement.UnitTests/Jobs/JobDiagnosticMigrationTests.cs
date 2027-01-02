using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Microsoft.EntityFrameworkCore.Storage;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the actual provider migration and isolated-restore statements on disposable data only.</summary>
public sealed class JobDiagnosticMigrationTests(ITestOutputHelper output)
{
    private const string Previous = "AddPrivacyNoticeEditions";
    private const string Current = "NormalizeJobDiagnostics";
    private const int BulkRows = 2048;
    private static readonly DateTime Now = new(2028, 3, 5, 12, 0, 0, DateTimeKind.Utc);
    private static string Provider => Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER") ?? "SQLite";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task EmptyInstallAddsOneTransactionalUpdateAndNoSchemaChanges()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        Assert.False(db.Database.HasPendingModelChanges());
        var assembly = db.GetService<IMigrationsAssembly>();
        var entry = Assert.Single(assembly.Migrations, m => m.Key.EndsWith("_" + Current, StringComparison.Ordinal));
        var migration = assembly.CreateMigration(entry.Value, db.Database.ProviderName!);
        var update = Assert.IsType<SqlOperation>(Assert.Single(migration.UpOperations));
        Assert.False(update.SuppressTransaction);
        CheckStatement(update.Sql, update: true);
        Assert.Empty(migration.DownOperations);
        var history = (await db.Database.GetAppliedMigrationsAsync(Ct)).ToArray();
        Assert.Contains(entry.Key, history);
        Assert.Empty(await db.Jobs.Select(j => j.Id).ToArrayAsync(Ct));
        var (count, repair) = await ScriptsAsync();
        Assert.Equal(0, await ScalarAsync(db, count));
        Assert.Equal(0, await db.Database.ExecuteSqlRawAsync(repair, Ct));
    }

    [Fact]
    public async Task RestartedUpgradeAndRestoreRepairPreserveAllOtherFacts()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, Previous);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var (count, repair) = await ScriptsAsync();
        var samples = await SeedAsync(database);
        var facts = await FactsAsync(db);
        var invalid = await ScalarAsync(db, count);
        Assert.Equal(BulkRows + samples.Count(s => s.Invalid), invalid);
        var beforeHistory = (await db.Database.GetAppliedMigrationsAsync(Ct)).ToArray();
        Assert.EndsWith("_" + Previous, beforeHistory[^1], StringComparison.Ordinal);

        // Interrupt *after* the UPDATE executes but before EF can record the migration.
        // Discard the failed context and recover normally without editing history.
        var interruption = new InterruptAfterUpdate();
        await using (var interrupted = await database.Factory(interruption).CreateDbContextAsync(Ct))
        {
            var failure = await Record.ExceptionAsync(() => interrupted.GetService<IMigrator>().MigrateAsync(Current, Ct));
            Assert.True(interruption.Triggered && failure is not null);
        }
        Assert.Equal(beforeHistory, await db.Database.GetAppliedMigrationsAsync(Ct));
        Assert.Equal(invalid, await ScalarAsync(db, count));
        var afterInterruption = await FactsAsync(db);
        Assert.True(facts.SequenceEqual(afterInterruption));

        var migrator = db.GetService<IMigrator>();
        var bytesBefore = await DiagnosticBytesAsync(db);
        var (metric, counterBefore) = await StorageCounterAsync(db);
        var timer = Stopwatch.StartNew();
        await migrator.MigrateAsync(Current, Ct);
        timer.Stop();
        var (_, counterAfter) = await StorageCounterAsync(db);
        var bytesAfter = await DiagnosticBytesAsync(db);
        output.WriteLine($"RTM938 {Provider} rows={BulkRows + samples.Count} elapsedMs={timer.ElapsedMilliseconds} " +
            $"diagnosticBytesBefore={bytesBefore} diagnosticBytesAfter={bytesAfter} " +
            $"{metric}Before={counterBefore} {metric}After={counterAfter}");
        Assert.True(bytesAfter < bytesBefore);
        var history = (await db.Database.GetAppliedMigrationsAsync(Ct)).ToArray();
        Assert.EndsWith("_" + Current, history[^1], StringComparison.Ordinal);
        await VerifyAsync(db, facts, samples, count);
        await migrator.MigrateAsync(Current, Ct);
        await VerifyAsync(db, facts, samples, count);

        // The down migration deliberately cannot recover old prose. Reapplying must be stable.
        await migrator.MigrateAsync(Previous, Ct);
        Assert.Equal(beforeHistory, await db.Database.GetAppliedMigrationsAsync(Ct));
        await VerifyAsync(db, facts, samples, count);
        await migrator.MigrateAsync(Current, Ct);
        await VerifyAsync(db, facts, samples, count);

        // Simulate restoring contaminated rows under current migration history. Every exact
        // new-style code must survive the repair, including ones the legacy migration distrusted.
        await InjectAsync(db, samples);
        await migrator.MigrateAsync(Current, Ct);
        var contaminated = samples.Count(s => s.Invalid);
        Assert.Equal(contaminated, await ScalarAsync(db, count));
        Assert.Equal(contaminated, await db.Database.ExecuteSqlRawAsync(repair, Ct));
        await VerifyAsync(db, facts, samples, count, restored: true);
        Assert.Equal(0, await db.Database.ExecuteSqlRawAsync(repair, Ct));
        await VerifyAsync(db, facts, samples, count, restored: true);
        Assert.Equal(history, await db.Database.GetAppliedMigrationsAsync(Ct));
    }

    private sealed record Sample(Job Job, string? Input, string? Expected)
    {
        public bool Invalid => Input is not null && !JobDiagnosticCode.IsKnown(Input);
    }

    private static async Task<List<Sample>> SeedAsync(TemplateDatabase database)
    {
        var db = database.Db;
        var title = RefTestTitle.Create("Migration fixture");
        var attempt = RefTest.Create(title.Id, "Synthetic", "Fixture", "test@example.invalid", 1, 15, ["q1"],
            false, false, now: Now, scoringPolicy: RefTestScoringPolicy.Confirm(new(), Now));
        attempt.FreezePublication(RefTestPublicationDefaults.Freeze(false, Now));
        var factory = database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
        await using (var seed = await factory.CreateDbContextAsync(Ct))
        {
            seed.AddRange(title, attempt);
            await seed.SaveChangesAsync(Ct);
            await PrivacyNoticeTestData.ConfirmAsync(seed, attempt, Now);
        }
        Assert.True(await db.AuditEvents.AnyAsync(Ct));
        Assert.True(await db.RefTestNoticeEvidence.AnyAsync(Ct));

        var samples = new List<Sample>();
        void Add(Job job, string? input = DiagnosticCapture.Marker, string? expected = JobDiagnosticCode.LegacyReview) =>
            samples.Add(new(job, input, expected));
        Job New(JobType type = JobType.InvitationEmail) => Job.Create(type, "{}", now: Now);

        Add(New(), null, null);
        var cancelled = New();
        cancelled.Cancel(JobDiagnosticCode.JobCancelled, Now);
        Add(cancelled, "job_cancelled", JobDiagnosticCode.JobCancelled);
        var completed = New();
        completed.MarkAsCompleted(Now);
        Add(completed, "");
        var retry = Job.Create(JobType.InvitationEmail, "{}", Now.AddDays(-1), now: Now.AddDays(-3), refTestId: attempt.Id);
        retry.MarkAsFailed(JobDiagnosticCode.MailFailed, 3, Now);
        Add(retry, "MAIL_FAILED ");
        var held = New(JobType.ReportEmail);
        held.Hold(Now.AddHours(1));
        Add(held, "MAIL_FAILED\t");
        var orphan = Job.Create(JobType.InvitationEmail, "{}", now: Now, refTestId: Guid.NewGuid());
        orphan.MarkAsPermanentlyFailed(JobDiagnosticCode.JobFailed, Now);
        Add(orphan, "JOB_FAІLED"); // Cyrillic I
        var processing = New();
        processing.MarkAsProcessing(TimeSpan.FromMinutes(5), Now);
        processing.ProtectRecipientKey("opaque-binding");
        Add(processing, new string('界', 16_384));

        var uncertain = New(JobType.ReportEmail);
        uncertain.MarkAsProcessing(TimeSpan.FromMinutes(1), Now);
        uncertain.ProtectRecipientKey("opaque-binding");
        var receipt = MailDispatchReceipt.Create(uncertain.Id, new string('A', 64), Now);
        receipt.Transition(DispatchState.Reserved, Now);
        receipt.Transition(DispatchState.Uncertain, Now);
        db.MailDispatchReceipts.Add(receipt);
        uncertain.RetireDelivery(JobDisposition.ReconciliationRequired, Now);
        Add(uncertain, "MAIL_REJECTED\r\n", JobDiagnosticCode.DispatchUncertain);
        var report = New(JobType.ReportEmail);
        report.RetireDelivery(JobDisposition.ReissueRequired, Now);
        Add(report, "REPORT_REISSUE_REQUIRED ", JobDiagnosticCode.ReportReissueRequired);
        var obsolete = New();
        obsolete.RetireDelivery(JobDisposition.Obsolete, Now);
        Add(obsolete, "delivery_obsolete", JobDiagnosticCode.DeliveryObsolete);

        var intent = new ResultDeliveryIntent(attempt.Id, Guid.NewGuid(), PublicationContent.Score, Now, Now);
        intent.StartDispatch(Now);
        db.ResultDeliveryIntents.Add(intent);
        Add(Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(ResultEmailPayloadFactory.For(intent)),
            now: Now, refTestId: attempt.Id), "DISPATCH_UNCERTAIN");
        var batch = PrivacyWithdrawalBatch.Create(Now, 1);
        var withdrawal = Job.Create(JobType.PrivacyWithdrawalBatch, "{}", privacyWithdrawalBatchId: batch.Id, now: Now);
        batch.MarkJobEnqueued(withdrawal.Id);
        db.AddRange(batch, PrivacyWithdrawalBatchTarget.Create(batch.Id, attempt.Id, PrivacyWithdrawalAuthority.SingleExam));
        Add(withdrawal, "JOB_FAILED\u001F");
        var key = new string('K', 43);
        var request = PersonalDataExportRequest.Create("test@example.invalid", key, "protected-fixture", Now, Now.AddHours(1));
        Assert.True(request.TryConfirm(key, Now));
        Assert.True(request.TryStartPersonalDataExportDelivery(Now, TimeSpan.FromMinutes(5), false));
        db.PersonalDataExportRequests.Add(request);
        var export = Job.Create(JobType.PersonalDataExportDeliveryEmail,
            JsonSerializer.Serialize(new PersonalDataExportDeliveryEmailPayload(request.Id)), now: Now);
        export.MarkAsPermanentlyFailed(JobDiagnosticCode.ExportFailed, Now);
        Add(export, DiagnosticCapture.Mailbox);

        foreach (var field in typeof(JobDiagnosticCode).GetFields())
            Add(New(), (string)field.GetRawConstantValue()!);
        // PostgreSQL text does not support embedded zero bytes.
        if (Provider != "PostgreSQL")
            Add(New(), "JOB_FAILED\0");

        db.Jobs.AddRange(samples.Select(s => s.Job));
        db.Jobs.AddRange(Enumerable.Range(0, BulkRows).Select(_ => New(JobType.RefTestExpiration)));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await InjectAsync(db, samples);
        var sql = db.GetService<ISqlGenerationHelper>();
        var bulk = $"UPDATE {sql.DelimitIdentifier("Jobs")} SET {sql.DelimitIdentifier("ErrorMessage")} = {{0}} " +
                   $"WHERE {sql.DelimitIdentifier("JobType")} = {{1}}";
        Assert.Equal(BulkRows, await db.Database.ExecuteSqlRawAsync(bulk,
            new object[] { new string('x', 2048), nameof(JobType.RefTestExpiration) }, Ct));
        return samples;
    }

    private static async Task InjectAsync(RefTestManagementContext db, List<Sample> samples)
    {
        var sql = db.GetService<ISqlGenerationHelper>();
        var update = $"UPDATE {sql.DelimitIdentifier("Jobs")} SET {sql.DelimitIdentifier("ErrorMessage")} = {{0}} " +
                     $"WHERE {sql.DelimitIdentifier("Id")} = {{1}}";
        foreach (var sample in samples)
            if (sample.Input is not null)
                await db.Database.ExecuteSqlRawAsync(update, new object[] { sample.Input, sample.Job.Id }, Ct);
    }

    private static async Task VerifyAsync(RefTestManagementContext db, object[] facts, List<Sample> samples,
        string count, bool restored = false)
    {
        Assert.Equal(0, await ScalarAsync(db, count));
        var storedFacts = await FactsAsync(db);
        Assert.True(facts.SequenceEqual(storedFacts));
        // Read codes only after the actual count-only script confirms no raw values remain.
        var codes = await db.Jobs.AsNoTracking().Select(j => new { j.Id, j.ErrorMessage })
            .ToDictionaryAsync(j => j.Id, j => j.ErrorMessage, Ct);
        foreach (var sample in samples)
        {
            var expected = restored && !sample.Invalid ? sample.Input : sample.Expected;
            Assert.True(codes.Remove(sample.Job.Id, out var actual) && actual == expected);
        }
        Assert.Equal(BulkRows, codes.Count);
        Assert.True(codes.Values.All(c => c == JobDiagnosticCode.LegacyReview));
    }

    private static async Task<object[]> FactsAsync(RefTestManagementContext db)
    {
        // Deliberately omit the diagnostic field from the projection. Compare in memory with
        // a boolean assertion so a mismatch cannot print a payload, key, recipient or identifier.
        return
        [
            .. await db.Jobs.OrderBy(j => j.Id).Select(j => new
            {
                j.Id, j.Version, j.JobType, j.Payload, j.Status, j.Attempts, j.CreatedAt, j.CompletedAt,
                j.ExecuteAfter, j.LockedUntil, j.HeldUntil, j.ProtectedRecipientKey, j.Disposition,
                j.RefTestId, j.PrivacyWithdrawalBatchId
            }).ToArrayAsync(Ct),
            .. await db.MailDispatchReceipts.OrderBy(r => r.JobId).ThenBy(r => r.Slot)
                .Select(r => new { r.JobId, r.Slot, r.State, r.Version, r.CreatedAt, r.UpdatedAt }).ToArrayAsync(Ct),
            .. await db.ResultDeliveryIntents.OrderBy(i => i.Id).Select(i => new
            {
                i.Id, i.Version, i.RefTestId, i.CompletionKey, i.Content, i.RequestId, i.Status, i.CreatedAtUtc,
                i.DueAtUtc, i.UpdatedAtUtc, i.DispatchStartedAtUtc, i.AcceptedAtUtc
            }).ToArrayAsync(Ct),
            .. await db.PrivacyWithdrawalBatches.OrderBy(b => b.Id)
                .Select(b => new { b.Id, b.Version, b.CreatedAt, b.CompletedAt, b.TargetCount, b.LatestJobId }).ToArrayAsync(Ct),
            .. await db.PrivacyWithdrawalBatchTargets.OrderBy(t => t.Id).Select(t => new
            {
                t.Id, t.Version, t.BatchId, t.RefTestId, t.Authority, t.AttemptCount, t.ErasureStartedAt, t.CompletedAt,
                t.NextAttemptAt, t.RetryExhaustedAt, t.FailureCode, t.HeldAtUtc, t.PrivatelyHandledAtUtc, t.MailboxReviewRequirementId
            }).ToArrayAsync(Ct),
            .. await db.PersonalDataExportRequests.OrderBy(r => r.Id).Select(r => new
            {
                r.Id, r.Version, r.Email, r.KeyHash, r.ProtectedDeliveryKey, r.CreatedAt, r.ExpiresAt, r.VerifiedAt,
                r.LastDeliveryAttemptAt, r.DeliveryAttemptCount, r.ChallengeEmailSentAt, r.HeldAtUtc,
                r.MailboxReviewRequirementId, r.PrivatelyHandledAtUtc
            }).ToArrayAsync(Ct),
            await db.RefTests.CountAsync(Ct), await db.PrivacyNoticeEditions.CountAsync(Ct),
            await db.RefTestNoticeEvidence.CountAsync(Ct), await db.AuditEvents.CountAsync(Ct)
        ];
    }

    private static async Task<(string Count, string Repair)> ScriptsAsync()
    {
        var path = Path.Combine(SettingsCatalogDocumentationTests.RepositoryRoot(), "docs", "operations",
            "job-diagnostics", Provider + ".sql");
        var script = await File.ReadAllTextAsync(path, Ct);
        var parts = script.Split(["-- BEGIN REPAIR", "-- END REPAIR"], StringSplitOptions.None);
        Assert.Equal(3, parts.Length);
        var prefix = parts[0].TrimEnd();
        Assert.EndsWith("/*", prefix, StringComparison.Ordinal);
        Assert.Equal("*/", parts[2].Trim());
        CheckStatement(prefix[..^2], update: false);
        CheckStatement(parts[1], update: true);
        return (script, parts[1]);
    }

    private static void CheckStatement(string sql, bool update)
    {
        var text = Regex.Replace(Regex.Replace(sql, @"(?m)^--[^\r\n]*", ""), @"[\[\]""`]", "");
        text = Regex.Replace(text.Trim().TrimEnd(';'), @"\s+", " ");
        Assert.DoesNotContain(';', text);
        var commands = Regex.Matches(text, @"\b(SELECT|UPDATE|SET|INSERT|CREATE|DELETE|DROP|ALTER|MERGE|TRUNCATE|EXEC|CALL)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Select(m => m.Value.ToUpperInvariant());
        Assert.Equal(update ? new[] { "UPDATE", "SET" } : ["SELECT"], commands);
        if (update)
        {
            Assert.StartsWith("UPDATE Jobs SET ErrorMessage = CASE ", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("END WHERE ErrorMessage IS NOT NULL", text, StringComparison.OrdinalIgnoreCase);
        }
        else
            Assert.Matches(@"^SELECT COUNT(_BIG)?\(\*\) AS InvalidCount FROM Jobs WHERE ErrorMessage IS NOT NULL ", text);
    }

    private static Task<long> DiagnosticBytesAsync(RefTestManagementContext db) => ScalarAsync(db, Provider switch
    {
        "SQLite" => "SELECT SUM(length(CAST(ErrorMessage AS BLOB))) FROM Jobs",
        "SqlServer" => "SELECT SUM(DATALENGTH([ErrorMessage])) FROM [Jobs]",
        "PostgreSQL" => "SELECT SUM(octet_length(\"ErrorMessage\")) FROM \"Jobs\"",
        "MySQL" => "SELECT SUM(OCTET_LENGTH(ErrorMessage)) FROM Jobs",
        _ => throw new InvalidOperationException()
    });

    // Server-wide WAL and redo counters are estimates from the isolated test instance.
    // In-memory SQLite exposes allocated pages rather than a persistent journal.
    private static async Task<(string Metric, long Bytes)> StorageCounterAsync(RefTestManagementContext db) =>
        Provider switch
        {
            "SQLite" => ("databaseBytes", await ScalarAsync(db, "PRAGMA page_count") * await ScalarAsync(db, "PRAGMA page_size")),
            "SqlServer" => ("usedLogBytes", await ScalarAsync(db, "SELECT used_log_space_in_bytes FROM sys.dm_db_log_space_usage")),
            "PostgreSQL" => ("walBytes", await ScalarAsync(db, "SELECT pg_wal_lsn_diff(pg_current_wal_insert_lsn(), '0/0')")),
            "MySQL" => ("redoBytes", await ScalarAsync(db, "SHOW GLOBAL STATUS LIKE 'Innodb_os_log_written'", 1)),
            _ => throw new InvalidOperationException()
        };

    private static async Task<long> ScalarAsync(RefTestManagementContext db, string sql, int ordinal = 0)
    {
        await db.Database.OpenConnectionAsync(Ct);
        try
        {
            await using var command = db.Database.GetDbConnection().CreateCommand();
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync(Ct);
            Assert.True(await reader.ReadAsync(Ct));
            var result = Convert.ToInt64(reader.GetValue(ordinal), CultureInfo.InvariantCulture);
            Assert.False(await reader.ReadAsync(Ct));
            return result;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private sealed class InterruptAfterUpdate : DbCommandInterceptor
    {
        public bool Triggered { get; private set; }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("UPDATE", StringComparison.OrdinalIgnoreCase) &&
                command.CommandText.Contains("ErrorMessage", StringComparison.Ordinal))
            {
                Triggered = true;
                throw new InvalidOperationException("Simulated interruption before migration history.");
            }
            return ValueTask.FromResult(result);
        }
    }
}
