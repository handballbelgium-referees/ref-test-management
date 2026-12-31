using System.Security.Cryptography;
using System.Text.Json;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>Only aggregate coverage and the two safe worker settings can leave the host monitor.</summary>
public sealed record SettingsHostStatus(bool CanEdit, bool Drift, int Expected, int Reporting,
    int Workers, int AppliedWorkers, int? ActiveBatchSize, int? ActivePollingIntervalSeconds, bool PendingRestart)
{
    public const int CatalogVersion = 1;

    // Process roles and provider labels intentionally differ between instances. Compare only inputs that
    // determine effective editable values, including the language imposed by the upstream mapping.
    public static string Marker(SettingsBaseline baseline) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            CatalogVersion, baseline.Values, baseline.PhraseLanguage,
            Locks = baseline.Locks.Order(), Roles = baseline.ExpectedHosts.Order(StringComparer.Ordinal)
        })));
}
