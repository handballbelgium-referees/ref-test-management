using System.Xml.Linq;
using ClosedXML.Excel;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Services.Reports;
using QuestPDF.Fluent;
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
            new DateTime(2026, 10, 1, 9, 25, 0, DateTimeKind.Utc), 8, 10, 12, 15, 80, ScoringOutcome.Passed, "en",
            TimeSpan.FromMinutes(25), 80),
        new("Season opener", "Alan", "Turing", null, null, null, 10, null, null, null,
            ScoringOutcome.Ungraded, null, null, 75),
        new("Signed", "", "", null, DateTime.UnixEpoch, 0, 10, -1, 4, -25, ScoringOutcome.Failed, "fr", null, 70),
        new("Historical", "", "", null, DateTime.UnixEpoch, 0, 10, 0, 4, 0, ScoringOutcome.PolicyUnknown, "nl", null, null)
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
        Assert.Equal(14, data.LastColumnUsed()!.ColumnNumber());
        Assert.Equal(XLPageOrientation.Landscape, data.PageSetup.PageOrientation);
        Assert.Equal(1, data.PageSetup.PagesWide);
        Assert.Equal(80d, data.Cell("N5").GetDouble());
        Assert.True(data.Cell("L6").IsEmpty());
        Assert.Equal(75d, data.Cell("N6").GetDouble());
        Assert.Equal(-1d, data.Cell("J7").GetDouble());
        Assert.Equal(-25d, data.Cell("L7").GetDouble());
        Assert.Equal(70d, data.Cell("N7").GetDouble());
        Assert.Equal(0d, data.Cell("L8").GetDouble());
        Assert.True(data.Cell("N8").IsEmpty());
        Assert.Contains("%", data.Cell("N5").Style.NumberFormat.Format);
        Assert.True(data.Cell("M8").Style.Alignment.WrapText);
        var service = new TranslationService();
        foreach (var language in Languages)
        {
            data.Cell("B1").Value = service.GetLanguageDisplayName(language);
            var labels = service.GetReportColumnTranslations(language);
            Assert.Equal(labels["scoringThreshold"], data.Cell("N4").GetString());
            Assert.Equal(labels["scoringPassed"], data.Cell("M5").GetString());
            Assert.Equal(labels["scoringUngraded"], data.Cell("M6").GetString());
            Assert.Equal(labels["scoringFailed"], data.Cell("M7").GetString());
            Assert.Equal(labels["scoringUnknown"], data.Cell("M8").GetString());
        }
    }

    [Fact]
    public void ThePdfRendersASectionPerLanguage()
    {
        QuestPDF.Settings.License = LicenseType.Community;

        var service = new TranslationService();
        var bytes = RefTestReportPdfRenderer.Render(Rows(), Languages, logo: null, service);

        Assert.Equal("%PDF"u8.ToArray(), bytes[..4]);
        // Inspect the same QuestPDF document as vector pages, without a separate PDF reader.
        var pages = RefTestReportPdfRenderer.Compose(Rows(), Languages, logo: null, service).GenerateSvg().ToList();
        Assert.Equal(Languages.Length, pages.Count);
        for (var index = 0; index < Languages.Length; index++)
        {
            var labels = service.GetPdfReportTranslations(Languages[index]);
            var text = XDocument.Parse(pages[index]).Root!.Value;
            static string Compact(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
            foreach (var key in new[] { "scoringThreshold", "scoringPassed", "scoringFailed", "scoringUnknown", "scoringUngraded" })
                Assert.Contains(Compact(labels[key]), Compact(text));
            Assert.Contains("70%", Compact(text));
            Assert.Contains("-25", text);
        }
    }

    [Fact]
    public void ThePdfRepeatsTheThresholdHeaderWhenRowsWrapAcrossPages()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        var service = new TranslationService();
        var rows = Enumerable.Repeat(Rows()[3], 40).ToList();
        var pages = RefTestReportPdfRenderer.Compose(rows, ["en"], null, service).GenerateSvg().ToList();
        Assert.True(pages.Count > 1);
        Assert.All(pages, page => Assert.Contains("Pass mark", XDocument.Parse(page).Root!.Value));
    }
}
