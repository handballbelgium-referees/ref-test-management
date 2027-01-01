using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Creation;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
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
