using System.Data.Common;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupRetentionTests
{
    private static ParticipantGroupPrivacyService Service(TemplateDatabase database, TimeProvider clock,
        params IInterceptor[] interceptors) =>
        new(database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
            .. interceptors]), clock);

    private static async Task<ParticipantGroup> SeedAsync(TemplateDatabase database, DateTime confirmed,
        int count, CancellationToken ct)
    {
        var group = ParticipantGroup.Create("Retention", confirmed);
        for (var index = 0; index < count; index++)
        {
            var contact = ParticipantContact.Create($"Entry{index}", "Group", $"row{index}@example.invalid");
            group.Add(group.Version, contact, true, false, confirmed);
        }
        database.Db.ParticipantGroups.Add(group);
        await database.Db.SaveChangesAsync(ct);
        database.Db.ChangeTracker.Clear();
        return group;
    }

    private sealed class FailMailboxSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context!.ChangeTracker.Entries<PrivacyWithdrawalChallenge>()
                .Any(entry => entry.State == EntityState.Modified))
                throw new InvalidOperationException("Simulated mailbox cleanup failure.");
            return ValueTask.FromResult(result);
        }
    }

    [Fact]
    public async Task FailureRollsBackMemberAndAuditWithoutStrandingLaterPagesAtTheSameExpiry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var clock = new GroupStoreFixture(database);
        const int count = ParticipantGroupPrivacyService.PageSize + 2;
        var group = await SeedAsync(database, clock.Now, count, ct);
        var db = database.Db;
        var first = await db.ParticipantGroupMembers.AsNoTracking().OrderBy(m => m.Id).FirstAsync(ct);
        clock.Now = first.ExpiresAtUtc.AddTicks(-1);
        Assert.Equal((0, 0), await Service(database, clock).ExpireAsync(ct));
        var challenge = PrivacyWithdrawalChallenge.Create(first.Email,
            PrivacyWithdrawalChallenge.HashNormalizedEmail(first.Contact.MailboxKey), Guid.NewGuid().ToString("N"),
            "synthetic-delivery", clock.Now, clock.Now.AddHours(1), 0, matchingMembershipCount: 1);
        db.PrivacyWithdrawalChallenges.Add(challenge);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        clock.Now = first.ExpiresAtUtc;
        Assert.Equal((count - 1, 1), await Service(database, clock, new FailMailboxSave()).ExpireAsync(ct));
        Assert.Equal(first.Id, await db.ParticipantGroupMembers.Select(m => m.Id).SingleAsync(ct));
        Assert.True((await db.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(ct)).IsPendingAt(clock.Now));
        Assert.Equal(group.Version + count - 1, await db.ParticipantGroups.Select(g => g.Version).SingleAsync(ct));
        Assert.Equal(count - 1, await db.AuditEvents.CountAsync(e => e.Type == "ParticipantGroupExpired", ct));

        Assert.Equal((1, 0), await Service(database, clock).ExpireAsync(ct));
        Assert.False(await db.ParticipantGroupMembers.AnyAsync(ct));
        var cleaned = await db.PrivacyWithdrawalChallenges.AsNoTracking().SingleAsync(ct);
        Assert.Empty(cleaned.Email);
        Assert.Null(cleaned.KeyHash);
        Assert.Null(cleaned.ProtectedDeliveryKey);
        Assert.Equal(group.Version + count, await db.ParticipantGroups.Select(g => g.Version).SingleAsync(ct));
        Assert.Equal(count, await db.AuditEvents.CountAsync(e => e.Type == "ParticipantGroupExpired", ct));
        Assert.False(await db.Jobs.AnyAsync(ct));
    }

    // Let another context commit between reading the page and acquiring the first serializable lock.
    private sealed class BeforeTransaction(Func<CancellationToken, Task> action) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            await action(cancellationToken);
            return result;
        }
    }

    [Theory]
    [InlineData(ParticipantGroupChange.Renewed)]
    [InlineData(ParticipantGroupChange.Corrected)]
    public async Task StaleCandidateCannotPurgeAReconfirmedOrCorrectedMember(ParticipantGroupChange change)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var worker = new GroupStoreFixture(database);
        var group = await SeedAsync(database, worker.Now, 1, ct);
        var member = Assert.Single(group.Members);
        worker.Now = member.ExpiresAtUtc;
        var staff = new GroupStoreFixture(database) { Now = worker.Now.AddMinutes(-1) };
        var replacement = change == ParticipantGroupChange.Corrected
            ? ParticipantContact.Create("Corrected", "Entry", "new@example.invalid") : null;
        var edit = new BeforeTransaction(token => staff.Store().ChangeAsync(new(new(group.Id, group.Version),
            change, Member: new(member.Id, member.Version), Contact: replacement, StorageAuthorized: true), token));
        Assert.Equal((0, 0), await Service(database, worker, edit).ExpireAsync(ct));
        var saved = await database.Db.ParticipantGroupMembers.AsNoTracking().SingleAsync(ct);
        Assert.Equal(member.Version + 1, saved.Version);
        Assert.Equal(replacement ?? member.Contact, saved.Contact);
        Assert.Equal(staff.Now.AddMonths(12), saved.ExpiresAtUtc);
        Assert.Equal($"ParticipantGroup{change}", await database.Db.AuditEvents.Select(e => e.Type).SingleAsync(ct));
    }

    [Fact]
    public async Task ClockIsRecheckedAndOnlyOneCompetingWorkerCanCommitExpiry()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var clock = new GroupStoreFixture(database);
        var group = await SeedAsync(database, clock.Now, 1, ct);
        var due = Assert.Single(group.Members).ExpiresAtUtc;
        clock.Now = due;
        var rewind = new BeforeTransaction(_ =>
        {
            clock.Now = due.AddTicks(-1);
            return Task.CompletedTask;
        });
        Assert.Equal((0, 0), await Service(database, clock, rewind).ExpireAsync(ct));
        Assert.True(await database.Db.ParticipantGroupMembers.AnyAsync(ct));

        clock.Now = due;
        var winner = (0, 0);
        var competition = new BeforeTransaction(async token =>
        {
            winner = await Service(database, clock).ExpireAsync(token);
        });
        Assert.Equal((0, 0), await Service(database, clock, competition).ExpireAsync(ct));
        Assert.Equal((1, 0), winner);
        Assert.False(await database.Db.ParticipantGroupMembers.AnyAsync(ct));
        Assert.Equal(group.Version + 1, await database.Db.ParticipantGroups.Select(g => g.Version).SingleAsync(ct));
        Assert.Equal("ParticipantGroupExpired", await database.Db.AuditEvents.Select(e => e.Type).SingleAsync(ct));
    }

    private sealed class RetentionLogger : ILogger<PrivacyRetentionService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception) + exception);
    }

    [Fact]
    public async Task DailySweepRequiresNoToggleServiceAndSanitizesFailuresWithoutSuppressingExamRetention()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var database = await TemplateDatabase.OpenAsync(ct);
        var clock = new GroupStoreFixture(database);
        var group = await SeedAsync(database, clock.Now, 1, ct);
        var member = Assert.Single(group.Members);
        clock.Now = member.ExpiresAtUtc;
        var logger = new RetentionLogger();
        var fail = false;
        var examPasses = 0;
        var marker = MailboxReviewRequirement.Raise(TokenService.HashBytes(member.Contact.MailboxKey),
            MailboxReviewReason.Dispute, clock.Now.AddMonths(-12));
        database.Db.MailboxReviewRequirements.Add(marker);
        await database.Db.SaveChangesAsync(ct);
        database.Db.ChangeTracker.Clear();
        await using var services = new ServiceCollection()
            .AddSingleton(database.Db)
            .AddScoped<ParticipantGroupPrivacyService>(_ =>
                fail ? throw new InvalidOperationException(member.Email) : Service(database, clock))
            .AddScoped<MailboxReviewMaintenance>(_ =>
                fail ? throw new InvalidOperationException(member.Email) : new(database.Factory()))
            .AddScoped<IRefTestPrivacyErasureService>(_ =>
            {
                examPasses++;
                return new RefTestPrivacyErasureService(database.Db, clock);
            })
            .BuildServiceProvider();
        using var worker = new PrivacyRetentionService(services.GetRequiredService<IServiceScopeFactory>(),
            logger, new PrivacyConfiguration { RetentionYears = 3 }, clock);
        await worker.RunDailyPassAsync(ct);
        Assert.False(await database.Db.ParticipantGroupMembers.AnyAsync(ct));
        Assert.False(await database.Db.MailboxReviewRequirements.AnyAsync(ct));
        Assert.Contains(logger.Messages, entry => entry.Contains("Mailbox review retention recorded", StringComparison.Ordinal));
        fail = true;
        await worker.RunDailyPassAsync(ct);
        Assert.Equal(2, examPasses);
        Assert.Contains(logger.Messages, entry => entry.Contains("pass failed", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, entry => entry.Contains("Mailbox review retention pass failed", StringComparison.Ordinal));
        Assert.All(logger.Messages, entry => Assert.DoesNotContain(member.Email, entry, StringComparison.Ordinal));
    }
}
