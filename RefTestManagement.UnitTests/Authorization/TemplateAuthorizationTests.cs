using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplateAuthorizationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly string[] Viewer = [Permissions.RefTests.Create, Permissions.Templates.View];
    private static readonly string[] Editor = [.. Viewer, Permissions.Templates.Edit];
    private const string List = """
        query { first: refTestTemplates(inSession: false) { items { id name version } hasMore } }
        """;
    private const string Preview = """
        query Preview($id: UUID!, $version: String!) {
          selected: previewRefTestTemplate(id: $id, expectedVersion: $version, inSession: false) {
            id version name selection numbers: specificQuestionNumbers
            scoringOverride { passingPercentage } publicationOverride { score review }
            problems { field code position } defaults { marker validitySeconds publication { scoreModes reviewModes } }
          }
        }
        """;
    private const string Create = """
        mutation Create($input: CreateRefTestTemplateInput!) {
          createRefTestTemplate(input: $input) { id version errorCode problems { code field position } }
        }
        """;

    [Fact]
    public async Task DisabledOrDeniedOperationsHaveNoLookupAndNoSideEffects()
    {
        await using var host = await TemplateApiHost.StartAsync(Ct);
        using var off = await host.CallAsync(List, null, Permissions.Superadmin);
        Assert.Equal("FEATURE_DISABLED", Error(off));
        host.Enable();
        foreach (var grants in new string[][] {
                     [], [Permissions.Settings.Edit], [Permissions.RefTests.All], [Permissions.Templates.View],
                     [Permissions.Templates.Edit, Permissions.RefTests.Create], [Permissions.Questions.View] })
        {
            using var denied = await host.CallAsync(List, null, grants);
            Assert.NotEmpty(GraphQlErrors(denied));
            Assert.DoesNotContain("items", denied.RootElement.GetRawText());
        }
        using var wrong = await host.CallAsync(List.Replace("false", "true"), null, Viewer);
        Assert.Equal("TEMPLATE_FORBIDDEN", Error(wrong));
        using var viewOnly = await host.CallAsync(Create, new { input = Input(host.Marker, "Blocked") }, Viewer);
        Assert.NotEmpty(GraphQlErrors(viewOnly));
        using var stale = await host.CallAsync(Create, new { input = Input("obsolete", "Stale") }, Editor);
        Assert.Equal("CREATION_DEFAULTS_STALE", Write(stale).GetProperty("errorCode").GetString());
        host.Revoked.Add(Permissions.Templates.Edit);
        using var lost = await host.CallAsync(Create, new { input = Input(host.Marker, "Blocked") }, Editor);
        Assert.NotEmpty(GraphQlErrors(lost));
        Assert.False(await host.Database.Db.RefTestTemplates.AnyAsync(Ct));
        Assert.False(await host.Database.Db.AuditEvents.AnyAsync(Ct));
        Assert.Equal(0, host.Lookups);
    }

    [Fact]
    public async Task PrivateListsSupportNamespaceGrantsAndRequireTheLiveDestination()
    {
        await using var host = await TemplateApiHost.StartAsync(Ct);
        host.Enable();
        using var created = await host.CallAsync(Create, new { input = Input(host.Marker, "Winter") },
            Permissions.RefTests.Create, Permissions.Templates.All);
        Assert.Equal("1", Write(created).GetProperty("version").GetString());
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new { query = List })
        };
        request.Headers.Add("X-Permissions", Viewer);
        using var response = await host.Client.SendAsync(request, Ct);
        Assert.True(response.Headers.CacheControl?.Private);
        Assert.True(response.Headers.CacheControl?.NoStore);
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(GraphQlErrors(result));
        Assert.Equal("Winter", Assert.Single(result.RootElement.GetProperty("data")
            .GetProperty("first").GetProperty("items").EnumerateArray()).GetProperty("name").GetString());
        using var session = await host.CallAsync(List.Replace("false", "true"), null, Permissions.Superadmin);
        Assert.Empty(GraphQlErrors(session));
        host.Revoked.Add(Permissions.RefTests.CreateExamSession);
        using var revoked = await host.CallAsync(List.Replace("false", "true"), null, Permissions.Superadmin);
        Assert.Equal("TEMPLATE_FORBIDDEN", Error(revoked));
        Assert.DoesNotContain("Winter", revoked.RootElement.GetRawText());
        Assert.Equal(0, host.Lookups);
    }

    [Fact]
    public async Task ProtectedNumbersAreRedactedForAliasesAndRevocationDuringLookupBlocksTheResponse()
    {
        await using var host = await TemplateApiHost.StartAsync(Ct);
        host.Enable();
        var input = Input(host.Marker, "Finals", true);
        using var refused = await host.CallAsync(Create, new { input }, Editor);
        Assert.Equal("TEMPLATE_FORBIDDEN", Write(refused).GetProperty("errorCode").GetString());
        Assert.Equal(0, host.Lookups);
        using var created = await host.CallAsync(Create, new { input }, Permissions.Superadmin);
        var id = Write(created).GetProperty("id").GetGuid();
        var variables = new { id, version = "1" };
        using var denied = await host.CallAsync(Preview, variables, Viewer);
        Assert.Empty(GraphQlErrors(denied));
        var sanitized = denied.RootElement.GetProperty("data").GetProperty("selected");
        var defaults = sanitized.GetProperty("defaults");
        Assert.Equal(host.Marker, defaults.GetProperty("marker").GetString());
        Assert.DoesNotContain("SESSION_CLOSE", defaults.GetProperty("publication").GetRawText());
        Assert.Equal(JsonValueKind.Null, sanitized.GetProperty("numbers").ValueKind);
        Assert.DoesNotContain("01-a", sanitized.GetRawText());
        Assert.Equal(1, host.Lookups);
        using var allowed = await host.CallAsync(Preview, variables, [.. Viewer, Permissions.Questions.View]);
        Assert.Empty(GraphQlErrors(allowed));
        Assert.Contains("01-a", allowed.RootElement.GetRawText());
        Assert.Equal(2, host.Lookups);
        host.DuringLookup = () => host.Revoked.Add(Permissions.Templates.View);
        using var revoked = await host.CallAsync(Preview, variables, Permissions.Superadmin);
        Assert.Equal("TEMPLATE_FORBIDDEN", Error(revoked));
        Assert.DoesNotContain("01-a", revoked.RootElement.GetRawText());
        Assert.DoesNotContain("Finals", revoked.RootElement.GetRawText());
        Assert.Equal(3, host.Lookups);
        Assert.Equal(1, await host.Database.Db.AuditEvents.CountAsync(Ct));
    }

    [Fact]
    public async Task UpdatesRequireTheOldRightsAndRetirementDoesNotRequireQuestionLookup()
    {
        await using var host = await TemplateApiHost.StartAsync(Ct);
        host.Enable();
        using var created = await host.CallAsync(Create, new { input = Input(host.Marker, "First", true) },
            Permissions.Superadmin);
        var id = Write(created).GetProperty("id").GetGuid();
        const string update = """
            mutation Update($input: UpdateRefTestTemplateInput!) {
              updateRefTestTemplate(input: $input) { id version errorCode }
            }
            """;
        const string retire = """
            mutation Retire($input: RetireRefTestTemplateInput!) {
              retireRefTestTemplate(input: $input) { id version errorCode }
            }
            """;
        var change = new
        {
            input = new
            {
                id, expectedVersion = "1", name = "Second", expectedCreationMarker = host.Marker, inSession = false,
                configuration = new { selection = "SHARED_RANDOM", numberOfQuestions = 10, maxTimeInMinutes = 25,
                    invitationMode = "SCHEDULED", sendAutomatedResults = false }
            }
        };
        using var denied = await host.CallAsync(update, change, Editor);
        Assert.Contains("TEMPLATE_FORBIDDEN", denied.RootElement.GetRawText());
        using var edited = await host.CallAsync(update, change, Permissions.Superadmin);
        Assert.Empty(GraphQlErrors(edited));
        Assert.Equal("2", edited.RootElement.GetProperty("data").GetProperty("updateRefTestTemplate")
            .GetProperty("version").GetString());
        using var stale = await host.CallAsync(update, change, Permissions.Superadmin);
        Assert.Contains("TEMPLATE_CONFLICT", stale.RootElement.GetRawText());
        var retirement = new { input = new { id, expectedVersion = "2", inSession = false } };
        using var viewOnly = await host.CallAsync(retire, retirement, Viewer);
        Assert.NotEmpty(GraphQlErrors(viewOnly));
        using var retired = await host.CallAsync(retire, retirement, Editor);
        Assert.Empty(GraphQlErrors(retired));
        Assert.Equal("3", retired.RootElement.GetProperty("data").GetProperty("retireRefTestTemplate")
            .GetProperty("version").GetString());
        using var hidden = await host.CallAsync(Preview, new { id, version = "2" }, Editor);
        Assert.Equal("TEMPLATE_NOT_FOUND", Error(hidden));
        Assert.Equal(3, await host.Database.Db.AuditEvents.CountAsync(Ct));
        Assert.False(await host.Database.Db.Jobs.AnyAsync(Ct));
    }

    private static object Input(string marker, string name, bool fixedDraw = false) => new
    {
        name, inSession = false, expectedCreationMarker = marker,
        configuration = new
        {
            selection = fixedDraw ? "FIXED" : "SHARED_RANDOM", numberOfQuestions = 2,
            specificQuestionNumbers = fixedDraw ? new[] { "01-a", "02-b" } : null,
            maxTimeInMinutes = 30, invitationMode = "DISABLED", sendAutomatedResults = false
        }
    };

    private static string? Error(JsonDocument document) =>
        Assert.Single(GraphQlErrors(document)).GetProperty("extensions").GetProperty("code").GetString();

    private static JsonElement Write(JsonDocument document)
    {
        Assert.Empty(GraphQlErrors(document));
        return document.RootElement.GetProperty("data").GetProperty("createRefTestTemplate");
    }
}

