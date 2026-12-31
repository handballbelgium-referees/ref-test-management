using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.Security.Permissions.Settings;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsAuthorizationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private const string Query = """
        query Settings {
          applicationSettings {
            revision requiredLanguage hosts { canEdit }
            entries { key id source effective { number flag mode languages } }
          }
        }
        """;
    private const string Preview = """
        mutation Preview($input: PreviewApplicationSettingsInput!) {
          review: previewApplicationSettings(input: $input) {
            confirmation expiresAtUtc changes { id } errorCode errorId
          }
        }
        """;
    private const string Apply = """
        mutation Apply($input: ApplyApplicationSettingsInput!) {
          save: applyApplicationSettings(input: $input) { revision errorCode errorId }
        }
        """;

    [Fact]
    public async Task CachedReadAndEditGrantsAreIndependentAcrossQueriesAndAliasedMutations()
    {
        await using var host = await SettingsApiFixture.StartAsync();
        using var allowed = await ExecuteGraphQlAsync(host.Client, Query, Ct, View);
        var catalog = Field(allowed, "applicationSettings");
        Assert.Equal("0", catalog.GetProperty("revision").GetString());
        Assert.Equal(SettingCatalog.All.Length, catalog.GetProperty("entries").GetArrayLength());

        var confirmation = await ReviewAsync(host, View, Edit);
        string[][] insufficient = [[], [Edit], [View], [Permissions.RefTests.All], [Permissions.AuditLogs.All]];
        foreach (var grants in insufficient)
        {
            if (!grants.Contains(View))
            {
                using var read = await ExecuteGraphQlAsync(host.Client, Query, Ct, grants);
                AssertDenied(read);
            }
            using var preview = await PreviewAsync(host, grants);
            AssertDenied(preview);
            using var save = await SaveAsync(host, confirmation, grants);
            AssertDenied(save);
        }
        await AssertNoWritesAsync(host);
    }

    [Fact]
    public async Task ParticipantSessionAndPublicFieldsGrantNoSettingsAccess()
    {
        var keys = new EphemeralDataProtectionProvider();
        await using var host = await SettingsApiFixture.StartAsync(configure: services =>
        {
            services.AddSingleton<IDataProtectionProvider>(keys);
            services.AddSingleton<IRefTestSessionTokenService, RefTestSessionTokenService>();
        });
        var tokens = new RefTestSessionTokenService(keys, host);
        var attempt = ExamSessionDomainTests.CreateAttempt(Guid.NewGuid());
        var token = tokens.Create(attempt);
        Assert.True(tokens.TryUnprotect(token, out var claims));
        Assert.True(tokens.IsValidFor(claims!, attempt));
        host.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await ExecuteGraphQlAsync(host.Client, """
            query Mixed {
              enabledLanguages resultsEmailDelayMinutes scoreConfiguration { passingPercentage }
              internalValues: applicationSettings { entries { key } }
            }
            """, Ct);
        AssertDenied(response);
        using var preview = await PreviewAsync(host);
        AssertDenied(preview);
        using var save = await SaveAsync(host, "unused");
        AssertDenied(save);
        await AssertNoWritesAsync(host);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(All)]
    [InlineData(Permissions.Superadmin)]
    public async Task EditorsCanReviewAndApplyExactlyOnceWithExactOrWildcardGrants(string? wildcard)
    {
        await using var host = await SettingsApiFixture.StartAsync();
        string[] grants = wildcard == null ? [View, Edit] : [wildcard];
        host.Grants.Clear();
        host.Grants.UnionWith(grants);
        using var read = await ExecuteGraphQlAsync(host.Client, Query, Ct, grants);
        var current = Field(read, "applicationSettings");
        Assert.True(current.GetProperty("hosts").GetProperty("canEdit").GetBoolean());
        var confirmation = await ReviewAsync(host, grants);
        await AssertNoWritesAsync(host);
        using var applied = await SaveAsync(host, confirmation, grants);
        var saved = Field(applied, "save");
        Assert.Equal(JsonValueKind.Null, saved.GetProperty("errorCode").ValueKind);
        Assert.Equal("1", saved.GetProperty("revision").GetString());
        using var replayed = await SaveAsync(host, confirmation, grants);
        Assert.Equal("STALE", Field(replayed, "save").GetProperty("errorCode").GetString());
        await using var db = host.Database.CreateContext();
        Assert.Equal(1, (await db.ApplicationSettings.SingleAsync(Ct)).Revision);
        var audit = await db.AuditEvents.SingleAsync(Ct);
        Assert.Equal("ApplicationSettingsChanged", audit.Type);
        Assert.Equal("synthetic-editor", audit.ActorName);
    }

    [Theory]
    [InlineData(View)]
    [InlineData(Edit)]
    [InlineData(null)]
    public async Task RevocationOrProviderOutageAfterReviewBlocksEvenACachedSuperadmin(string? revoked)
    {
        await using var host = await SettingsApiFixture.StartAsync();
        var confirmation = await ReviewAsync(host, Permissions.Superadmin);
        if (revoked == null)
            host.Offline = true;
        else
            host.Grants.Remove(revoked);
        using var read = await ExecuteGraphQlAsync(host.Client, Query, Ct, Permissions.Superadmin);
        if (revoked == Edit)
            Assert.Empty(GraphQlErrors(read));
        else
            AssertDenied(read);
        using var denied = await PreviewAsync(host, Permissions.Superadmin);
        AssertDenied(denied);
        using var apply = await SaveAsync(host, confirmation, Permissions.Superadmin);
        AssertDenied(apply);
        await AssertNoWritesAsync(host);
    }

    [Fact]
    public async Task ASecondAuthorizedEditorCannotApplyTheFirstEditorsPreview()
    {
        await using var host = await SettingsApiFixture.StartAsync();
        var confirmation = await ReviewAsync(host, View, Edit);
        host.Client.DefaultRequestHeaders.Remove("X-Test-Subject");
        host.Client.DefaultRequestHeaders.Add("X-Test-Subject", "second-editor");
        using var response = await SaveAsync(host, confirmation, View, Edit);
        Assert.Equal("INVALID_PREVIEW", Field(response, "save").GetProperty("errorCode").GetString());
        await AssertNoWritesAsync(host);
    }

    [Fact]
    public async Task RevocationInsideTheCommitPreventsTheReviewedWrite()
    {
        await using var host = await SettingsApiFixture.StartAsync();
        var confirmation = await ReviewAsync(host, View, Edit);
        var lookups = 0;
        host.BeforeGrantRead = () =>
        {
            // Let both schema checks and both initial handler checks pass before withdrawing the grant.
            if (++lookups == 5)
                host.Grants.Remove(Edit);
        };
        using var response = await SaveAsync(host, confirmation, View, Edit);
        Assert.Equal("FORBIDDEN", Field(response, "save").GetProperty("errorCode").GetString());
        await AssertNoWritesAsync(host);
    }

    [Fact]
    public async Task CatalogPreviewAndConfirmationResponsesCannotBeCached()
    {
        await using var host = await SettingsApiFixture.StartAsync();
        var confirmation = await ReviewAsync(host, View, Edit);
        foreach (var query in new[] { Query, Preview, Apply })
        {
            object? variables = query == Query ? null : Variables(query == Apply ? confirmation : null);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
            {
                Content = JsonContent.Create(new { query, variables })
            };
            request.Headers.Add("X-Permissions", All);
            using var response = await host.Client.SendAsync(request, Ct);
            response.EnsureSuccessStatusCode();
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.True(response.Headers.CacheControl?.Private);
        }
    }

    private static object Variables(string? confirmation = null)
    {
        var changes = new[] { new { id = "BATCH_SIZE", operation = "SET", number = 17 } };
        return confirmation == null
            ? new { input = new { revision = "0", changes } }
            : new { input = new { revision = "0", changes, confirmation } };
    }

    private static Task<JsonDocument> PreviewAsync(SettingsApiFixture host, params string[] grants) =>
        ExecuteGraphQlWithVariablesAsync(host.Client, Preview, Variables(), Ct, grants);

    private static Task<JsonDocument> SaveAsync(SettingsApiFixture host, string confirmation, params string[] grants) =>
        ExecuteGraphQlWithVariablesAsync(host.Client, Apply, Variables(confirmation), Ct, grants);

    private static async Task<string> ReviewAsync(SettingsApiFixture host, params string[] grants)
    {
        using var result = await PreviewAsync(host, grants);
        var review = Field(result, "review");
        Assert.Equal(JsonValueKind.Null, review.GetProperty("errorCode").ValueKind);
        Assert.Equal("BATCH_SIZE", Assert.Single(review.GetProperty("changes").EnumerateArray()).GetProperty("id").GetString());
        var confirmation = review.GetProperty("confirmation").GetString();
        Assert.False(string.IsNullOrWhiteSpace(confirmation));
        return confirmation;
    }

    private static JsonElement Field(JsonDocument response, string name)
    {
        Assert.Empty(GraphQlErrors(response).Select(e => e.GetProperty("extensions").GetProperty("code").GetString()));
        return response.RootElement.GetProperty("data").GetProperty(name);
    }

    private static void AssertDenied(JsonDocument response)
    {
        Assert.Contains(GraphQlErrors(response), e => e.GetProperty("extensions").GetProperty("code").GetString()
            is "AUTH_NOT_AUTHORIZED" or "AUTH_NOT_AUTHENTICATED");
        var body = response.RootElement.GetRawText();
        Assert.DoesNotContain("\"confirmation\":\"", body);
        Assert.DoesNotContain("\"entries\":[", body);
        Assert.DoesNotContain("synthetic-offline-marker", body);
    }

    private static async Task AssertNoWritesAsync(SettingsApiFixture host)
    {
        await using var db = host.Database.CreateContext();
        Assert.False(await db.ApplicationSettings.AnyAsync(Ct));
        Assert.False(await db.AuditEvents.AnyAsync(Ct));
    }
}

