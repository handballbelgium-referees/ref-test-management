using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Creation;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// An oversized createRefTests request is rejected before it touches the database or the
/// question bank.
/// </summary>
public sealed class RefTestCreationLimitTests
{
    private const int Limit = RefTestCreationMutations.MaxBatchSize;

    [Fact]
    public void RosterBindingLimitsApplyToTheWholeSubmissionAndRevisionsStayExact()
    {
        const string revision = "9007199254740993";
        var input = new GroupRosterInput([.. Enumerable.Range(0, Limit).Select(i =>
            new GroupRosterBindingInput(Guid.NewGuid(), revision, Guid.NewGuid(), revision, InputIndex: i))]);
        var selection = input.ToSelection();
        Assert.Equal(Limit, selection.Bindings.Length);
        Assert.All(selection.Bindings, binding =>
        {
            Assert.Equal(9007199254740993L, binding.Group.Version);
            Assert.Equal(9007199254740993L, binding.Member.Version);
        });
        foreach (var invalid in new[] { "0", "01", "-1", " 1", "1.0", "9223372036854775808" })
        {
            var source = input.Bindings[0] with { ExpectedMemberVersion = invalid };
            Assert.Empty(new GroupRosterInput([source]).ToSelection().Bindings);
        }
        input.Bindings.Add(input.Bindings[0]);
        Assert.Empty(input.ToSelection().Bindings);
    }

    [Fact]
    public void ExcessNestedRosterDecisionsFailClosedBeforeCopyingTheirContents()
    {
        var binding = new GroupRosterBindingInput(Guid.NewGuid(), "1", Guid.NewGuid(), "1", InputIndex: 0);
        var row = new ReviewedRosterRowInput("Test", "Fixture", "test@example.invalid", InputIndex: 0);
        RosterResolutionInput Decision(int count) => new(RosterValidation.SharedMailbox, [.. Enumerable.Repeat(row, count)]);
        foreach (var decisions in new List<RosterResolutionInput>[]
                 {
                     [Decision(Limit + 1)],
                     [.. Enumerable.Repeat(Decision(2), Limit + 1)],
                     [Decision(Limit), Decision(Limit), Decision(2)]
                 })
        {
            var selection = new GroupRosterInput([binding], decisions).ToSelection();
            Assert.Empty(Assert.Single(selection.Resolutions).Rows);
            Assert.Contains(selection.Review([ExamSessionFixture.Participant]),
                problem => problem.Code == RosterValidation.InvalidResolution);
        }
    }

    [Theory]
    [InlineData(Limit + 1, 10)]
    [InlineData(1, Limit + 1)]
    public async Task OversizedRequestsAreRejectedBeforeAnyWork(int users, int questions)
    {
        var input = new CreateRefTestsInput(
            new Title(null, "Season"),
            [.. Enumerable.Range(0, users).Select(i => new User("Ada", "Lovelace", $"ada{i}@example.org"))],
            NumberOfQuestions: questions,
            RandomQuestionsForEachUser: true,
            MaxTimeInMinutes: 30);

        // Every dependency throws if used: the limit must be checked first.
        var ex = await Assert.ThrowsAsync<GraphQLException>(() => RefTestCreationMutations.CreateRefTestsAsync(
            input,
            context: null!,
            Unused<IIhfRulesQuestionsService>(),
            Unused<IJobEnqueueService>(),
            Unused<IRefTestSubscriptionService>(),
            new HttpContextAccessor(),
            NullLoggerFactory.Instance,
            TestContext.Current.CancellationToken));

        Assert.Equal("REFTEST_BATCH_TOO_LARGE", Assert.Single(ex.Errors).Code);
    }

    [Fact]
    public async Task ADeclaredCountCannotHideAnOversizedAmbiguousOrContradictoryFixedList()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        const string query = """
            mutation Create($input: CreateRefTestsInput!) {
              createRefTests(input: $input) { createRefTestsResult { successfullyCreated } }
            }
            """;
        var input = new
        {
            title = new { name = "Fixed" },
            users = new[] { new { firstName = "Test", lastName = "Fixture", email = "test@example.invalid" } },
            numberOfQuestions = 2, maxTimeInMinutes = 30, randomQuestionsForEachUser = false,
            specificQuestionNumbers = new[] { "1", "2" }
        };
        foreach (var invalid in new[]
                 {
                     input with { users = [] },
                     input with { users = [new { firstName = "", lastName = "", email = "" }] },
                     input with { title = new { name = " " } },
                     input with { maxTimeInMinutes = 0 },
                     input with { randomQuestionsForEachUser = true },
                     input with { specificQuestionNumbers = [] },
                     input with { specificQuestionNumbers = ["1", " 1 "] },
                     input with { specificQuestionNumbers = ["1,2", "3"] },
                     input with { specificQuestionNumbers = ["1", new string('2', 257)] },
                     input with { specificQuestionNumbers = Enumerable.Range(1, Limit + 1).Select(i => $"q{i}").ToArray() }
                 })
        {
            using var rejected = await ExecuteGraphQlWithVariablesAsync(host.Client, query, new { input = invalid },
                TestContext.Current.CancellationToken, Permissions.RefTests.Create);
            Assert.Equal("REFTEST_QUESTIONS_INVALID", Assert.Single(GraphQlErrors(rejected))
                .GetProperty("extensions").GetProperty("code").GetString());
        }
        Assert.Equal(0, host.Draws);
        Assert.Equal(0, host.Published);
        await host.Fixture.AssertEmptyAsync();
    }

    private static T Unused<T>() where T : class => DispatchProxy.Create<T, ThrowingProxy>();

    public class ThrowingProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            throw new InvalidOperationException($"{targetMethod?.Name} must not be called for an oversized request.");
    }
}
