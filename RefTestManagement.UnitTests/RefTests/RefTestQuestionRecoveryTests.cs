using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.TestHost;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestQuestionRecoveryTests
{
    [Fact]
    public async Task DetailQuestionFailureIsRecoverableOnlyForAnAuthorizedRead()
    {
        var service = DispatchProxy.Create<IIhfRulesQuestionsService, UnavailableQuestions>();
        await using var app = await BuildQuestionAuthorizationTestServer(service);
        using var client = app.GetTestClient();
        const string query = "query { refTest { questions { id } } }";
        var ct = TestContext.Current.CancellationToken;
        using var denied = await ExecuteGraphQlAsync(client, query, ct, Permissions.RefTests.ViewDetail);
        Assert.NotEmpty(GraphQlErrors(denied));
        Assert.DoesNotContain("QUESTIONS_UNAVAILABLE", denied.RootElement.GetRawText());

        using var response = await ExecuteGraphQlAsync(client, query, ct,
            Permissions.RefTests.ViewDetail, Permissions.RefTests.ViewDetailQuestions);
        var error = Assert.Single(GraphQlErrors(response));
        Assert.Equal("QUESTIONS_UNAVAILABLE", error.GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal("questions", error.GetProperty("path")[1].GetString());
        Assert.DoesNotContain("fixture", error.GetProperty("message").GetString());

        using var core = await ExecuteGraphQlAsync(client, "query { refTest { editRevision } }", ct,
            Permissions.RefTests.ViewDetail);
        Assert.Empty(GraphQlErrors(core));
    }

    public class UnavailableQuestions : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod?.Name == nameof(IIhfRulesQuestionsService.GetQuestionsByIdAsync)
                ? Task.FromException<List<Question>>(new RulesQuestionsUnavailableException("fixture", new IOException()))
                : throw new NotSupportedException();
    }
}
