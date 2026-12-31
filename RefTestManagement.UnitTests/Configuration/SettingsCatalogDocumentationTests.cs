using System.Globalization;
using Handball.Belgium.RefTestManagement.Application.Settings;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsCatalogDocumentationTests
{
    internal static string RepositoryRoot()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "RefTestManagement.slnx")))
            root = root.Parent;
        Assert.NotNull(root);
        return root.FullName;
    }

    internal static string[] ReadGuide(string file) =>
        File.ReadAllLines(Path.Combine(RepositoryRoot(), "docs", file));

    [Fact]
    public void OperationsGuideListsEveryKeyWithItsAccessConsumerAndEditorLimits()
    {
        var lines = ReadGuide("APPLICATION-SETTINGS.md");
        var header = Array.IndexOf(lines, "| Configuration key | Access | Consumer | Editor input |");
        Assert.True(header >= 0, "The configuration key matrix is missing from the operations guide.");
        var documented = lines.Skip(header + 2).TakeWhile(line => line.StartsWith('|'));
        var expected = SettingCatalog.All.Select(entry =>
        {
            var input = entry.Kind switch
            {
                SettingKind.ReadOnly => "—",
                SettingKind.Number => string.Create(CultureInfo.InvariantCulture,
                    $"{entry.Minimum}–{entry.Maximum} {entry.Unit}"),
                _ => entry.Kind.ToString()
            };
            return $"| `{entry.Key}` | {entry.Access} | {entry.Consumer} | {input} |";
        });

        Assert.Equal(expected.Order(StringComparer.Ordinal), documented.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void FeatureGuideNamesEveryOwnerActionAndSuspensionEffect()
    {
        var rows = ReadGuide("FEATURE-TOGGLES.md")
            .Where(line => line.StartsWith("| `Features:", StringComparison.Ordinal))
            .Select(line => line.Trim('|').Split('|', StringSplitOptions.TrimEntries))
            .ToArray();

        Assert.All(rows, columns =>
        {
            Assert.Equal(6, columns.Length);
            Assert.All(columns, value => Assert.False(string.IsNullOrWhiteSpace(value)));
        });
        var expected = FeatureCatalog.All.Select(feature => ($"`{feature.Key}`", feature.Owner));
        Assert.Equal(expected.OrderBy(item => item.Item1, StringComparer.Ordinal),
            rows.Select(row => (row[0], row[1])).OrderBy(item => item.Item1, StringComparer.Ordinal));
    }
}
