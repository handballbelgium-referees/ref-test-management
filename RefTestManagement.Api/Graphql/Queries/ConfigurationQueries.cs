using Handball.Belgium.RefTestManagement.Api.Identity;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Caching;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

public sealed record PublicationDefaults(int Revision, PublicationMode Score, PublicationMode Review,
    PublicationMode[] ScoreModes, PublicationMode[] ReviewModes);

public sealed record ExamCreationDefaultsDto(int ValiditySeconds, string Marker, ScoreConfiguration Scoring,
    PublicationDefaults Publication);

/// <summary>Configuration queries used to initialize the application and staff creation UI.</summary>
[QueryType]
public static partial class ConfigurationQueries
{
    /// <summary>Only the fields a creator can review. No administrator state is projected.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    [CacheControl(MaxAge = 0)]
    public static async Task<ExamCreationDefaultsDto> GetExamCreationDefaultsAsync(bool inSession,
        [Service] FeatureAccess reader, CancellationToken ct)
    {
        // Creators can review both sets of defaults. This grant alone does not authorize
        // session creation, so the preview must not reveal that action's availability.
        var current = await ReadSettingsAsync(reader, ct);
        var draft = ExamCreationDefaults.From(current.Values, inSession);
        return new(draft.ValiditySeconds, draft.Marker, draft.Scoring, Modes(inSession, draft.Publication));
    }

    private static async Task<SettingsSnapshot> ReadSettingsAsync(ISettingsReader reader, CancellationToken ct)
    {
        try
        {
            return await reader.ReadAsync(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode("SETTINGS_UNAVAILABLE")
                .SetMessage("The settings are temporarily unavailable. Try again.").Build());
        }
    }

    internal static ISettingsReader? ForCreation(ISettingsReader? reader, SettingsHostStore? hosts) =>
        reader == null ? null : new CreationReader(reader, hosts);

    private sealed class CreationReader(ISettingsReader reader, SettingsHostStore? hosts) : ISettingsReader
    {
        public async Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            try
            {
                var snapshot = await reader.ReadAsync(ct);
                if (hosts != null && (await hosts.StatusAsync(snapshot, ct)).Drift)
                    throw new SettingsValidationException("SETTINGS_UNAVAILABLE");
                return snapshot;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                throw new SettingsValidationException("SETTINGS_UNAVAILABLE");
            }
        }
    }

    /// <summary>Current choices for a single creation scope. Rechecked at confirmation.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    [CacheControl(MaxAge = 0)]
    public static async Task<PublicationDefaults> GetPublicationDefaultsAsync(bool inSession,
        [Service] ISettingsReader reader, CancellationToken ct)
    {
        var values = (await ReadSettingsAsync(reader, ct)).Values;
        return Modes(inSession, inSession ? values.Session : values.Standalone);
    }

    private static PublicationDefaults Modes(bool inSession, PublicationRules defaults)
    {
        var modes = Enum.GetValues<PublicationMode>();
        return new(RefTestPublicationDefaults.Revision, defaults.Score, defaults.Review,
            [.. modes.Where(score => modes.Any(review => new PublicationRules(score, review).IsValid(inSession)))],
            [.. modes.Where(review => modes.Any(score => new PublicationRules(score, review).IsValid(inSession)))]);
    }

    /// <summary>
    /// Gets the enabled languages from configuration.
    /// </summary>
    /// <returns>An array of enabled languages.</returns>
    [CacheControl(MaxAge = 0)]
    public static async Task<string[]> GetEnabledLanguagesAsync([Service] ISettingsReader reader, CancellationToken ct)
        => [.. (await ReadSettingsAsync(reader, ct)).Values.EnabledLanguages];

    /// <summary>
    /// Gets the score configuration.
    /// </summary>
    /// <param name="reader">Effective settings for this operation.</param>
    /// <param name="ct">Request cancellation.</param>
    /// <returns>The score configuration.</returns>
    [CacheControl(MaxAge = 0)]
    public static async Task<ScoreConfiguration> GetScoreConfigurationAsync([Service] ISettingsReader reader,
        CancellationToken ct) => (await ReadSettingsAsync(reader, ct)).Values.ToScoreConfiguration();

    /// <summary>
    /// Gets the results mail scheduled delay in minutes.
    /// </summary>
    /// <returns>The scheduled delay minutes for results email.</returns>
    [CacheControl(MaxAge = 0)]
    public static async Task<int> GetResultsEmailDelayMinutesAsync([Service] ISettingsReader reader, CancellationToken ct)
        => (await ReadSettingsAsync(reader, ct)).Values.DelayMinutes;

    /// <summary>
    /// Gets the configured identity provider for public sign-in information.
    /// </summary>
    [CacheControl(MaxAge = 3600)]
    public static string GetIdentityProvider([Service] IConfiguration configuration)
    {
        var provider = IdentityProviderSelector.Resolve(configuration);
        return IdentityProviderSelector.SchemeName(provider);
    }
}
