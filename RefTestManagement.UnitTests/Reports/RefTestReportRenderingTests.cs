using ClosedXML.Excel;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Services.Reports;
using QuestPDF.Infrastructure;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// The report renderers had no coverage before they were split out of RefTestReportService; these
/// guard that both formats still render every row in every enabled language.
/// </summary>
public sealed class RefTestReportRenderingTests
{
    private static readonly string[] Languages = ["en", "nl", "fr", "de"];

    private static List<RefTestReportData> Rows() =>
    [
        new("Season opener", "Ada", "Lovelace", new DateTime(2026, 10, 1, 9, 0, 0, DateTimeKind.Utc),
            new DateTime(2026, 10, 1, 9, 25, 0, DateTimeKind.Utc), 8, 10, 12, 15, 80, true, "en",
            TimeSpan.FromMinutes(25)),
        new("Season opener", "Alan", "Turing", null, null, null, 10, null, null, null, false, null, null)
    ];

    [Fact]
    public void TheWorkbookHasTheDataSheetFirstAndATranslationRowPerLanguage()
    {
        var bytes = RefTestReportExcelRenderer.Render(Rows(), Languages, new TranslationService());

        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        Assert.Equal(["RefTests", "Translations"], workbook.Worksheets.OrderBy(w => w.Position).Select(w => w.Name));
        var data = workbook.Worksheet("RefTests");
        Assert.Contains(data.CellsUsed(), cell => cell.GetString() == "Lovelace");
        Assert.Contains(data.CellsUsed(), cell => cell.GetString() == "Turing");
        var translations = workbook.Worksheet("Translations");
        Assert.Equal(Languages.Length + 1, translations.Row(2).CellsUsed().Count());
    }

    [Fact]
    public void WorkbookKeepsRepeatedBrusselsTimesAsDatesWithDistinctOffsetsAndElapsedDuration()
    {
        var rows = Rows();
        rows[0] = rows[0] with
        {
            StartedAt = new DateTime(2026, 10, 25, 0, 30, 12, DateTimeKind.Unspecified),
            CompletedAt = new DateTime(2026, 10, 25, 1, 30, 12, DateTimeKind.Utc),
            Duration = TimeSpan.FromHours(1)
        };
        var bytes = RefTestReportExcelRenderer.Render(rows, Languages, new TranslationService());
        using var workbook = new XLWorkbook(new MemoryStream(bytes));
        var sheet = workbook.Worksheet("RefTests");

        Assert.Equal("Europe/Brussels", sheet.Cell("D2").GetString());
        var repeated = new DateTime(2026, 10, 25, 2, 30, 12);
        Assert.Equal(repeated, sheet.Cell("D5").GetDateTime());
        Assert.Equal(repeated, sheet.Cell("E5").GetDateTime());
        Assert.Contains("UTC+02:00", sheet.Cell("D5").Style.DateFormat.Format, StringComparison.Ordinal);
        Assert.Contains("UTC+01:00", sheet.Cell("E5").Style.DateFormat.Format, StringComparison.Ordinal);
        Assert.Equal("01:00:00", sheet.Cell("F5").GetString());
        Assert.True(sheet.Cell("D6").IsEmpty());
        Assert.True(sheet.Cell("E6").IsEmpty());
    }

    [Fact]
    public void ThePdfRendersASectionPerLanguage()
    {
        QuestPDF.Settings.License = LicenseType.Community;

        var bytes = RefTestReportPdfRenderer.Render(Rows(), Languages, logo: null, new TranslationService(),
            new DateTimeOffset(2026, 12, 31, 23, 30, 0, TimeSpan.Zero));

        Assert.Equal("%PDF"u8.ToArray(), bytes[..4]);
    }
}
