using System.Globalization;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Each test owns one migrated database. Only a single-connection SQLite test shares its connection.</summary>
internal sealed class TemplateDatabase : IAsyncDisposable
{
    private readonly string? _file;
    internal DbContextOptions<RefTestManagementContext> Options { get; }
    internal RefTestManagementContext Db { get; }

    private TemplateDatabase(bool concurrent)
    {
        Options = ExamSessionPersistenceTests.MigrationOptions();
        if (concurrent && (Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER") ?? "SQLite") == "SQLite")
        {
            _file = Path.Combine(Path.GetTempPath(), $"rtm896-{Guid.NewGuid():N}.sqlite");
            var connection = new SqliteConnectionStringBuilder { DataSource = _file, Pooling = false };
            Options = new DbContextOptionsBuilder<RefTestManagementContext>(Options)
                .UseSqlite(connection.ToString(), sqlite => sqlite.MigrationsAssembly("RefTestManagement.Migrations.SQLite"))
                .Options;
        }
        Db = new RefTestManagementContext(Options);
    }

    internal static async Task<TemplateDatabase> OpenAsync(CancellationToken ct,
        string? targetMigration = null, bool concurrent = false)
    {
        var fixture = new TemplateDatabase(concurrent);
        try
        {
            var db = fixture.Db;
            if (db.Database.IsSqlite())
            {
                Assert.Equal("SQLite", Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER") ?? "SQLite");
                if (!concurrent) await db.Database.OpenConnectionAsync(ct);
            }
            await db.GetService<IMigrator>().MigrateAsync(targetMigration, ct);
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    internal IDbContextFactory<RefTestManagementContext> Factory(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<RefTestManagementContext>(Options)
            .AddInterceptors(interceptors).Options;
        return new SettingsTestFactory(() =>
        {
            var context = new RefTestManagementContext(options);
            if (_file is null && Db.Database.IsSqlite())
                context.Database.SetDbConnection(Db.Database.GetDbConnection());
            return context;
        });
    }

    internal EfRefTestTemplateStore Store(params IInterceptor[] interceptors) =>
        new(Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()), .. interceptors]));

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        if (_file is not null) File.Delete(_file);
    }
}

public sealed class TemplatePersistenceTests
{
    private static readonly DateTime Now = new DateTime(2026, 12, 31, 11, 0, 0, DateTimeKind.Utc).AddTicks(123);
    private static readonly ReusableExamConfiguration Random = new(
        new QuestionSelectionSpec(ExamQuestionSelection.SharedRandom, 30), 60, InvitationMode.Disabled, false);

    [Fact]
    public async Task MaximumDocumentAndUnicodeNameSurviveNewContextsAndDetachedDraftEdits()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var numbers = Enumerable.Range(1, 200)
            .Select(i => i.ToString(CultureInfo.InvariantCulture).PadLeft(256, '\u00e9')).ToArray();
        var configuration = new ReusableExamConfiguration(new(ExamQuestionSelection.Fixed, 200, numbers),
            int.MaxValue, InvitationMode.Scheduled, true, new(80, 1, -1, 0, false, false),
            new(PublicationMode.Immediate, PublicationMode.SessionClose));
        Assert.True(configuration.Serialize().Length > 300_000);
        var name = new string('É', 98) + "\U00010400";
        var saved = await database.Store().CreateAsync(RefTestTemplate.Create(name, configuration, Now), ct);
        var read = Assert.IsType<RefTestTemplate>(await database.Store().ReadAsync(saved.Id, ct));
        Assert.NotSame(saved, read);
        Assert.Equal(name, read.Name);
        Assert.Equal(configuration, read.ForDraft());
        Assert.Equal(Now, read.CreatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, read.CreatedAtUtc.Kind);
        Assert.Equal(Now, read.UpdatedAtUtc);
        Assert.Equal(1, read.Version);
        read.Update("Local edit", Random, Now.AddMinutes(1));
        var unchanged = Assert.IsType<RefTestTemplate>(await database.Store().ReadAsync(saved.Id, ct));
        Assert.Equal(configuration, unchanged.ForDraft());
        Assert.Equal(name, unchanged.Name);
        Assert.False(await database.Db.RefTests.AnyAsync(ct));
        Assert.False(await database.Db.ExamSessions.AnyAsync(ct));
        Assert.False(await database.Db.RefTestTitles.AnyAsync(ct));
        Assert.False(await database.Db.Jobs.AnyAsync(ct));
        Assert.False(await database.Db.ApplicationSettings.AnyAsync(ct));
    }

