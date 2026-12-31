using System.Xml.Linq;
using ClosedXML.Excel;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Services.Reports;
using Microsoft.Extensions.Logging.Abstractions;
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
    private static readonly DateTimeOffset ReportDate = new(2026, 12, 31, 23, 30, 0, TimeSpan.Zero);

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

    [Theory]
    [InlineData(ReportFormats.None)]
    [InlineData((ReportFormats)4)]
    [InlineData((ReportFormats)5)]
    public async Task EmptyOrUnknownFormatSetsStopBeforeRendering(ReportFormats formats)
    {
        var service = new RefTestReportService(NullLogger<RefTestReportService>.Instance,
            null!, LanguageConfiguration.CreateDefault(), null!, new TranslationService());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("formats", () => service.SendReportAsync(
            Rows(), ["staff@example.invalid"], ReportDate.UtcDateTime,
            TestContext.Current.CancellationToken, static _ => Task.FromResult(true), formats));
    }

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

        var service = new TranslationService();
        var bytes = RefTestReportPdfRenderer.Render(Rows(), Languages, logo: null, service, ReportDate);

        Assert.Equal("%PDF"u8.ToArray(), bytes[..4]);
        // Inspect the same QuestPDF document as vector pages, without a separate PDF reader.
        var pages = RefTestReportPdfRenderer.Compose(Rows(), Languages, logo: null, service, ReportDate).GenerateSvg().ToList();
        Assert.Equal(Languages.Length, pages.Count);
        for (var index = 0; index < Languages.Length; index++)
        {
            var labels = service.GetPdfReportTranslations(Languages[index]);
            var text = XDocument.Parse(pages[index]).Root!.Value;
            static string Compact(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c)));
            // Generation crosses the Brussels year boundary. The sitting itself was in summer time.
            Assert.Contains("01-01-202700:30:00Europe/Brussels(UTC+01:00)", Compact(text));
            Assert.Contains("01-10-202611:00+02:00", Compact(text));
            Assert.Contains("01-10-202611:25+02:00", Compact(text));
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
        var pages = RefTestReportPdfRenderer.Compose(rows, ["en"], null, service, ReportDate).GenerateSvg().ToList();
        Assert.True(pages.Count > 1);
        Assert.All(pages, page => Assert.Contains("Pass mark", XDocument.Parse(page).Root!.Value));
    }
}