/// <summary>Exercise the real authorization policies, live verifier, protected previews and audited store.</summary>
internal sealed class SettingsApiFixture : TimeProvider, IIdentityPermissionSync, IAsyncDisposable
{
    private WebApplication _app = null!;
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    internal SqliteTestDatabase Database { get; } = SqliteTestDatabase.Create();
    internal HttpClient Client { get; private set; } = null!;
    internal HashSet<string> Grants { get; } = new(StringComparer.OrdinalIgnoreCase) { View, Edit };
    internal bool Offline { get; set; }
    internal Action? BeforeGrantRead { get; set; }
    public override DateTimeOffset GetUtcNow() => _now;
    internal void Advance(TimeSpan interval) => _now += interval;

    internal static async Task<SettingsApiFixture> StartAsync(SettingsBaseline? baseline = null,
        Action<IServiceCollection>? configure = null)
    {
        var host = new SettingsApiFixture();
        var ct = TestContext.Current.CancellationToken;
        var options = new AuditLogOptions().ExcludeEntity<SettingsHostObservation>();
        var audit = new AuditSaveChangesInterceptor(new HttpContextAccessor(), options);
        var factory = new SettingsTestFactory(() => host.Database.CreateContext(audit));
        baseline ??= SettingsBaseline.Default;
        var hosts = new SettingsHostStore(factory, baseline, host);
        var startup = await new EfSettingsStore(factory, baseline).ReadAsync(ct);
        await hosts.HeartbeatAsync(hosts.ProcessId, "All", startup, ct);
        host.Advance(TimeSpan.FromSeconds(30));
        await hosts.HeartbeatAsync(hosts.ProcessId, "All", startup, ct);
        host._app = await StartApiTestServerAsync(factory, services =>
        {
            services.AddSingleton<IIdentityPermissionSync>(host);
            services.AddSingleton<TimeProvider>(host);
            services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
            services.AddSingleton(baseline);
            services.AddSingleton(hosts);
            services.AddScoped<ISettingsStore, EfSettingsStore>();
            services.AddScoped<ISettingsReader, EffectiveSettingsReader>();
            configure?.Invoke(services);
        });
        host.Client = host._app.GetTestClient();
        host.Client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        host.Client.DefaultRequestHeaders.Add("X-Test-Subject", "synthetic-editor");
        return host;
    }

    public bool IsConfigured => true;
    public Task SyncPermissionsAsync(IReadOnlyList<string> permissions, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public Task<IReadOnlySet<string>> GetUserPermissionsAsync(string userId, CancellationToken cancellationToken = default)
    {
        BeforeGrantRead?.Invoke();
        if (Offline)
            throw new InvalidOperationException("synthetic-offline-marker");
        return Task.FromResult<IReadOnlySet<string>>(Grants);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await _app.DisposeAsync();
        Database.Dispose();
    }
}
