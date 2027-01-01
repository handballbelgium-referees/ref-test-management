using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Controllers;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureReadTests
{
    [Theory]
    [InlineData(SettingId.FeatureSuggestTitles, Permissions.RefTests.ViewTitles, "refTestTitles(first:1) { nodes { id } }")]
    [InlineData(SettingId.FeatureAuditBrowser, Permissions.AuditLogs.View, "auditLogs(first:1) { nodes { id } }")]
    [InlineData(SettingId.FeatureSearchQuestions, Permissions.Questions.Search,
        "searchQuestionsByNumber(number:\"1\") { __typename }")]
    [InlineData(SettingId.FeatureLookupQuestions, Permissions.Questions.View,
        "questionsByNumber(numbers:[\"1\"]) { __typename }")]
    public async Task AliasedLookupRequiresPermissionAndLiveFeature(SettingId feature, string grant, string field)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, CountingLookups>();
        var counter = (CountingLookups)questions;
        var enabled = false;
        await using var app = await StartApiTestServerAsync(new Factory(database), services =>
        {
            services.AddSingleton(questions);
            services.AddScoped(_ => FeatureCreationTests.Access(SettingsBaseline.Default.Values with
            {
                Features = FeatureSelection.Defaults.With(feature, enabled)
            }));
        });

        using var client = app.GetTestClient();
        var document = "query { alternate: " + field + " }";
        using var forbidden = await ExecuteGraphQlAsync(client, document, ct, "unrelated:permission");
        Assert.NotEmpty(GraphQlErrors(forbidden));
        Assert.DoesNotContain(FeatureAccess.Disabled, forbidden.RootElement.GetRawText());
        using var disabled = await ExecuteGraphQlAsync(client, document, ct, grant);
        var error = Assert.Single(GraphQlErrors(disabled));
        Assert.Equal(FeatureAccess.Disabled, error.GetProperty("extensions").GetProperty("code").GetString());
        Assert.Equal(0, counter.Calls);

        enabled = true;
        using var restored = await ExecuteGraphQlAsync(client, document, ct, grant);
        Assert.Empty(GraphQlErrors(restored));
        Assert.Equal(feature is SettingId.FeatureSearchQuestions or SettingId.FeatureLookupQuestions ? 1 : 0,
            counter.Calls);
    }

    [Fact]
    public void NewControllerRoutesRequireExplicitClassificationBeforeAddingDownloads()
    {
        var controllers = typeof(AccountController).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && type.IsAssignableTo(typeof(ControllerBase)));
        var account = Assert.Single(controllers);
        Assert.Equal(typeof(AccountController), account);
        var routes = account.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .SelectMany(method => method.GetCustomAttributes<HttpMethodAttribute>())
            .Select(route => $"{Assert.Single(route.HttpMethods)} {route.Template}")
            .Order(StringComparer.Ordinal);
        Assert.Equal(["GET Capabilities", "GET IsAuthenticated", "GET Login", "GET Permissions",
            "GET Session", "GET User", "POST Logout"], routes);
    }

    private sealed class Factory(SqliteTestDatabase database) : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => database.CreateContext();
    }

    public class CountingLookups : DispatchProxy
    {
        public int Calls { get; private set; }

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            Calls++;
            return Task.FromResult(new List<Question>());
        }
    }
}
