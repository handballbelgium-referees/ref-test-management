using System.Text.Json;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.Configurations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Handball.Belgium.RefTestManagement.Application.Settings;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingCatalogTests
{
    // Keep an independent inventory so a rename or removal cannot silently invalidate saved IDs.
    private static readonly string[] ApprovedFeatures =
    [
        "CreateStandalone", "CreateBatch", "CreateSessions", "AddSessionEntries", "SubmitForApproval",
        "PasteParticipants", "SuggestTitles", "SearchQuestions", "LookupQuestions", "PasteQuestions",
        "ChooseQuestions", "IndividualDraw", "RedrawQuestions", "CustomWindows", "CustomScoring",
        "CustomPublication", "ChangeConfiguration", "ChangeNotifications", "MoveAttemptWindow",
        "MoveSessionWindow", "GrantExtraTime", "RotateLink", "SoftReset", "HardReset", "Revive",
        "DeleteTests", "BulkActions", "StaffQuestionReview", "StaffLiveUpdates", "AuditBrowser",
        "ColumnPreferences", "NewAutoInvitations", "RequestInvitations", "DispatchInvitations",
        "NewAutoResults", "RequestResults", "DispatchResults", "NotifyApprovers", "DispatchApproverNotices",
        "NotifyDecisions", "DispatchDecisionNotices", "RequestReports", "ReportPdf", "ReportExcel",
        "DispatchReports", "Templates", "ManageParticipantGroups", "ImportParticipantGroups"
    ];

    [Fact]
    public void CatalogCoversEveryShippedAndOptionalLeafExactlyOnce()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "RefTestManagement.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        using var file = File.OpenRead(Path.Combine(root.FullName, "RefTestManagement.Api", "appsettings.json"));
        using var document = JsonDocument.Parse(file, new() { CommentHandling = JsonCommentHandling.Skip });
        var shipped = LeafKeys(document.RootElement).ToArray();
        Assert.Equal(77, shipped.Length);
        string[] additional =
        [
            "EmailTrust:ApplicationOrigin", "EmailTrust:LogoOrigin",
            "EmailConfiguration:LogoBaseUrl", "GraphQlLimitsConfiguration:MaxExecutionDepth",
            "GraphQlLimitsConfiguration:AllowIntrospection", "PrivacyChallengeConfiguration:RateLimitBackend",
            "PrivacyChallengeConfiguration:HmacSecret", "RedisConfiguration:AuthenticationMode",
            "Identity:LivePermissionTimeoutSeconds", "Azure:KeyVault:DataProtectionKeyIdentifier",
            "Azure:KeyVault:ManagedIdentityClientId", "Azure:Redis:ManagedIdentityClientId",
            "PublicationDefaults:Standalone:Score", "PublicationDefaults:Standalone:Review",
            "PublicationDefaults:Session:Score", "PublicationDefaults:Session:Review",
            "ApplicationSettings:LockedKeys", "ApplicationSettings:ExpectedHosts"
        ];
        var keys = SettingCatalog.All.Select(d => d.Key).ToArray();
        Assert.Distinct(keys, StringComparer.OrdinalIgnoreCase);
        var features = ApprovedFeatures.Select(name => $"Features:{name}");
        Assert.Equal(shipped.Concat(additional).Concat(features).Order(StringComparer.Ordinal),
            keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void OnlyTheApprovedKeysHaveAnEditableIdAndControl()
    {
        Dictionary<SettingId, string> editable = new()
        {
            [SettingId.EnabledLanguages] = "LanguageConfiguration:EnabledLanguages",
            [SettingId.PassingPercentage] = "ScoreConfiguration:PassingPercentage",
            [SettingId.InCorrect] = "ScoreConfiguration:InCorrect",
            [SettingId.NotAnswered] = "ScoreConfiguration:NotAnswered",
            [SettingId.NegativeScore] = "ScoreConfiguration:NegativeScore",
            [SettingId.PenalizeGuessingStrategy] = "ScoreConfiguration:PenalizeGuessingStrategy",
            [SettingId.ExpirationIfNotStarted] = "RefTestExpirationConfiguration:ExpirationIfNotStarted",
            [SettingId.ScheduledDelayMinutes] = "EmailConfiguration:ScheduledDelayMinutes",
            [SettingId.PollingIntervalSeconds] = "BackgroundJobConfiguration:PollingIntervalSeconds",
            [SettingId.BatchSize] = "BackgroundJobConfiguration:BatchSize",
            [SettingId.StandaloneScore] = "PublicationDefaults:Standalone:Score",
            [SettingId.StandaloneReview] = "PublicationDefaults:Standalone:Review",
            [SettingId.SessionScore] = "PublicationDefaults:Session:Score",
            [SettingId.SessionReview] = "PublicationDefaults:Session:Review"
        };
        foreach (var name in ApprovedFeatures)
        {
            var id = Enum.Parse<SettingId>($"Feature{name}");
            editable.Add(id, $"Features:{name}");
            var feature = SettingCatalog.Get(id);
            Assert.Equal("Features", feature.Group);
            Assert.Equal(SettingKind.Boolean, feature.Kind);
            Assert.Equal(SettingConsumer.Both, feature.Consumer);
        }
        Assert.Equal(editable.Keys.Order(), Enum.GetValues<SettingId>());
        foreach (var (id, key) in editable)
        {
            var definition = SettingCatalog.Get(id);
            Assert.Equal(key, definition.Key);
            Assert.Equal(id, definition.Id);
            Assert.Contains(definition, SettingCatalog.All);
            var restart = id is SettingId.PollingIntervalSeconds or SettingId.BatchSize;
            Assert.Equal(restart ? SettingAccess.Restart : SettingAccess.Live, definition.Access);
            if (restart)
                Assert.Equal(SettingConsumer.Worker, definition.Consumer);
        }
        Assert.All(SettingCatalog.All, definition =>
        {
            Assert.False(string.IsNullOrWhiteSpace(definition.Group));
            Assert.Equal(definition.Id.HasValue, definition.Access is SettingAccess.Live or SettingAccess.Restart);
            Assert.Equal(definition.Id.HasValue, definition.Kind != SettingKind.ReadOnly);
        });
    }

    [Theory]
    [InlineData("EmailConfiguration:BaseUrl")]
    [InlineData("EmailConfiguration:LogoBaseUrl")]
    [InlineData("EmailConfiguration:BrevoApiUrl")]
    [InlineData("EmailTrust:ApplicationOrigin")]
    [InlineData("EmailTrust:LogoOrigin")]
    public void MailDestinationsHaveNoEditorOrLockId(string key)
    {
        var entry = Assert.Single(SettingCatalog.All, item => item.Key == key);
        Assert.Equal(SettingAccess.Status, entry.Access);
        Assert.Equal(SettingConsumer.Both, entry.Consumer);
        Assert.Null(entry.Id);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["EmailConfiguration:BaseUrl"] = "https://app.example.invalid",
            ["EmailTrust:ApplicationOrigin"] = "https://app.example.invalid",
            ["ApplicationSettings:LockedKeys:0"] = key
        }).Build();
        var error = Assert.Throws<InvalidOperationException>(() =>
            DeploymentSettings.Create(config, HostingMode.Api, new ServiceCollection()));
        Assert.StartsWith("ApplicationSettings:LockedKeys", error.Message);
    }

    [Fact]
    public void CredentialsAndImpactReviewedKeysRetainTheirProtection()
    {
        string[] secrets =
        [
            "ConnectionStrings:RefTestManagement", "EmailConfiguration:BrevoApiKey",
            "Identity:Auth0:ClientSecret", "Identity:Auth0:ManagementClientSecret",
            "Identity:Keycloak:AdminClientSecret", "Identity:Keycloak:ClientSecret",
            "PrivacyChallengeConfiguration:HmacSecret", "RedisConfiguration:Endpoint"
        ];
        Assert.Equal(secrets, SettingCatalog.All.Where(d => d.Access == SettingAccess.Secret)
            .Select(d => d.Key).Order(StringComparer.Ordinal));
        Assert.Equal("ScoreConfiguration:Correct", Assert.Single(SettingCatalog.All,
            d => d.Access == SettingAccess.Fixed).Key);
        Assert.All(SettingCatalog.All.Where(d => d.Key.StartsWith("PrivacyConfiguration:", StringComparison.Ordinal)
            || d.Key.StartsWith("AuditLogConfiguration:", StringComparison.Ordinal)
            || d.Key is "ReportConfiguration:RecipientEmails" or "BackgroundJobConfiguration:EnableCleanup"
                or "BackgroundJobConfiguration:CleanupIntervalHours" or "BackgroundJobConfiguration:RetainCompletedJobsDays"
                or "BackgroundJobConfiguration:RetainFailedJobsDays"), d => Assert.Equal(SettingAccess.Impact, d.Access));
    }

    // Collect names only. Array elements belong to a single ordered setting.
    private static IEnumerable<string> LeafKeys(JsonElement element, string prefix = "")
    {
        foreach (var property in element.EnumerateObject())
        {
            var key = prefix + property.Name;
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                foreach (var child in LeafKeys(property.Value, key + ":"))
                    yield return child;
            }
            else
                yield return key;
        }
    }
}
