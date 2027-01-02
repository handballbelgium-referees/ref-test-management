using System.Data.Common;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.PrivacyNoticeTestData;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PrivacyNoticeQueryTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTime Now = new(2028, 2, 28, 12, 0, 0, DateTimeKind.Utc);
    private const string Query = """
        query GetPrivacyNotice($revision: String, $language: String) {
          privacyNotice(revision: $revision, language: $language) {
            controllerName controllerAddress contactEmail noticeVersion noticeEffectiveDate retentionYears
            revision currentRevision superseded format serverTimeUtc refreshAtUtc
            document { language consent linkLabel title updated sections { key title paragraphs linkLabel } }
          }
        }
        """;

    [Fact]
    public async Task PublicSchemaAllowsOnlyTheEditionAndLanguageAndReturnsOneDocument()
    {
        await using var provider = BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var schema = (await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames), Ct)).Schema;
        var query = Assert.Single(schema.QueryType.Fields, f => f.Name == "privacyNotice");
        Assert.Equal(["language", "revision"], query.Arguments.Select(a => a.Name).Order());
        Assert.All(query.Arguments, argument =>
        {
            Assert.IsNotType<NonNullType>(argument.Type);
            Assert.Equal("String", argument.Type.NamedType().Name);
        });
        Assert.IsNotType<NonNullType>(query.Type);
        var notice = Assert.IsAssignableFrom<IComplexTypeDefinition>(query.Type.NamedType());
        Assert.Equal(["contactEmail", "controllerAddress", "controllerName", "currentRevision", "document", "format",
            "noticeEffectiveDate", "noticeVersion", "refreshAtUtc", "retentionYears", "revision", "serverTimeUtc",
            "superseded"], Fields(notice));
        var document = Assert.IsAssignableFrom<IComplexTypeDefinition>(
            Assert.Single(notice.Fields, f => f.Name == "document").Type.NamedType());
        Assert.Equal(["consent", "language", "linkLabel", "sections", "title", "updated"], Fields(document));
        var section = Assert.IsAssignableFrom<IComplexTypeDefinition>(
            Assert.Single(document.Fields, f => f.Name == "sections").Type.NamedType());
        Assert.Equal(["key", "linkLabel", "paragraphs", "title"], Fields(section));

        static string[] Fields(IComplexTypeDefinition type) =>
            [.. type.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order(StringComparer.Ordinal)];
    }

    [Fact]
    public async Task AnonymousAndStaffCookieReadsPreserveTheExactTranslationAcrossRollover()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var clock = new Clock(Now);
        var first = await PublishAsync(db, Now);
        var original = PrivacyNoticePublication.Read(first);
        var second = PrivacyNoticePublication.Create(
            Settings(original.EffectiveDate.AddDays(1), "v2", "changed@example.invalid"), Locales(), "Keycloak");
        var staged = await PrivacyNoticeArchive.PublishAsync(db, second, second.Digest, Ct, clock);
        const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
        var authenticated = false;
        await using var host = await StartApiTestServerAsync(database.Factory(), services =>
        {
            services.AddSingleton<TimeProvider>(clock);
            services.AddAuthentication(scheme).AddCookie(scheme, options =>
            {
                options.DataProtectionProvider = new EphemeralDataProtectionProvider();
                options.Events.OnValidatePrincipal = context =>
                {
                    authenticated = context.Principal?.Identity?.IsAuthenticated == true;
                    return Task.CompletedTask;
                };
            });
        });
        using var client = host.GetTestClient();
        const string legacy = """
            query GetPrivacyNotice {
              privacyNotice { controllerName controllerAddress contactEmail noticeVersion noticeEffectiveDate retentionYears }
            }
            """;
        var metadata = await ReadAsync(client, query: legacy);
        Assert.Equal(first.NoticeVersion, metadata.GetProperty("noticeVersion").GetString());
        Assert.Equal(original.ControllerName, metadata.GetProperty("controllerName").GetString());
        Assert.Equal(original.ControllerAddress, metadata.GetProperty("controllerAddress").GetString());
        Assert.Equal(original.ContactEmail, metadata.GetProperty("contactEmail").GetString());
        Assert.Equal(original.RetentionYears, metadata.GetProperty("retentionYears").GetInt32());
        Assert.Equal(original.EffectiveDate, metadata.GetProperty("noticeEffectiveDate").Deserialize<DateOnly>());
        var current = await ReadAsync(client);
        Assert.Equal("en", current.GetProperty("document").GetProperty("language").GetString());
        Assert.Equal(first.Id, current.GetProperty("revision").GetGuid());
        Assert.False(current.GetProperty("superseded").GetBoolean());
        Assert.Equal(Now, current.GetProperty("serverTimeUtc").GetDateTime().ToUniversalTime());
        Assert.Equal(second.EffectiveAtUtc, current.GetProperty("refreshAtUtc").GetDateTime().ToUniversalTime());
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(client, staged.Id.ToString("N"), "de")).ValueKind);
        Assert.False(authenticated);

        var options = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "synthetic-staff"), new Claim("permissions", Permissions.Superadmin)], scheme));
        var ticket = options.TicketDataFormat.Protect(new AuthenticationTicket(principal, scheme));
        var cookie = $"{options.Cookie.Name}={ticket}";
        var withCookie = await ReadAsync(client, cookie: cookie);
        Assert.True(authenticated);
        Assert.True(JsonElement.DeepEquals(current, withCookie));

        clock.NowUtc = second.EffectiveAtUtc;
        foreach (var translation in original.Translations)
        {
            var old = await ReadAsync(client, first.Id.ToString("N"), translation.Language);
            Assert.Equal(first.Id, old.GetProperty("revision").GetGuid());
            Assert.Equal(staged.Id, old.GetProperty("currentRevision").GetGuid());
            Assert.True(old.GetProperty("superseded").GetBoolean());
            Assert.Equal(original.ContactEmail, old.GetProperty("contactEmail").GetString());
            Assert.Contains("Auth0", old.GetRawText());
            Assert.DoesNotContain("Keycloak", old.GetRawText());
            AssertDocument(translation, old);

            var active = await ReadAsync(client, staged.Id.ToString("D"), translation.Language);
            Assert.Equal(staged.Id, active.GetProperty("revision").GetGuid());
            Assert.Equal(staged.Id, active.GetProperty("currentRevision").GetGuid());
            Assert.False(active.GetProperty("superseded").GetBoolean());
            Assert.Equal(second.ContactEmail, active.GetProperty("contactEmail").GetString());
            Assert.Contains("Keycloak", active.GetRawText());
            Assert.DoesNotContain("Auth0", active.GetRawText());
            AssertDocument(second.Translations.Single(t => t.Language == translation.Language), active);
        }
        Assert.False(await db.RefTestNoticeEvidence.AnyAsync(Ct));
        Assert.False(await db.AuditEvents.AnyAsync(Ct));
    }

    [Fact]
    public async Task MissingInvalidIncompleteAndUnavailableEditionsReturnOnlyANullResult()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        PrivacyNoticeMigrationTests.AssertProvider(db);
        var clock = new Clock(Now);
        var unavailable = new UnavailableArchive();
        await using var host = await StartApiTestServerAsync(database.Factory(unavailable), services =>
            services.AddSingleton<TimeProvider>(clock));
        using var client = host.GetTestClient();
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(client)).ValueKind);
        var edition = await PublishAsync(db, Now);
        Assert.Equal(edition.Id, (await ReadAsync(client)).GetProperty("revision").GetGuid());
        foreach (var invalid in new[] { "", "unknown", Guid.NewGuid().ToString("D"), edition.Id.ToString("B") })
            Assert.Equal(JsonValueKind.Null, (await ReadAsync(client, invalid, "en")).ValueKind);
        foreach (var invalid in new[] { "", "es", "FR", "nl-BE" })
            Assert.Equal(JsonValueKind.Null, (await ReadAsync(client, edition.Id.ToString("D"), invalid)).ValueKind);

        unavailable.Fail = true;
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(client)).ValueKind);
        Assert.True(unavailable.Intercepted);
        unavailable.Fail = false;
        // Simulate incomplete storage without exposing a fragment or substituting local defaults.
        db.Entry(edition).Property(e => e.Document).CurrentValue = "{}";
        await db.SaveChangesAsync(Ct);
        Assert.Equal(JsonValueKind.Null, (await ReadAsync(client)).ValueKind);
        Assert.False(await db.RefTestNoticeEvidence.AnyAsync(Ct));
    }

    private static void AssertDocument(PrivacyNoticeDocument expected, JsonElement result)
    {
        Assert.Equal(1, result.GetProperty("format").GetInt32());
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(expected, JsonSerializerOptions.Web),
            result.GetProperty("document")));
    }

    private static async Task<JsonElement> ReadAsync(HttpClient client, string? revision = null,
        string? language = null, string? cookie = null, string query = Query)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new { query, variables = new { revision, language } })
        };
        if (cookie != null) request.Headers.Add("Cookie", cookie);
        using var response = await client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
        using var result = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty("privacyNotice").Clone();
    }

    private sealed class UnavailableArchive : DbCommandInterceptor
    {
        internal bool Fail { get; set; }
        internal bool Intercepted { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            if (Fail && command.CommandText.Contains("PrivacyNoticeEditions", StringComparison.Ordinal))
            {
                Intercepted = true;
                throw new InvalidOperationException("Synthetic unavailable archive");
            }
            return ValueTask.FromResult(result);
        }
    }
}
