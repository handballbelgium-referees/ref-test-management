using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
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
            entries {
              key id source effective { number flag mode languages }
              feature { subgroup configured available requires anyOf blockedBy timing existing queue queueId }
            }
            queues { observedAtUtc categories { id pending held processing } }
          }
        }
        """;
    private const string Preview = """
        mutation Preview($input: PreviewApplicationSettingsInput!) {
          review: previewApplicationSettings(input: $input) {
            confirmation expiresAtUtc changes { id } errorCode errorId
            featureChanges {
              id direct before { configured available } after { configured available blockedBy queue }
            }
            queues { observedAtUtc categories { id pending held processing } }
          }
        }
        """;
    private const string Apply = """
        mutation Apply($input: ApplyApplicationSettingsInput!) {
          save: applyApplicationSettings(input: $input) { revision errorCode errorId }
        }
        """;

    [Fact]
    public async Task EditorReviewsDependenciesAndQueueEstimatesWithoutPinningTheQueue()
    {
        await using var host = await SettingsApiFixture.StartAsync();
        await using var db = host.Database.CreateContext();
        var now = host.GetUtcNow().UtcDateTime;
        var pending = Job.Create(JobType.ReportEmail, "synthetic-payload");
        var held = Job.Create(JobType.ReportEmail, "synthetic-payload");
        held.Hold(now.AddMinutes(2));
        var processing = Job.Create(JobType.ReportEmail, "synthetic-payload");
        processing.MarkAsProcessing(TimeSpan.FromMinutes(1), now);
        var terminal = Job.Create(JobType.ReportEmail, "synthetic-payload");
        terminal.MarkAsCompleted(now);
        db.Jobs.AddRange(pending, held, processing, terminal, Job.Create(JobType.RefTestExpiration, "synthetic-payload"));
        await db.SaveChangesAsync(Ct);

        using var read = await ExecuteGraphQlAsync(host.Client, Query, Ct, View);
        var catalog = Field(read, "applicationSettings");
        var report = catalog.GetProperty("entries").EnumerateArray()
            .Single(entry => entry.GetProperty("key").GetString() == "Features:RequestReports").GetProperty("feature");
        Assert.True(report.GetProperty("available").GetBoolean());
        Assert.Equal("FEATURE_DISPATCH_REPORTS", Assert.Single(report.GetProperty("requires").EnumerateArray()).GetString());
        Assert.Equal(2, report.GetProperty("anyOf").GetArrayLength());
        var queues = catalog.GetProperty("queues");
        Assert.InRange(queues.GetProperty("observedAtUtc").GetDateTime(), now.AddSeconds(-1), now.AddSeconds(1));
        Assert.Equal(5, queues.GetProperty("categories").GetArrayLength());
        var count = queues.GetProperty("categories").EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "FEATURE_DISPATCH_REPORTS");
        Assert.Equal(1, count.GetProperty("pending").GetInt32());
        Assert.Equal(1, count.GetProperty("held").GetInt32());
        Assert.Equal(1, count.GetProperty("processing").GetInt32());
        Assert.DoesNotContain("synthetic-payload", catalog.GetRawText());

        object[] changes =
        [
            new { id = "FEATURE_DISPATCH_REPORTS", operation = "SET", flag = false },
            new { id = "BATCH_SIZE", operation = "SET", number = 32 }
        ];
        using var result = await ExecuteGraphQlWithVariablesAsync(host.Client, Preview,
            new { input = new { revision = "0", changes } }, Ct, View, Edit);
        var review = Field(result, "review");
        var consequences = review.GetProperty("featureChanges").EnumerateArray().ToArray();
        var direct = consequences.Single(change => change.GetProperty("direct").GetBoolean());
        Assert.Equal("REQUIRE_NEW_REPORT", direct.GetProperty("after").GetProperty("queue").GetString());
        var indirect = consequences.Single(change => !change.GetProperty("direct").GetBoolean());
        Assert.Equal("FEATURE_REQUEST_REPORTS", indirect.GetProperty("id").GetString());
        Assert.True(indirect.GetProperty("before").GetProperty("available").GetBoolean());
        Assert.True(indirect.GetProperty("after").GetProperty("configured").GetBoolean());
        Assert.False(indirect.GetProperty("after").GetProperty("available").GetBoolean());
        Assert.Equal("FEATURE_DISPATCH_REPORTS",
            Assert.Single(indirect.GetProperty("after").GetProperty("blockedBy").EnumerateArray()).GetString());
        Assert.Equal(queues.GetRawText(), review.GetProperty("queues").GetRawText());
        pending.MarkAsCompleted(now);
        await db.SaveChangesAsync(Ct);
        var confirmation = review.GetProperty("confirmation").GetString();
        using var applied = await ExecuteGraphQlWithVariablesAsync(host.Client, Apply,
            new { input = new { revision = "0", changes, confirmation } }, Ct, View, Edit);
        Assert.Equal("1", Field(applied, "save").GetProperty("revision").GetString());
        var row = await db.ApplicationSettings.SingleAsync(Ct);
        Assert.Equal(1, row.LastReportPauseRevision);
        Assert.DoesNotContain("FeatureRequestReports", row.Payload);
        Assert.Single(await db.AuditEvents.ToListAsync(Ct));
    }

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
        Assert.DoesNotContain("\"featureChanges\":[", body);
        Assert.DoesNotContain("\"categories\":[", body);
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
