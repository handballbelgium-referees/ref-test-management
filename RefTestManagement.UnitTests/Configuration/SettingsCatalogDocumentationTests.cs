using System.Globalization;
using Handball.Belgium.RefTestManagement.Application.Settings;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsCatalogDocumentationTests
{
    [Fact]
    public void OperationsGuideListsEveryKeyWithItsAccessConsumerAndEditorLimits()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "RefTestManagement.slnx")))
            root = root.Parent;
        Assert.NotNull(root);

        var lines = File.ReadAllLines(Path.Combine(root.FullName, "docs", "APPLICATION-SETTINGS.md"));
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
}
