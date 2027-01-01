using System.Data;
using System.Data.Common;
using System.Reflection;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RecipientDispatchRaceTests
{
    private const string Original = "original@example.invalid";
    private const string Corrected = "corrected@example.invalid";
    private static readonly DateTime Now = new(2031, 1, 1, 9, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private readonly Clock _clock = new();
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly List<string> _submissions = [];
    private int _renders;
    private string? _lastBinding;

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Theory]
    [InlineData("before claim")]
    [InlineData("before render")]
    [InlineData("after render")]
    [InlineData("first reservation")]
    [InlineData("retry reservation")]
    public async Task CorrectionWinsAndOnlyTheSuccessorCanSend(string boundary)
    {
        var ct = Cancellation;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var id = await SeedAsync(database.Db);
        var retry = boundary == "retry reservation";
        var claim = boundary == "before claim" ? null : await ClaimAsync(database, id, retry);
        var stale = await database.Db.Jobs.AsNoTracking().SingleAsync(ct);
        RecipientInvitationOutcome? outcome = null;
        async Task Correct() => outcome = await CorrectAsync(database);

        if (boundary is "before claim" or "before render")
            await Correct();
        if (claim != null)
            await DispatchAsync(database, claim,
                afterRender: boundary == "after render" ? Correct : null,
                beforeReservation: boundary is "first reservation" or "retry reservation" ? Correct : null);

        Assert.Equal(RecipientInvitationOutcome.Carried, outcome);
        Assert.Equal(boundary is "before claim" or "before render" ? 0 : retry ? 2 : 1, _renders);
        Assert.Equal(retry ? 1 : 0, _submissions.Count);
        Assert.Null(await Queue(database.Db).ClaimJobAsync(id, 3, TimeSpan.FromMinutes(2), ct));
        await DispatchAsync(database, stale);
        Assert.Equal(retry ? 1 : 0, _submissions.Count);
        if (claim != null)
        {
            // Even the original worker's terminal write cannot overwrite the correction.
            claim.MarkAsCompleted(Now);
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => database.Db.SaveChangesAsync(ct));
            database.Db.ChangeTracker.Clear();
        }

        await using var check = await database.Factory().CreateDbContextAsync(ct);
        var prior = await check.Jobs.SingleAsync(j => j.Id == id, ct);
        Assert.Equal(JobDisposition.Obsolete, prior.Disposition);
        var oldReceipts = await check.MailDispatchReceipts.Where(r => r.JobId == id).ToListAsync(ct);
        if (retry)
            Assert.Equal(DispatchState.Retired, Assert.Single(oldReceipts).State);
        else
            Assert.Empty(oldReceipts);
        var current = await check.RefTests.SingleAsync(ct);
        Assert.Equal(Corrected, current.Email);
        Assert.Null(current.InvitationSentAt);
        Assert.NotNull(current.ProtectedInvitationToken);
        var successor = await check.Jobs.SingleAsync(j => j.Id != id, ct);
        Assert.Equal(JobStatus.Pending, successor.Status);
        Assert.Equal(retry ? 1 : 0, successor.Attempts);
        Assert.Null(successor.ProtectedRecipientKey);

        var replacement = await ClaimAsync(database, successor.Id);
        await DispatchAsync(database, replacement);
        await DispatchAsync(database, replacement);
        string[] expected = retry ? [Original, Corrected] : [Corrected];
        Assert.Equal(expected, _submissions);
        Assert.True(_lastBinding == current.Token);
        Assert.Equal(Now, (await check.RefTests.AsNoTracking().SingleAsync(ct)).InvitationSentAt);
        Assert.Equal(DispatchState.Accepted,
            (await check.MailDispatchReceipts.SingleAsync(r => r.JobId == successor.Id, ct)).State);
    }

    [Theory]
    [InlineData(false, DispatchState.Accepted)]
    [InlineData(true, DispatchState.Accepted)]
    [InlineData(false, DispatchState.Uncertain)]
    [InlineData(true, DispatchState.Uncertain)]
    [InlineData(false, DispatchState.Ready)]
    public async Task ReservationWinsAndTheLateOutcomeStaysWithTheOriginalSlot(bool retry, DispatchState response)
    {
        var ct = Cancellation;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var id = await SeedAsync(database.Db);
        var claim = await ClaimAsync(database, id, retry);
        var stale = await database.Db.Jobs.AsNoTracking().SingleAsync(ct);
        RecipientInvitationOutcome? outcome = null;
        string? reservedSlot = null;

        Task SendAsync() => DispatchAsync(database, claim, response, afterReservation: async () =>
        {
            await using var observer = await database.Factory().CreateDbContextAsync(ct);
            reservedSlot = await observer.MailDispatchReceipts.Where(r => r.State == DispatchState.Reserved)
                .Select(r => r.Slot).SingleAsync(ct);
            outcome = await CorrectAsync(database);
        });
        if (response == DispatchState.Ready)
            await Assert.ThrowsAsync<EmailException>(SendAsync);
        else
            await SendAsync();

        Assert.Equal(RecipientInvitationOutcome.Reconciliation, outcome);
        await DispatchAsync(database, stale);
        Assert.Equal(retry ? 2 : 1, _submissions.Count);
        Assert.All(_submissions, address => Assert.Equal(Original, address));
        await using var check = await database.Factory().CreateDbContextAsync(ct);
        var current = await check.RefTests.SingleAsync(ct);
        Assert.Equal(Corrected, current.Email);
        Assert.False(_lastBinding == current.Token);
        Assert.Null(current.InvitationSentAt);
        var terminal = await check.Jobs.SingleAsync(ct);
        Assert.Equal(id, terminal.Id);
        Assert.Equal(JobStatus.Failed, terminal.Status);
        Assert.Equal(JobDisposition.ReconciliationRequired, terminal.Disposition);
        Assert.Null(await Queue(check).ClaimJobAsync(id, 3, TimeSpan.FromMinutes(2), ct));
        var receipt = await check.MailDispatchReceipts.SingleAsync(ct);
        Assert.Equal(id, receipt.JobId);
        Assert.True(reservedSlot == receipt.Slot);
        Assert.Equal(response, receipt.State);
    }

    [Fact]
    public async Task AReadySlotForAnotherRecipientRequiresReconciliation()
    {
        var ct = Cancellation;
        await using var database = await TemplateDatabase.OpenAsync(ct, concurrent: true);
        var id = await SeedAsync(database.Db);
        var claim = await ClaimAsync(database, id, retry: true);
        await using (var writer = await database.Factory().CreateDbContextAsync(ct))
        {
            var ready = await writer.MailDispatchReceipts.SingleAsync(ct);
            var wrongSlot = (ready.Slot[0] == '0' ? '1' : '0') + ready.Slot[1..];
            writer.MailDispatchReceipts.Remove(ready);
            writer.MailDispatchReceipts.Add(MailDispatchReceipt.Create(id, wrongSlot, Now));
            await writer.SaveChangesAsync(ct);
        }

        Assert.Equal(RecipientInvitationOutcome.Reconciliation, await CorrectAsync(database));

        await DispatchAsync(database, claim);
        Assert.Equal(Original, Assert.Single(_submissions));
        await using var check = await database.Factory().CreateDbContextAsync(ct);
        Assert.Equal(JobDisposition.ReconciliationRequired, (await check.Jobs.SingleAsync(ct)).Disposition);
        Assert.Null((await check.RefTests.SingleAsync(ct)).InvitationSentAt);
    }

    private async Task<Guid> SeedAsync(RefTestManagementContext db)
    {
        var provider = (Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER") ?? "SQLite") switch
        {
            "SQLite" => "Microsoft.EntityFrameworkCore.Sqlite",
            "SqlServer" => "Microsoft.EntityFrameworkCore.SqlServer",
            "PostgreSQL" => "Npgsql.EntityFrameworkCore.PostgreSQL",
            "MySQL" => "MySql.EntityFrameworkCore",
            _ => throw new InvalidOperationException("Unknown test provider.")
        };
        Assert.Equal(provider, db.Database.ProviderName);
        var migrations = db.Database.GetMigrations().ToArray();
        Assert.NotEmpty(migrations);
        Assert.Equal(migrations, await db.Database.GetAppliedMigrationsAsync(Cancellation));

        var title = RefTestTitle.Create("Delivery race");
        db.RefTestTitles.Add(title);
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", Original, 1, 30, ["q1"], true, false,
            now: Now, schedule: new(InvitationMode.AtOpening, Now, Now, Now.AddDays(7), "UTC"));
        db.RefTests.Add(attempt);
        var enqueue = new JobEnqueueService(db, new RefTestInvitationTokenProtection(_keys),
            NullLogger<JobEnqueueService>.Instance, _clock);
        await enqueue.EnqueueInvitationEmailAsync(attempt, cancellationToken: Cancellation);
        return await db.Jobs.Select(j => j.Id).SingleAsync(Cancellation);
    }

    private EfJobQueueStore Queue(RefTestManagementContext db) =>
        new(db, NullLogger<EfJobQueueStore>.Instance, _clock);

    private async Task<Job> ClaimAsync(TemplateDatabase database, Guid id, bool retry = false)
    {
        var ct = Cancellation;
        var db = database.Db;
        var job = await Queue(db).ClaimJobAsync(id, 3, TimeSpan.FromMinutes(2), ct);
        Assert.NotNull(job);
        if (!retry)
            return job;

        // A genuine provider rejection is the only way to retry a frozen slot.
        await Assert.ThrowsAsync<EmailException>(() => DispatchAsync(database, job, DispatchState.Ready));
        Assert.Equal(DispatchState.Ready, (await db.MailDispatchReceipts.AsNoTracking().SingleAsync(ct)).State);
        job.MarkAsFailed("Rejected", 3, Now);
        await db.SaveChangesAsync(ct);
        return await ClaimAsync(database, id);
    }

    private async Task<RecipientInvitationOutcome> CorrectAsync(TemplateDatabase database)
    {
        var ct = Cancellation;
        await using var db = await database.Factory().CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var attempt = await db.RefTests.SingleAsync(ct);
        var work = await RecipientInvitationWork.RetireAsync(db, attempt, Now, ct, _keys);
        attempt.UpdateBasicDetails(attempt.FirstName, attempt.LastName, Corrected);
        var outcome = work.Stage(db, attempt, new RefTestInvitationTokenProtection(_keys), Now,
            TimeSpan.FromDays(7), 3, request: false);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return outcome;
    }

    private async Task DispatchAsync(TemplateDatabase database, Job claim, DispatchState response = DispatchState.Accepted,
        Func<Task>? afterRender = null, Func<Task>? beforeReservation = null, Func<Task>? afterReservation = null)
    {
        var mail = DispatchProxy.Create<IEmailService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)mail).Call = (method, args) =>
        {
            Assert.Equal(nameof(IEmailService.SendRefTestInvitationAsync), method);
            return SendAsync(args);
        };
        async Task<bool> SendAsync(object?[] args)
        {
            _renders++;
            if (afterRender != null)
                await afterRender();
            var reserve = (Func<CancellationToken, Task<bool>>)args[7]!;
            if (!await reserve((CancellationToken)args[8]!))
                return false;
            _submissions.Add((string)args[2]!);
            _lastBinding = RefTest.HashToken((string)args[3]!);
            if (afterReservation != null)
                await afterReservation();
            if (response == DispatchState.Uncertain)
                throw new HttpRequestException("Acknowledgement lost.");
            return response == DispatchState.Accepted;
        }

        var factory = beforeReservation == null
            ? database.Factory() : database.Factory(new BeforeReservation(beforeReservation));
        await using var worker = await database.Factory().CreateDbContextAsync(Cancellation);
        var handler = new InvitationEmailJobHandler(mail, worker, SessionStartFixture.Subscriptions(),
            new RefTestInvitationTokenProtection(_keys), NullLogger<InvitationEmailJobHandler>.Instance,
            timeProvider: _clock, features: FeatureCreationTests.Access(), receipts: new(factory, _keys, _clock));
        await handler.HandleAsync(claim, Cancellation);
    }

    // Let the correction commit after eligibility was read but before the reservation takes its first lock.
    private sealed class BeforeReservation(Func<Task> correct) : DbTransactionInterceptor
    {
        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            await correct();
            return result;
        }
    }
}
