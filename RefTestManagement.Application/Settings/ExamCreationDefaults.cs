using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>A creator reviews only exam choices. Worker changes never invalidate this marker.</summary>
public sealed record ExamCreationDefaults(int ValiditySeconds, ScoreConfiguration Scoring,
    PublicationRules Publication, string Marker)
{
    public static ExamCreationDefaults From(SettingsValues values, bool inSession)
    {
        var publication = inSession ? values.Session : values.Standalone;
        var marker = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            inSession, values.ValiditySeconds, values.Scoring, publication
        })));
        return new(values.ValiditySeconds, values.ToScoreConfiguration(), publication, marker);
    }

    public void EnsureReviewed(string? expected)
    {
        if (expected != null && !string.Equals(expected, Marker, StringComparison.Ordinal))
            throw new SettingsValidationException("CREATION_DEFAULTS_STALE");
    }
}
