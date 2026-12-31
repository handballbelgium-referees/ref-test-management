using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Interceptors;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionDomainTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionPersistenceTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Same_title_can_have_independent_sittings_draws_and_ordered_receipts()
    {
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var title = RefTestTitle.Create("Shared title");
        context.RefTestTitles.Add(title);
        var first = Session(title.Id);
        var second = ExamSession.Create(Guid.NewGuid(), first.Name, title.Id,
            new ExamSessionSettings(2, 45, ExamQuestionSelection.Fixed,
                ["2:1", "3:4"], ["second", "first"], false, true, Now.AddDays(1)), Now);
        context.ExamSessions.AddRange(first, second);

        var failed = Fail(first, 1);
        var linked = first.AddEntry(first.CreationRequestId, Guid.NewGuid(), 2, Now);
        var test = CreateAttempt(title.Id);
        linked.LinkAttempt(test, Now);
        context.RefTests.Add(test);
        var receipt = Confirm(context, first, failed, linked);
        Confirm(context, second, Fail(second, 1));
        await context.SaveChangesAsync(Cancellation);
        context.ChangeTracker.Clear();

        var other = await context.ExamSessions.SingleAsync(s => s.Id == second.Id, Cancellation);
        Assert.Equal(45, other.Settings.MaxTimeInMinutes);
        Assert.Equal(Now.AddDays(1), other.Settings.ScheduledAt);
        Assert.Equal(["2:1", "3:4"], other.Settings.SpecificQuestionNumbers);
        Assert.Equal(["second", "first"], other.Settings.SharedQuestionIds);
        Assert.Single(await context.ExamSessionEntries.Where(e => e.SessionId == other.Id).ToListAsync(Cancellation));
        var stored = await context.ExamSessions.SingleAsync(s => s.Id == first.Id, Cancellation);
        Assert.Equal(20, stored.Settings.MaxTimeInMinutes);
        Assert.Equal(["q"], stored.Settings.SharedQuestionIds);

        var reloaded = await context.ExamSessionEntries.SingleAsync(e => e.Id == failed.Id, Cancellation);
        var recovered = CreateAttempt(title.Id);
        reloaded.LinkAttempt(recovered, Now.AddHours(1));
        context.RefTests.Add(recovered);
        var retry = stored.ConfirmSubmission(Guid.NewGuid(), ExamSessionOperation.Retry, [reloaded], Now.AddHours(1));
        context.ExamSessionSubmissions.Add(retry);
        await context.SaveChangesAsync(Cancellation);
        context.ChangeTracker.Clear();

        var original = await context.ExamSessionSubmissions.SingleAsync(s => s.Id == receipt.Id, Cancellation);
        Assert.Equal([failed.Id, linked.Id], original.Outcomes.Select(o => o.EntryId));
        Assert.Equal(ExamEntryFailure.Invitation, original.Outcomes[0].Failure);
        Assert.Null(original.Outcomes[1].Failure);
        Assert.Equal(retry.CommittedVersion,
            await context.ExamSessions.Where(s => s.Id == first.Id).Select(s => s.Version).SingleAsync(Cancellation));
        Assert.Equal(2, await context.RefTests.CountAsync(t => t.ExamSessionEntryId != null, Cancellation));
        Assert.Null((await context.ExamSessionEntries.SingleAsync(e => e.Id == failed.Id, Cancellation)).ProtectedMatch);
    }

    [Fact]
    public async Task Duplicate_request_row_and_position_are_rejected_by_the_database()
    {
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var title = RefTestTitle.Create("Title");
        var session = Session(title.Id);
        context.AddRange(title, session);
        var entry = Fail(session, 1);
        Confirm(context, session, entry);
        await context.SaveChangesAsync(Cancellation);
        context.ChangeTracker.Clear();

        context.Add(ExamSession.Create(session.CreationRequestId, "Other", title.Id, session.Settings, Now));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync(Cancellation));
        context.ChangeTracker.Clear();

        var duplicate = session.AddEntry(session.CreationRequestId, entry.RowKey, 2, Now);
        context.Add(duplicate);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync(Cancellation));
        context.ChangeTracker.Clear();

        context.Add(Fail(session, 1));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync(Cancellation));
        context.ChangeTracker.Clear();

        var repeated = Fail(session, 2);
        context.Add(session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [repeated], Now));
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync(Cancellation));
        context.ChangeTracker.Clear();

        context.Remove(session);
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync(Cancellation));
        Assert.Equal(1, await context.ExamSessionEntries.CountAsync(Cancellation));
    }

    [Fact]
    public async Task Audit_contains_typed_events_without_snapshot_or_match_data()
    {
        using var database = SqliteTestDatabase.Create();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext() };
        await using var context = database.CreateContext(new AuditSaveChangesInterceptor(accessor, new AuditLogOptions()));
        var title = RefTestTitle.Create("Title");
        var session = Session(title.Id);
        var failed = Fail(session, 1);
        context.AddRange(title, session);
        var receipt = Confirm(context, session, failed);
        await context.SaveChangesAsync(Cancellation);

        session.LockRoster(Now.AddMinutes(2));
        failed.Exclude(ExamEntryDisposition.Withdrawn, Now.AddMinutes(3));
        await context.SaveChangesAsync(Cancellation);
        var events = await context.AuditEvents.Where(e => e.StreamId != title.Id.ToString()).ToListAsync(Cancellation);
        var allowed = new[] { session.Id.ToString(), failed.Id.ToString(), receipt.Id.ToString() };
        Assert.All(events, e => Assert.Contains(e.StreamId, allowed));
        Assert.Equal(6, events.Count);
        Assert.Contains(events, e => e.Type == "ExamSessionRosterLocked");
        Assert.Contains(events, e => e.Type == "ExamSessionEntryWithdrawn");
        Assert.Contains(events, e => e.Type == "ExamSessionEntryFailed" && e.Data!.Contains("Invitation"));
        var data = string.Join(" ", events.Select(e => e.Data));
        foreach (var forbidden in new[] { session.Name, session.CreationRequestId.ToString(), failed.RowKey.ToString(),
                     "match-sentinel", "EmailLookupKey", "Settings", "Outcomes", Convert.ToBase64String(new byte[32]) })
            Assert.DoesNotContain(forbidden, data, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Concurrent_change_rejects_stale_session_and_entry_writes()
    {
        using var database = SqliteTestDatabase.Create();
        await using var first = database.CreateContext();
        var title = RefTestTitle.Create("Title");
        var session = Session(title.Id);
        var entry = Fail(session, 1);
        first.AddRange(title, session);
        Confirm(first, session, entry);
        await first.SaveChangesAsync(Cancellation);

        await using var other = database.CreateContext();
        var stale = await other.ExamSessions.SingleAsync(Cancellation);
        var staleEntry = await other.ExamSessionEntries.SingleAsync(Cancellation);
        session.LockRoster(Now.AddMinutes(1));
        entry.Exclude(ExamEntryDisposition.Withdrawn, Now.AddMinutes(2));
        await first.SaveChangesAsync(Cancellation);

        var request = Guid.NewGuid();
        var late = stale.AddEntry(request, Guid.NewGuid(), 1, Now.AddMinutes(1));
        late.RecordFailure(ExamEntryFailure.Build, "check", new byte[32], Now.AddMinutes(1));
        other.AddRange(late, stale.ConfirmSubmission(request, ExamSessionOperation.Add, [late], Now.AddMinutes(1)));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => other.SaveChangesAsync(Cancellation));
        other.ChangeTracker.Clear();
        other.Attach(staleEntry);
        staleEntry.RecordRetryFailure(ExamEntryFailure.Invitation, Now.AddMinutes(3));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => other.SaveChangesAsync(Cancellation));
        Assert.Equal(1, await first.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.Equal(1, await first.ExamSessionEntries.CountAsync(Cancellation));
    }

    /// <summary>
    /// SQLite runs in memory by default. Explicit provider rehearsals use an isolated loopback
    /// container and a new database name, never a configured application connection string.
    /// </summary>
    [Fact]
    public async Task Migration_preserves_standalone_tests_and_enforces_one_attempt_per_entry()
    {
        var options = MigrationOptions();
        await using var context = new RefTestManagementContext(options);
        if (context.Database.IsSqlite())
            await context.Database.OpenConnectionAsync(Cancellation);
        var migrator = context.GetService<IMigrator>();
        // Use the current schema whenever EF reads or writes a complete RefTest.
        await migrator.MigrateAsync(cancellationToken: Cancellation);

        var title = RefTestTitle.Create("Legacy");
        var first = CreateAttempt(title.Id);
        var second = CreateAttempt(title.Id);
        context.AddRange(title, first, second);
        await context.SaveChangesAsync(Cancellation);
        context.ChangeTracker.Clear();

        // Downgrade the disposable fixture, then upgrade the populated previous schema.
        await migrator.MigrateAsync("AddDataProtectionKeys", Cancellation);
        await migrator.MigrateAsync("AddExamSessions", Cancellation);
        await migrator.MigrateAsync("AddExamSessions", Cancellation);
        await migrator.MigrateAsync(cancellationToken: Cancellation);
        var legacy = await context.RefTests.AsNoTracking().ToListAsync(Cancellation);
        Assert.Equal(2, legacy.Count);
        Assert.All(legacy, t => Assert.Null(t.ExamSessionEntryId));
        Assert.Contains(legacy, t => t.Id == first.Id);
        Assert.Contains(legacy, t => t.Id == second.Id);
        Assert.False(await context.ExamSessions.AnyAsync(Cancellation));

        var ids = Enumerable.Range(1, 200).Select(i => $"question-{i:D4}").ToArray();
        var session = ExamSession.Create(Guid.NewGuid(), new string('s', 256), title.Id,
            new ExamSessionSettings(200, 30, ExamQuestionSelection.SharedRandom, [], ids, true, false, null), Now);
        var entries = Enumerable.Range(1, 123)
            .Select(i => session.AddEntry(session.CreationRequestId, Guid.NewGuid(), i, Now)).ToArray();
        foreach (var entry in entries.Take(120))
        {
            var attempt = CreateAttempt(title.Id);
            entry.LinkAttempt(attempt, Now);
            context.Add(attempt);
        }
        foreach (var entry in entries.Skip(120))
            entry.RecordFailure(ExamEntryFailure.Build, "temporary", new byte[32], Now);
        context.Add(session);
        Confirm(context, session, entries);
        await context.SaveChangesAsync(Cancellation);
        entries[^1].Exclude(ExamEntryDisposition.Withdrawn, Now.AddMinutes(1));
        await context.SaveChangesAsync(Cancellation);
        context.ChangeTracker.Clear();

        var read = await context.ExamSessions.SingleAsync(Cancellation);
        Assert.Equal(ids, read.Settings.SharedQuestionIds);
        Assert.Equal(123, (await context.ExamSessionSubmissions.SingleAsync(Cancellation)).Outcomes.Count);
        var roster = context.ExamSessionEntries.Where(e => e.SessionId == read.Id);
        Assert.Equal(123, await roster.CountAsync(Cancellation));
        Assert.Equal(1, await roster.CountAsync(e => e.Disposition == ExamEntryDisposition.Withdrawn, Cancellation));
        Assert.Equal(2, await roster.CountAsync(e => e.Disposition == ExamEntryDisposition.Active
            && e.Failure != null, Cancellation));
        Assert.Equal(120, await context.RefTests.CountAsync(t => t.ExamSessionEntryId != null, Cancellation));

        await using var concurrent = new RefTestManagementContext(options);
        if (context.Database.IsSqlite())
            concurrent.Database.SetDbConnection(context.Database.GetDbConnection());
        var stale = await concurrent.ExamSessions.SingleAsync(Cancellation);
        read.LockRoster(Now.AddMinutes(2));
        await context.SaveChangesAsync(Cancellation);
        stale.LockRoster(Now.AddMinutes(3));
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => concurrent.SaveChangesAsync(Cancellation));

        // Bypass the domain guard deliberately to prove the database constraint independently.
        var duplicate = CreateAttempt(title.Id);
        context.Add(duplicate).Property(t => t.ExamSessionEntryId).CurrentValue = entries[0].Id;
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync(Cancellation));
        context.ChangeTracker.Clear();
        Assert.Equal(122, await context.RefTests.CountAsync(Cancellation));
    }

    internal static DbContextOptions<RefTestManagementContext> MigrationOptions()
    {
        var builder = new DbContextOptionsBuilder<RefTestManagementContext>()
            .AddInterceptors(new ConcurrencyTokenInterceptor());
        var provider = Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER") ?? "SQLite";
        var assembly = $"RefTestManagement.Migrations.{provider}";
        if (provider == "SQLite")
            return builder.UseSqlite("Data Source=:memory:", x => x.MigrationsAssembly(assembly)).Options;

        if (!ushort.TryParse(Environment.GetEnvironmentVariable("RTM895_TEST_PORT"), out var port) || port == 0)
            throw new InvalidOperationException("A disposable database port is required.");
        var password = Environment.GetEnvironmentVariable("RTM895_TEST_PASSWORD");
        if (string.IsNullOrEmpty(password) || !password.All(char.IsAsciiLetterOrDigit))
            throw new InvalidOperationException("A temporary alphanumeric test password is required.");
        var database = $"rtm895_{Guid.NewGuid():N}";
        switch (provider)
        {
            case "SqlServer":
                builder.UseSqlServer($"Server=127.0.0.1,{port};Database={database};User Id=sa;Password={password};TrustServerCertificate=True",
                    x => x.MigrationsAssembly(assembly));
                break;
            case "PostgreSQL":
                builder.UseNpgsql($"Host=127.0.0.1;Port={port};Database={database};Username=postgres;Password={password}",
                    x => x.MigrationsAssembly(assembly));
                break;
            case "MySQL":
                builder.UseMySQL($"Server=127.0.0.1;Port={port};Database={database};User=root;Password={password}",
                    x => x.MigrationsAssembly(assembly));
                break;
            default:
                throw new InvalidOperationException("Unknown test provider.");
        }

        return builder.Options;
    }

    private static ExamSession Session(Guid titleId) =>
        ExamSession.Create(Guid.NewGuid(), "session-name-sentinel", titleId,
            new ExamSessionSettings(1, 20, ExamQuestionSelection.SharedRandom, [], ["q"], true, false, null), Now);

    private static ExamSessionEntry Fail(ExamSession session, int position)
    {
        var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), position, Now);
        entry.RecordFailure(ExamEntryFailure.Invitation, "match-sentinel", new byte[32], Now);
        return entry;
    }

    private static ExamSessionSubmission Confirm(
        RefTestManagementContext context, ExamSession session, params ExamSessionEntry[] entries)
    {
        var receipt = session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, entries, Now);
        context.ExamSessionEntries.AddRange(entries);
        context.ExamSessionSubmissions.Add(receipt);
        return receipt;
    }
}