    [Fact]
    public async Task ActivePagesHaveStableOrderingLiteralSearchAndReusableNamesAfterRetirement()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var store = database.Store();
        async Task<RefTestTemplate> Add(string name) =>
            await store.CreateAsync(RefTestTemplate.Create(name, Random, Now), ct);

        foreach (var (offset, limit) in new[] { (-1, 1), (int.MaxValue, 1), (0, 0), (0, 51) })
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => store.ListAsync(null, offset, limit, ct));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => store.ListAsync(new string('e', 101), 0, 20, ct));
        Assert.Empty((await store.ListAsync(null, 0, 50, ct)).Items);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            store.CreateAsync(RefTestTemplate.Create("Cancelled", Random, Now), cancelled.Token));
        Assert.False(await database.Db.RefTestTemplates.AnyAsync(ct));

        var third = await Add("Exam C");
        var first = await Add("Exam A");
        var second = await Add("Exam B");
        var literal = await Add("Été %_[");
        var page = await store.ListAsync(" exAm ", 0, 2, ct);
        Assert.Equal([first.Id, second.Id], page.Items.Select(item => item.Id));
        Assert.True(page.HasMore);
        var tail = await store.ListAsync("EXAM", 2, 2, ct);
        Assert.Equal(third.Id, Assert.Single(tail.Items).Id);
        Assert.False(tail.HasMore);
        foreach (var filter in new[] { "%", "_", "[", "e\u0301te\u0301" })
            Assert.Equal(literal.Id, Assert.Single((await store.ListAsync(filter, 0, 20, ct)).Items).Id);

        var unchanged = await store.UpdateAsync(first.Id, 1, " Exam A ", Random, Now.AddMinutes(1), ct);
        Assert.Equal(1, unchanged.Version);
        Assert.Equal(Now, unchanged.UpdatedAtUtc);
        Assert.Equal(4, await database.Db.AuditEvents.CountAsync(ct));
        var retired = await store.RetireAsync(first.Id, 1, Now.AddMinutes(2), ct);
        Assert.Equal(2, retired.Version);
        Assert.Null(await store.ReadAsync(first.Id, ct));
        Assert.Empty((await store.ListAsync("Exam A", 0, 20, ct)).Items);
        var replacement = await Add(" EXAM a ");
        Assert.NotEqual(first.Id, replacement.Id);
        Assert.Equal(replacement.Id, Assert.Single((await store.ListAsync("Exam A", 0, 20, ct)).Items).Id);
        var original = await database.Db.RefTestTemplates.AsNoTracking().SingleAsync(t => t.Id == first.Id, ct);
        Assert.Equal(Now.AddMinutes(2), original.RetiredAtUtc);
        Assert.Equal(DateTimeKind.Utc, original.RetiredAtUtc!.Value.Kind);
        Assert.Equal(6, await database.Db.AuditEvents.CountAsync(ct));
    }

    [Fact]
    public async Task AnUnknownDocumentCanStillBeListedAndRetiredButCannotSupplyADraft()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var store = database.Store();
        var saved = await store.CreateAsync(RefTestTemplate.Create("Unsupported", Random, Now), ct);
        await database.Db.RefTestTemplates.Where(t => t.Id == saved.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(t => EF.Property<string>(t, "_document"),
                """{"Version":999}"""), ct);
        Assert.Equal(saved.Id, Assert.Single((await store.ListAsync(null, 0, 20, ct)).Items).Id);
        var unreadable = Assert.IsType<RefTestTemplate>(await store.ReadAsync(saved.Id, ct));
        Assert.ThrowsAny<JsonException>(() => unreadable.ForDraft());
        await store.RetireAsync(saved.Id, saved.Version, Now.AddMinutes(1), ct);
        Assert.Empty((await store.ListAsync(null, 0, 20, ct)).Items);
    }
}