/// <summary>Real schema, mapped persistence and audit with synthetic staff, settings and a local question double.</summary>
internal sealed class TemplateApiHost : ILivePermissionVerifier, IAsyncDisposable
{
    private WebApplication _app = null!;
    private TemplateDatabase? _database;
    internal TemplateDatabase Database => _database ?? throw new InvalidOperationException("The exam host owns this database.");
    internal HttpClient Client { get; private set; } = null!;
    internal SettingsValues Values { get; set; } = SettingsBaseline.Default.Values;
    internal string Marker => ExamCreationDefaults.From(Values, false).Marker;
    internal HashSet<string> Revoked { get; } = [];
    internal Action? DuringLookup { get; set; }
    internal Func<List<string>, List<Question>>? ResolveNumbers { get; set; }
    internal int Lookups { get; private set; }
    internal int PermissionChecks { get; private set; }

    internal static async Task<TemplateApiHost> StartAsync(CancellationToken ct, ExamSessionMutationHost? exams = null)
    {
        var host = new TemplateApiHost();
        IDbContextFactory<RefTestManagementContext> factory;
        if (exams is null)
        {
            host._database = await TemplateDatabase.OpenAsync(ct);
            factory = host.Database.Factory(new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()));
        }
        else
        {
            // Separate API replicas, one disposable database. Only the exam host owns its lifetime.
            factory = exams.Fixture;
            host.Values = exams.Values;
        }
        host._app = await StartApiTestServerAsync(factory, host.Configure);
        host.Client = host._app.GetTestClient();
        host.Client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return host;
    }

    internal void Enable() => Values = Values with { Features = Values.Features.With(SettingId.FeatureTemplates, true) };

    internal Task<JsonDocument> CallAsync(string query, object? variables, params string[] permissions) =>
        ExecuteGraphQlWithVariablesAsync(Client, query, variables, TestContext.Current.CancellationToken, permissions);

    public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission, CancellationToken cancellationToken)
    {
        PermissionChecks++;
        return Task.FromResult(!Revoked.Contains(requiredPermission));
    }

    private void Configure(IServiceCollection services)
    {
        services.AddSingleton<ILivePermissionVerifier>(this);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped(_ => FeatureCreationTests.Access(Values));
        services.AddScoped<IRefTestTemplateStore, EfRefTestTemplateStore>();
        services.AddScoped<TemplateService>();
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)questions).Call = (method, args) =>
        {
            if (method != nameof(IIhfRulesQuestionsService.GetQuestionsByNumberAsync))
                throw new InvalidOperationException();
            Lookups++;
            DuringLookup?.Invoke();
            var numbers = (List<string>)args[0]!;
            return Task.FromResult(ResolveNumbers?.Invoke(numbers) ?? numbers.Select(n =>
                new Question("id-" + n, new Dictionary<string, string>(), []) { Number = n }).ToList());
        };
        services.AddSingleton(questions);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        if (_database is not null) await _database.DisposeAsync();
    }
}
