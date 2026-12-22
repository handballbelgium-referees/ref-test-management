using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Creation;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Email;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class OperationReceiptTests
{
    private static HttpContextAccessor Request(string actor = "operator", int hoursAgo = 0)
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([
                new Claim("sub", actor), new Claim("permissions", Permissions.RefTests.Approve)], "Test"))
        };
        var issued = DateTimeOffset.UtcNow.AddHours(-hoursAgo).ToUnixTimeMilliseconds();
        http.Request.Headers["Idempotency-Key"] = $"{issued}.{Guid.NewGuid():D}";
        return new HttpContextAccessor { HttpContext = http };
    }

    private static JobEnqueueService Queue(RefTestManagementContext db) =>
        new(db, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);

    private sealed class BeforeSave(Func<Task> commitWinner) : SaveChangesInterceptor
    {
        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await commitWinner();
            return result;
        }
    }

    [Fact]
    public async Task MissingHeaderOnRecoveryAwareClientCannotBypassReceipts()
    {
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var request = Request();
        request.HttpContext!.Request.Headers.Remove("Idempotency-Key");
        request.HttpContext.Request.QueryString = new QueryString("?requireOperationKey=true");
        await Assert.ThrowsAsync<GraphQLException>(() => OperationReplay.OpenAsync(
            request, context, "create", 1, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task StatusIsBoundToActorIssuerAndOperation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var request = Request();
        var key = request.HttpContext!.Request.Headers["Idempotency-Key"].ToString();
        var (store, _) = await OperationReplay.OpenAsync(
            request, context, nameof(RefTestUpdateMutations.ExtendRefTestTimeAsync), 5, ct);
        store!.Stage("extended");
        await context.SaveChangesAsync(ct);
        Task<OperationReceiptStatus> Status(string value) =>
            OperationStatusQueries.GetExtensionOperationStatusAsync(value, context, request, TimeProvider.System, ct);

        Assert.Equal(OperationReceiptStatus.Committed, await Status(key));
        Assert.Equal(OperationReceiptStatus.Unknown, await OperationStatusQueries.GetCreateOperationStatusAsync(
            key, context, request, TimeProvider.System, ct));
        request.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim("sub", "operator", ClaimValueTypes.String, "another issuer")], "Test"));
        Assert.Equal(OperationReceiptStatus.Unknown, await Status(key));
        request.HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "other")], "Test"));
        Assert.Equal(OperationReceiptStatus.Unknown, await Status(key));
        var expired = $"{DateTimeOffset.UtcNow.AddDays(-2).ToUnixTimeMilliseconds()}.{Guid.NewGuid():D}";
        await Assert.ThrowsAsync<GraphQLException>(() => Status(expired));
    }

    [Fact]
    public async Task CleanupKeepsLiveAndRecentlyExpiredReceiptsOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        foreach (var offset in new[] { -120, -30, 60 })
            context.OperationReceipts.Add(new OperationReceipt
            {
                Id = offset.ToString(), Fingerprint = "sample", Outcome = "saved",
                ExpiresAt = DateTime.UtcNow.AddMinutes(offset)
            });
        await context.SaveChangesAsync(ct);
        await OperationReceiptCleanupService.RemoveExpiredAsync(context, TimeProvider.System, ct);
        Assert.Equal(["-30", "60"], await context.OperationReceipts.OrderBy(x => x.ExpiresAt)
            .Select(x => x.Id).ToArrayAsync(ct));
    }

    [Fact]
    public async Task CompetingCommitRollsBackItsSideEffectAndAnotherActorIsIndependent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        var request = Request();
        await using var winner = db.CreateContext();
        await using var loser = db.CreateContext();
        var (first, _) = await OperationReplay.OpenAsync(request, winner, "create", 1, ct);
        var (second, _) = await OperationReplay.OpenAsync(request, loser, "create", 1, ct);
        first!.Stage("saved");
        second!.Stage("saved");
        winner.RefTestTitles.Add(RefTestTitle.Create("First"));
        loser.RefTestTitles.Add(RefTestTitle.Create("Second"));
        await winner.SaveChangesAsync(ct);
        await Assert.ThrowsAsync<DbUpdateException>(() => loser.SaveChangesAsync(ct));
        Assert.Single(await winner.RefTestTitles.ToListAsync(ct));

        request.HttpContext!.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "other")], "Test"));
        var (_, previous) = await OperationReplay.OpenAsync(request, winner, "create", 1, ct);
        Assert.Null(previous);
    }

    [Fact]
    public async Task ReplayingCreationDoesNotRebuildTheBatchOrRepublishItsEvents()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        var request = Request();
        var (events, recorder) = CreateRefTestsHandlerTests.SubscriptionCounter.Create();
        var input = new CreateRefTestsInput(new Title(null, "Review"),
            [new User("Test", "Fixture", "test@example.invalid")], 2, false, 30, SendAutomatedInvitations: true);
        async Task<CreateRefTestsResult> Create(CreateRefTestsInput data)
        {
            await using var context = db.CreateContext();
            return await RefTestCreationMutations.CreateRefTestsAsync(data, context,
                new CreateRefTestsHandlerTests.FakeQuestions(), Queue(context), events, request,
                NullLoggerFactory.Instance, ct);
        }

        CreateRefTestsResult? winner = null;
        await using var racing = db.CreateContext(new BeforeSave(async () => { winner = await Create(input); }));
        var first = await RefTestCreationMutations.CreateRefTestsAsync(input, racing,
            new CreateRefTestsHandlerTests.FakeQuestions(), Queue(racing), events, request,
            NullLoggerFactory.Instance, ct);
        Assert.NotNull(winner);
        Assert.Equal(Assert.Single(winner.CreatedRefTests).Id, Assert.Single(first.CreatedRefTests).Id);
        var replay = await Create(input);
        Assert.Equal(Assert.Single(first.CreatedRefTests).Id, Assert.Single(replay.CreatedRefTests).Id);
        Assert.Equal(1, recorder.Created);
        await Assert.ThrowsAsync<GraphQLException>(() => Create(input with { MaxTimeInMinutes = 45 }));
        await using var verify = db.CreateContext();
        Assert.Single(await verify.RefTests.ToListAsync(ct));
        Assert.Single(await verify.Jobs.ToListAsync(ct));
        Assert.DoesNotContain("@", (await verify.OperationReceipts.SingleAsync(ct)).Outcome);
    }

    [Fact]
    public async Task ExtensionIsAppliedOnceAndAnExpiredKeyIsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        context.RefTestTitles.Add(title);
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q1"], false, false);
        test.AcceptPrivacyNotice("v1");
        test.Start("v1");
        context.RefTests.Add(test);
        await context.SaveChangesAsync(ct);
        var (events, _) = RefTestUpdateHandlerTests.EventRecorder.Create();
        var request = Request();
        async Task Extend(IHttpContextAccessor accessor)
        {
            await using var attempt = db.CreateContext();
            await RefTestUpdateMutations.ExtendRefTestTimeAsync(new(test.Id, 5), attempt, events, Queue(attempt),
                ct, httpContextAccessor: accessor);
        }
        await using var racing = db.CreateContext(new BeforeSave(() => Extend(request)));
        var recovered = await RefTestUpdateMutations.ExtendRefTestTimeAsync(new(test.Id, 5), racing,
            events, Queue(racing), ct, httpContextAccessor: request);
        Assert.Equal(35, recovered.MaxTimeInMinutes);
        await Extend(request);
        await Assert.ThrowsAsync<GraphQLException>(() => Extend(Request(hoursAgo: 25)));
        await context.Entry(test).ReloadAsync(ct);
        Assert.Equal(35, test.MaxTimeInMinutes);
        await Extend(Request());
        await context.Entry(test).ReloadAsync(ct);
        Assert.Equal(40, test.MaxTimeInMinutes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InterruptedBatchResumesAtTheFirstUncommittedTarget(bool invitation)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var seed = db.CreateContext();
        var title = RefTestTitle.Create("Batch");
        seed.RefTestTitles.Add(title);
        var ids = new List<Guid>();
        for (var i = 0; i < 2; i++)
        {
            var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q1"], false, false);
            if (!invitation)
            {
                test.AcceptPrivacyNotice("v1");
                test.Start("v1");
                test.Complete(1, 1, 1, 100, ["a1"], [], []);
            }
            seed.RefTests.Add(test);
            ids.Add(test.Id);
        }
        var request = Request();
        var (store, _) = invitation
            ? await OperationReplay.OpenAsync(request, seed, nameof(RefTestEmailMutations.SendInvitationsAsync), new SendInvitationsInput(ids), ct)
            : await OperationReplay.OpenAsync(request, seed, nameof(RefTestEmailMutations.SendResultsAsync), new SendResultsInput(ids), ct);
        store!.Stage("batch");
        store.ForTarget(ids[0]).Stage("queued");
        await seed.SaveChangesAsync(ct);
        var key = request.HttpContext!.Request.Headers["Idempotency-Key"].ToString();
        var status = invitation
            ? await OperationStatusQueries.GetInvitationsOperationStatusAsync(key, seed, request, TimeProvider.System, ct)
            : await OperationStatusQueries.GetResultsOperationStatusAsync(key, seed, request, TimeProvider.System, ct);
        Assert.Equal(OperationReceiptStatus.BatchReview, status);

        for (var i = 0; i < 2; i++)
        {
            await using var context = db.CreateContext();
            var sent = invitation
                ? (await RefTestEmailMutations.SendInvitationsAsync(new(ids), context, Queue(context), NullLoggerFactory.Instance, request, ct)).SuccessfullySent
                : (await RefTestEmailMutations.SendResultsAsync(new(ids), context, Queue(context), NullLoggerFactory.Instance, request, ct)).SuccessfullySent;
            Assert.Equal(2, sent);
        }
        Assert.Equal(ids[1], (await seed.Jobs.SingleAsync(ct)).RefTestId);
    }

    [Fact]
    public async Task ReportJobAndReceiptShareOneCommit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var seed = db.CreateContext();
        var title = RefTestTitle.Create("Report");
        seed.RefTestTitles.Add(title);
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q1"], false, false);
        seed.RefTests.Add(test);
        await seed.SaveChangesAsync(ct);
        var request = Request();
        for (var i = 0; i < 2; i++)
        {
            await using var context = db.CreateContext();
            var result = await RefTestEmailMutations.SendReportAsync(new([test.Id]), new RefTestReportDataSource(context),
                new ReportEmailJobQueue(Queue(context)), new ReportConfiguration { RecipientEmails = ["staff@example.invalid"] },
                new ScoreConfiguration(), NullLoggerFactory.Instance, request, ct, context: context, jobEnqueueService: Queue(context));
            Assert.True(result.Success);
        }
        Assert.Equal(JobType.ReportEmail, (await seed.Jobs.SingleAsync(ct)).JobType);
    }
}
