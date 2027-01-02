using System.Collections.Concurrent;
using System.Net.Http.Json;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static Handball.Belgium.RefTestManagement.Security.Permissions.Settings;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsRedactionTests
{
    private const string Canary = "synthetic-settings-canary";
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    private const string Catalog = """
        query {
          applicationSettings {
            revision requiredLanguage
            entries { key id access source hasOverride effective { number flag mode languages }
                      inherited { number flag mode languages }
                      feature { subgroup available queue queueId existing blockedBy } }
            queues { observedAtUtc categories { id pending held processing } }
            hosts { canEdit expected reporting activeBatchSize }
          }
        }
        """;
    private const string Preview = """
        mutation Review($input: PreviewApplicationSettingsInput!) {
          previewApplicationSettings(input: $input) { errorCode errorId confirmation changes { id } }
        }
        """;
    private const string Apply = """
        mutation Commit($input: ApplyApplicationSettingsInput!) {
          applyApplicationSettings(input: $input) { errorCode errorId revision }
        }
        """;

    [Fact]
    public async Task CatalogIsAllowlistedAndUncacheableEvenForAnAdministrator()
    {
        var baseline = SettingsBaseline.Default;
        var logs = new Capture();
        await using var host = await SettingsApiFixture.StartAsync(baseline with
        {
            Statuses = baseline.Statuses.Add("EmailConfiguration:BrevoApiKey", Canary)
                .Add("EmailTrust:ApplicationOrigin", Canary).Add("EmailTrust:LogoOrigin", Canary)
                .Add("EmailConfiguration:BaseUrl", Canary).Add("EmailConfiguration:LogoBaseUrl", Canary)
                .Add("EmailConfiguration:BrevoApiUrl", Canary)
                .Add("not-in-catalog", Canary)
        }, services => services.AddSingleton<ILoggerProvider>(logs));

        using var result = await SendAsync(host, Catalog);
        var entries = result.RootElement.GetProperty("data").GetProperty("applicationSettings").GetProperty("entries");
        Assert.Equal(SettingCatalog.All.Length, entries.GetArrayLength());
        foreach (var entry in entries.EnumerateArray().Where(e => e.GetProperty("access").GetString() is
                    "SECRET" or "STATUS" or "IMPACT" or "DEPLOY"))
        {
            foreach (var field in new[] { "id", "source", "inherited", "effective" })
                Assert.Equal(JsonValueKind.Null, entry.GetProperty(field).ValueKind);
            Assert.False(entry.GetProperty("hasOverride").GetBoolean());
        }
        Assert.DoesNotContain(logs.Messages, message => message.Contains(Canary));
    }

    [Fact]
    public async Task InvalidValuesAndConfirmationsNeverAppearInErrorsLogsOrAudit()
    {
        var logs = new Capture();
        await using var host = await SettingsApiFixture.StartAsync(configure: s => s.AddSingleton<ILoggerProvider>(logs));
        object change = new { id = "BATCH_SIZE", operation = "SET", number = 27 };
        using var rejected = await SendAsync(host, Preview, new
        {
            input = new { revision = "0", changes = new[] { new { id = "ENABLED_LANGUAGES", operation = "SET", languages = new[] { Canary } } } }
        });
        Assert.Contains("LANGUAGES", rejected.RootElement.GetRawText());
        using var invalid = await SendAsync(host, Apply, new
        {
            input = new { revision = "0", changes = new[] { change }, confirmation = Canary }
        });
        Assert.Contains("INVALID_PREVIEW", invalid.RootElement.GetRawText());
        using var preview = await SendAsync(host, Preview, new { input = new { revision = "0", changes = new[] { change } } });
        var confirmation = preview.RootElement.GetProperty("data").GetProperty("previewApplicationSettings")
            .GetProperty("confirmation").GetString();
        Assert.False(string.IsNullOrEmpty(confirmation));
        using var applied = await SendAsync(host, Apply, new
        {
            input = new { revision = "0", changes = new[] { change }, confirmation }
        });
        Assert.DoesNotContain(confirmation, applied.RootElement.GetRawText());
        await using var db = host.Database.CreateContext();
        var audit = JsonSerializer.Serialize(await db.AuditEvents.AsNoTracking().ToListAsync(Cancellation));
        Assert.DoesNotContain(confirmation, audit);
        Assert.DoesNotContain(Canary, audit);
        Assert.DoesNotContain(logs.Messages, m => m.Contains(Canary) || m.Contains(confirmation));
    }

    [Theory]
    [InlineData(Canary)]
    [InlineData("EmailConfiguration:BaseUrl")]
    [InlineData("EmailConfiguration:LogoBaseUrl")]
    [InlineData("EmailConfiguration:BrevoApiUrl")]
    [InlineData("EmailTrust:ApplicationOrigin")]
    [InlineData("EmailTrust:LogoOrigin")]
    public async Task UnknownKeyInRawVariablesCannotBecomeAnOverride(string key)
    {
        var logs = new Capture();
        await using var host = await SettingsApiFixture.StartAsync(configure: s => s.AddSingleton<ILoggerProvider>(logs));
        using var rejected = await AuthorizationSchemaTests.ExecuteGraphQlWithVariablesAsync(host.Client, Preview,
            new { input = new { revision = "0", changes = new[] { new { id = key, operation = "SET", number = 1 } } } },
            Cancellation, View, Edit);
        Assert.NotEmpty(AuthorizationSchemaTests.GraphQlErrors(rejected));
        Assert.DoesNotContain(Canary, rejected.RootElement.GetRawText());
        Assert.DoesNotContain(logs.Messages, message => message.Contains(Canary));
        await using var db = host.Database.CreateContext();
        Assert.False(await db.ApplicationSettings.AnyAsync(Cancellation));
        Assert.False(await db.AuditEvents.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task FailedQueueObservationIsRedactedAndDoesNotBlockRecovery()
    {
        var logs = new Capture();
        await using var host = await SettingsApiFixture.StartAsync(configure: s =>
        {
            s.AddSingleton<ILoggerProvider>(logs);
            s.AddSingleton<ISettingsStore>(new UnavailableQueues());
        });
        using var read = await SendAsync(host, Catalog);
        var catalog = read.RootElement.GetProperty("data").GetProperty("applicationSettings");
        Assert.Equal(JsonValueKind.Null, catalog.GetProperty("queues").ValueKind);
        Assert.Equal(SettingCatalog.All.Length, catalog.GetProperty("entries").GetArrayLength());
        Assert.DoesNotContain(logs.Messages, message => message.Contains(Canary));
    }

    [Fact]
    public async Task AProviderFailureCannotExposeItsMessage()
    {
        var logs = new Capture();
        await using var host = await SettingsApiFixture.StartAsync(configure: s =>
        {
            s.AddSingleton<ILoggerProvider>(logs);
            s.AddSingleton<ISettingsStore>(new UnavailableStore());
        });
        using var result = await SendAsync(host, Catalog, expectErrors: true);
        Assert.Contains("SETTINGS_UNAVAILABLE", result.RootElement.GetRawText());
        Assert.DoesNotContain(logs.Messages, message => message.Contains(Canary));
    }

    private static async Task<JsonDocument> SendAsync(SettingsApiFixture host, string query, object? variables = null,
        bool expectErrors = false)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/graphql")
        {
            Content = JsonContent.Create(new { query, variables })
        };
        request.Headers.Add("X-Permissions", new[] { View, Edit });
        using var response = await host.Client.SendAsync(request, Cancellation);
        var text = await response.Content.ReadAsStringAsync(Cancellation);
        Assert.DoesNotContain(Canary, text);
        var json = JsonDocument.Parse(text);
        if (!expectErrors)
            Assert.Empty(AuthorizationSchemaTests.GraphQlErrors(json));
        Assert.True(response.Headers.CacheControl?.NoStore);
        return json;
    }

    private sealed class UnavailableQueues : ISettingsStore, ISettingsQueueReader
    {
        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) =>
            Task.FromResult(SettingsResolver.Resolve(SettingsBaseline.Default, 0,
                System.Collections.Immutable.ImmutableDictionary<SettingId, SettingValue>.Empty));
        public Task<SettingsSnapshot> CommitAsync(long expectedRevision, IReadOnlyList<SettingsChange> changes,
            CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<FeatureQueueCount>> ReadQueueCountsAsync(CancellationToken ct) =>
            throw new InvalidOperationException(Canary);
    }

    private sealed class UnavailableStore : ISettingsStore
    {
        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) => throw new InvalidOperationException(Canary);
        public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> changes,
            CancellationToken ct) => throw new InvalidOperationException(Canary);
    }

    private sealed class Capture : ILoggerProvider, ILogger
    {
        internal ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Enqueue(formatter(state, exception) + exception);
        public void Dispose() { }
    }
}
