using System.Net;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

[CollectionDefinition("Production API integration", DisableParallelization = true)]
public sealed class ProductionApiIntegrationCollection
{
}

[Collection("Production API integration")]
public sealed class PrivacyWithdrawalGetRequestTests
{
    private const string TestIndexHtml = "<!doctype html><html><body><app-root></app-root></body></html>";

    [Fact]
    public async Task ProductionApiSetsSecurityHeadersAndRejectsGraphQlGetMutations()
    {
        using var testEnvironment = new TestApiEnvironment();
        await testEnvironment.InitializeAsync(TestContext.Current.CancellationToken);
        using var factory = new ProductionApiFactory(testEnvironment);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://security-test.example")
        });
        const string mutation = """
            mutation {
              confirmPrivacyWithdrawal(input: { key: "test-one-time-key" }) {
                privacyWithdrawalConfirmationResult {
                  accepted
                }
              }
            }
            """;

        using var response = await client.GetAsync(
            $"/graphql?query={Uri.EscapeDataString(mutation)}",
            TestContext.Current.CancellationToken);

        var responsePolicy = response.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("default-src 'self';", responsePolicy);
        Assert.Contains("script-src 'self';", responsePolicy);
        Assert.Contains("style-src 'self';", responsePolicy);
        Assert.Contains("object-src 'none';", responsePolicy);
        Assert.Contains("frame-src 'none';", responsePolicy);
        Assert.Contains("connect-src 'self';", responsePolicy);
        Assert.DoesNotContain("wss:", responsePolicy);
        Assert.Contains("style-src-elem 'self' 'unsafe-inline';", responsePolicy);
        Assert.Contains("style-src-attr 'unsafe-inline';", responsePolicy);
        Assert.DoesNotContain("https:", responsePolicy);
        Assert.DoesNotContain("script-src 'self' 'unsafe-inline'", responsePolicy);
        Assert.DoesNotContain("style-src 'self' 'unsafe-inline'", responsePolicy);
        Assert.DoesNotContain("nonce-", responsePolicy);
        Assert.Equal(
            "max-age=31536000",
            response.Headers.GetValues("Strict-Transport-Security").Single());
        Assert.DoesNotContain(
            "includeSubDomains",
            response.Headers.GetValues("Strict-Transport-Security").Single(),
            StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        var responseBody = await response.Content.ReadAsStringAsync(
            TestContext.Current.CancellationToken);
        using var errorDocument = JsonDocument.Parse(responseBody);
        Assert.True(errorDocument.RootElement.TryGetProperty("errors", out var errors));
        Assert.NotEmpty(errors.EnumerateArray());

        using var indexResponse = await client.GetAsync("/", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, indexResponse.StatusCode);
        var indexPolicy = indexResponse.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Equal(responsePolicy, indexPolicy);
        var indexHtml = await indexResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(TestIndexHtml, indexHtml);

        using var directIndexResponse = await client.GetAsync(
            "/index.html",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, directIndexResponse.StatusCode);
        Assert.Equal(
            TestIndexHtml,
            await directIndexResponse.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ProductionApiRejectsIntrospection()
    {
        using var testEnvironment = new TestApiEnvironment();
        await testEnvironment.InitializeAsync(TestContext.Current.CancellationToken);
        using var factory = new ProductionApiFactory(testEnvironment);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://security-test.example")
        });

        using var response = await client.PostAsync(
            "/graphql",
            new StringContent(
                """{"query":"{ __schema { queryType { name } } }"}""",
                System.Text.Encoding.UTF8,
                "application/json"),
            TestContext.Current.CancellationToken);

        using var document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.True(document.RootElement.TryGetProperty("errors", out var errors));
        Assert.NotEmpty(errors.EnumerateArray());
        Assert.False(document.RootElement.TryGetProperty("data", out var data)
                     && data.ValueKind == JsonValueKind.Object
                     && data.TryGetProperty("__schema", out _));
    }

    private sealed class ProductionApiFactory(TestApiEnvironment environment) : WebApplicationFactory<global::Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseWebRoot(environment.WebRootPath);
            builder.UseSetting("Hosting:Mode", "Api");
            builder.UseSetting("Hosting:Provider", "Azure");
            builder.UseSetting(
                "Azure:KeyVault:DataProtectionKeyIdentifier",
                "https://vault.example/keys/test-key");
            builder.UseSetting("DatabaseProvider", "SQLite");
            builder.UseSetting("ConnectionStrings:RefTestManagement", environment.ConnectionString);
        }
    }

    private sealed class TestApiEnvironment : IDisposable
    {
        // Keep the initialized schema alive across the split API's startup and request scopes.
        private readonly SqliteConnection _database = new($"Data Source=api-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False");
        public string ConnectionString => _database.ConnectionString;

        public string WebRootPath { get; } =
            Path.Combine(Path.GetTempPath(), $"ref-test-management-api-{Guid.NewGuid():N}");

        private readonly Dictionary<string, string?> _previousValues = new()
        {
            ["EmailConfiguration__BaseUrl"] = Environment.GetEnvironmentVariable("EmailConfiguration__BaseUrl"),
            ["EmailTrust__ApplicationOrigin"] = Environment.GetEnvironmentVariable("EmailTrust__ApplicationOrigin"),
            ["DatabaseProvider"] = Environment.GetEnvironmentVariable("DatabaseProvider"),
            ["ConnectionStrings__RefTestManagement"] =
                Environment.GetEnvironmentVariable("ConnectionStrings__RefTestManagement"),
            ["ForwardedHeadersConfiguration__KnownNetworks__0"] =
                Environment.GetEnvironmentVariable("ForwardedHeadersConfiguration__KnownNetworks__0"),
            ["Identity__Auth0__Domain"] = Environment.GetEnvironmentVariable("Identity__Auth0__Domain"),
            ["Identity__Auth0__Audience"] = Environment.GetEnvironmentVariable("Identity__Auth0__Audience"),
            ["Identity__Auth0__ClientId"] = Environment.GetEnvironmentVariable("Identity__Auth0__ClientId"),
            ["Identity__Auth0__ClientSecret"] = Environment.GetEnvironmentVariable("Identity__Auth0__ClientSecret")
        };

        public TestApiEnvironment()
        {
            _database.Open();
            Directory.CreateDirectory(WebRootPath);
            File.WriteAllText(
                Path.Combine(WebRootPath, "index.html"),
                TestIndexHtml);

            Environment.SetEnvironmentVariable("EmailConfiguration__BaseUrl", "https://exam.example.invalid");
            Environment.SetEnvironmentVariable("EmailTrust__ApplicationOrigin", "https://exam.example.invalid");
            Environment.SetEnvironmentVariable("DatabaseProvider", "SQLite");
            Environment.SetEnvironmentVariable(
                "ConnectionStrings__RefTestManagement",
                ConnectionString);
            Environment.SetEnvironmentVariable(
                "ForwardedHeadersConfiguration__KnownNetworks__0",
                "127.0.0.1/32");
            Environment.SetEnvironmentVariable("Identity__Auth0__Domain", "test.example");
            Environment.SetEnvironmentVariable("Identity__Auth0__Audience", "test-api");
            Environment.SetEnvironmentVariable("Identity__Auth0__ClientId", "test-client");
            Environment.SetEnvironmentVariable("Identity__Auth0__ClientSecret", "unused-test-placeholder");
        }

        public async Task InitializeAsync(CancellationToken ct)
        {
            await using var db = new RefTestManagementContext(new DbContextOptionsBuilder<RefTestManagementContext>()
                .UseSqlite(_database).Options);
            await db.Database.EnsureCreatedAsync(ct);
            await MailboxReviewMaintenance.ReconcileAsync(db, DateTime.UtcNow, ct);
        }

        public void Dispose()
        {
            foreach (var (name, value) in _previousValues)
                Environment.SetEnvironmentVariable(name, value);

            _database.Dispose();
            Directory.Delete(WebRootPath, recursive: true);
        }
    }
}
