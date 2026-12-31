using System.Security.Cryptography;
using System.Text.Json;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>Only aggregate coverage and the two safe worker settings can leave the host monitor.</summary>
public sealed record SettingsHostStatus(bool CanEdit, bool Drift, int Expected, int Reporting,
    int Workers, int AppliedWorkers, int? ActiveBatchSize, int? ActivePollingIntervalSeconds, bool PendingRestart)
{
    public const int CatalogVersion = FeatureCatalog.Version;
    private static readonly string FeatureMarker = Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(FeatureCatalog.All.OrderBy(feature => feature.Id))));

    // Process roles and provider labels intentionally differ between instances. Compare only inputs that
    // determine effective editable values, including feature semantics and the upstream phrase language.
    public static string Marker(SettingsBaseline baseline) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            CatalogVersion, baseline.Values, baseline.PhraseLanguage,
            FeatureMarker,
            Locks = baseline.Locks.Order(), Roles = baseline.ExpectedHosts.Order(StringComparer.Ordinal)
        })));
}
