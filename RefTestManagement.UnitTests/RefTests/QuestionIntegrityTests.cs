using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Api.Graphql.Types;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Bank = Handball.Belgium.RefTestManagement.UnitTests.CompleteRefTestHandlerTests.FakeScoring;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class QuestionIntegrityTests
{
    private static async Task<RefTest> Seed(RefTestManagementContext context, CancellationToken ct)
    {
        var title = RefTestTitle.Create("Fixture");
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true);
        test.AcceptPrivacyNotice("v1");
        context.Add(title);
        context.Add(test);
        await context.SaveChangesAsync(ct);
        return test;
    }

    private static Task<ParticipantRefTestDto> Start(RefTestManagementContext context, RefTest test,
        Bank bank, CancellationToken ct, TimeProvider? clock = null) => RefTestLifecycleMutations.StartRefTestAsync(
            test.GetIssuedToken(), context, new RefTestExpirationConfiguration(),
            new PrivacyConfiguration { NoticeVersion = "v1" },
            new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), TimeProvider.System),
            DispatchProxy.Create<IRefTestSubscriptionService, InvitationEmailJobHandlerTests.NoOpSubscriptionProxy>(),
            bank, ct, clock);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task InitialBankLatencyIsExcludedFromParticipantTime()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var test = await Seed(context, ct);
        var clock = new Clock();
        var bank = new Bank
        {
            DuringRead = () =>
            {
                clock.Now = clock.Now.AddSeconds(12);
                return Task.CompletedTask;
            }
        };
        var result = await Start(context, test, bank, ct, clock);
        Assert.Equal(clock.Now.UtcDateTime, result.StartedAt);
        Assert.Equal(clock.Now.UtcDateTime.AddMinutes(30), result.DeadlineUtc);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("empty")]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("substitution")]
    [InlineData("incomplete")]
    [InlineData("timeout")]
    public async Task FailedReadDoesNotConsumeTime(string failure)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var test = await Seed(context, ct);
        var bank = new Bank();
        switch (failure)
        {
            case "short": bank.Questions.RemoveAt(1); break;
            case "empty": bank.Questions.Clear(); break;
            case "extra": bank.Questions.Add(Bank.Item(3)); break;
            case "duplicate": bank.Questions[1] = Bank.Item(1); break;
            case "substitution": bank.Questions[1] = Bank.Item(3); break;
            case "incomplete": bank.Questions[1].Answers.Clear(); break;
            case "timeout": bank.DuringRead = () => throw new TimeoutException(); break;
        }
        await Assert.ThrowsAsync<RulesQuestionsUnavailableException>(() => Start(context, test, bank, ct));
        await using var verify = db.CreateContext();
        var row = await verify.RefTests.SingleAsync(ct);
        Assert.Equal(RefTestStatus.Pending, row.Status);
        Assert.Null(row.StartedAt);
        Assert.Empty(await verify.Jobs.ToListAsync(ct));
    }

    [Fact]
    public async Task StartUsesOneOrderedReadAndResumeRejectsDriftWithoutLosingAnswers()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var test = await Seed(context, ct);
        var bank = new Bank();
        bank.Questions.Reverse();
        var started = await Start(context, test, bank, ct);
        var rendered = await ParticipantRefTestType.GetQuestions(started, bank, ct);
        Assert.Equal(["q1", "q2"], rendered.Select(item => item.Id));
        Assert.All(rendered.SelectMany(item => item.Answers), answer => Assert.Null(answer.IsCorrect));
        Assert.Equal(1, bank.Reads);
        test.SaveProgress(1, ["a1"], "en");
        await context.SaveChangesAsync(ct);
        bank.Questions.RemoveAt(0);
        await Assert.ThrowsAsync<RulesQuestionsUnavailableException>(() => Start(context, test, bank, ct));
        await Assert.ThrowsAsync<RefTestValidationException>(() =>
            ParticipantRefTestType.GetQuestions(test.ToParticipantDto(), bank, ct));
        await using var verify = db.CreateContext();
        var row = await verify.RefTests.SingleAsync(ct);
        Assert.Equal(["a1"], row.SelectedAnswerIds);
        Assert.Equal(1, row.CurrentQuestionIndex);
        Assert.Equal(started.StartedAt, row.StartedAt);
    }

    [Fact]
    public async Task ConcurrentResetInvalidatesAnInFlightResume()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var test = await Seed(context, ct);
        await Start(context, test, new Bank(), ct);
        var bank = new Bank
        {
            DuringRead = async () =>
            {
                await using var editor = db.CreateContext();
                (await editor.RefTests.SingleAsync(ct)).SoftReset();
                await editor.SaveChangesAsync(ct);
            }
        };
        await Assert.ThrowsAsync<InvalidRefTestStatusException>(() => Start(context, test, bank, ct));
        Assert.Equal(RefTestStatus.Pending, test.Status);
        Assert.Null(test.StartedAt);
    }
}
