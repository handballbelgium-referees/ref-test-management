using System.Globalization;
using Handball.Belgium.RefTestManagement.Domain.Settings;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

public static class SettingsCommit
{
    /// <summary>Pinning the inherited value changes ownership even when the value is identical.</summary>
    public static IReadOnlyList<SettingDifference> Differences(SettingsSnapshot before, SettingsSnapshot after)
    {
        var result = new List<SettingDifference>();
        foreach (var id in Enum.GetValues<SettingId>())
        {
            var wasSaved = before.Overrides.ContainsKey(id);
            var saved = after.Overrides.ContainsKey(id);
            var old = Format(before.Values.Get(id));
            var next = Format(after.Values.Get(id));
            if (saved != wasSaved || old != next)
                result.Add(new(SettingCatalog.Get(id).Key, saved ? "Set" : "Reset", old, next));
        }
        return result;
    }

    private static string Format(SettingValue value) =>
        value.Number?.ToString(CultureInfo.InvariantCulture) ?? value.Flag?.ToString() ?? value.Mode?.ToString()
        ?? string.Join(",", value.Languages!.Value);
}
