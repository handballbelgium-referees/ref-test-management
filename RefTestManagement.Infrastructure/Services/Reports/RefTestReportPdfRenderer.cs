using System.Globalization;
using Handball.Belgium.RefTestManagement.Application.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services.Reports;

/// <summary>Renders the RefTest report PDF: one landscape section per enabled language.</summary>
internal static class RefTestReportPdfRenderer
{
    public static byte[] Render(List<RefTestReportData> refTestReportDataList, string[] enabledLanguages, byte[]? logo,
        ITranslationService translationService, DateTimeOffset reportDate) =>
        Compose(refTestReportDataList, enabledLanguages, logo, translationService, reportDate).GeneratePdf();

    internal static IDocument Compose(List<RefTestReportData> refTestReportDataList, string[] enabledLanguages,
        byte[]? logo, ITranslationService translationService, DateTimeOffset reportDate)
    {
        var local = BrusselsTime.ToLocal(reportDate);

        return Document.Create(container =>
        {
            // Generate one section per language
            foreach (var lang in enabledLanguages)
            {
                var langName = translationService.GetLanguageDisplayName(lang);
                var trans = translationService.GetPdfReportTranslations(lang);

                container.Page(page =>
                {
                    page.Size(PageSizes.A4.Landscape());
                    page.Margin(20);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(x => x.FontSize(9));

                    page.Header()
                        .Background(Colors.Red.Darken3)
                        .Border(2)
                        .BorderColor(Colors.Red.Darken4)
                        .Padding(15)
                        .Row(row =>
                        {
                            // Add logo if available
                            if (logo != null)
                            {
                                row.ConstantItem(60).AlignMiddle().Height(50).Image(logo);
                                row.ConstantItem(15); // Spacing between logo and text
                            }

                            row.RelativeItem().Column(col =>
                            {
                                col.Item().Text(trans["Report"]).FontSize(24).FontColor(Colors.White).Bold();
                                col.Item().Text($"{langName} {trans["Version"]}").FontSize(10).FontColor(Colors.White)
                                    .Light();
                            });

                            row.ConstantItem(120).AlignRight().Column(col =>
                            {
                                col.Item().Text(local.ToString("dd-MM-yyyy", CultureInfo.InvariantCulture)).FontSize(10).FontColor(Colors.White);
                                col.Item().Text(local.ToString("HH:mm:ss", CultureInfo.InvariantCulture)).FontSize(9).FontColor(Colors.White).Light();
                            });
                        });

                    page.Content()
                        .PaddingVertical(10)
                        .Column(column =>
                        {
                            // Summary info box
                            column.Item().Background(Colors.Blue.Lighten4).Padding(8).Row(row =>
                            {
                                row.RelativeItem().Text(text =>
                                {
                                    text.DefaultTextStyle(x => x.FontSize(9));
                                    text.Span($"{trans["Generated"]}: ").SemiBold();
                                    text.Span(BrusselsTime.Format(local, CultureInfo.InvariantCulture, "dd-MM-yyyy HH:mm:ss"));
                                });

                                row.RelativeItem().AlignRight().Text(text =>
                                {
                                    text.DefaultTextStyle(x => x.FontSize(9));
                                    text.Span($"{trans["Total RefTests"]}: ").SemiBold();
                                    text.Span(refTestReportDataList.Count.ToString()).FontColor(Colors.Blue.Darken2);
                                });
                            });

                            column.Item().PaddingTop(10);

                            column.Item().Table(table =>
                            {
                                // One table cell per visual row keeps a wrapped verdict with its attempt
                                // across page breaks. The same widths apply to the repeating header.
                                table.ColumnsDefinition(columns => columns.RelativeColumn());
                                float[] widths = [76, 63, 63, 68, 68, 50, 45, 34, 34, 34, 34, 56, 110, 56];
                                table.Header(header => RenderRow(header.Cell().Background(Colors.Grey.Lighten2),
                                [
                                    trans["Title"], trans["First Name"], trans["Last Name"], trans["Started At"],
                                    trans["Completed At"], trans["Duration"], trans["Language"], trans["Q Score"],
                                    trans["Q Total"], trans["A Score"], trans["A Total"], trans["Percentage"],
                                    trans["scoringOutcome"], trans["scoringThreshold"]
                                ], true));

                                void RenderRow(IContainer cell, string[] values, bool heading = false)
                                {
                                    cell.PreventPageBreak().Row(row =>
                                    {
                                        for (var index = 0; index < widths.Length; index++)
                                        {
                                            var item = row.RelativeItem(widths[index]).Padding(3);
                                            var text = (index < 3 ? item.AlignLeft() : item.AlignCenter())
                                                .Text(values[index]).FontSize(8);
                                            if (heading)
                                                text.Bold();
                                        }
                                    });
                                }

                                // Data rows
                                foreach (var refTestReportData in refTestReportDataList)
                                {
                                    var startedAt = FormatDate(refTestReportData.StartedAt);
                                    var completedAt = FormatDate(refTestReportData.CompletedAt);
                                    var durationText = refTestReportData.Duration.HasValue
                                        ? $"{(int)refTestReportData.Duration.Value.TotalHours:D2}:{refTestReportData.Duration.Value.Minutes:D2}:{refTestReportData.Duration.Value.Seconds:D2}"
                                        : "-";

                                    RenderRow(table.Cell().BorderBottom(1).BorderColor(Colors.Grey.Lighten2),
                                    [
                                        refTestReportData.TitleName, refTestReportData.FirstName, refTestReportData.LastName,
                                        startedAt, completedAt, durationText,
                                        refTestReportData.Language?.ToUpperInvariant() ?? "-",
                                        refTestReportData.QuestionScore?.ToString() ?? "-",
                                        refTestReportData.QuestionTotal.ToString(),
                                        refTestReportData.AnswerScore?.ToString() ?? "-",
                                        refTestReportData.AnswerTotal?.ToString() ?? "-",
                                        refTestReportData.Percentage is double grade ? ParticipantResultText.Percentage(grade, lang) : "-",
                                        trans[refTestReportData.VerdictKey],
                                        refTestReportData.PassingPercentage is int threshold ? $"{threshold} %" : "-"
                                    ]);
                                }
                            });
                        });

                    page.Footer()
                        .BorderTop(1)
                        .BorderColor(Colors.Grey.Lighten2)
                        .PaddingTop(10)
                        .Row(row =>
                        {
                            row.RelativeItem().AlignLeft().Text("Referees Handball Belgium").FontSize(8)
                                .FontColor(Colors.Grey.Darken1);
                            row.RelativeItem().AlignCenter().Text(text =>
                            {
                                text.DefaultTextStyle(x => x.FontSize(8).FontColor(Colors.Grey.Darken1));
                                text.Span($"{trans["Page"]} ");
                                text.CurrentPageNumber();
                                text.Span($" {trans["of"]} ");
                                text.TotalPages();
                                text.Span($" ({langName})");
                            });
                            row.RelativeItem().AlignRight().Text(langName).FontSize(8).FontColor(Colors.Grey.Darken1);
                        });
                });
            }
        });
    }

    private static string FormatDate(DateTime? utc) => utc is { } value
        ? BrusselsTime.ToLocal(value).ToString("dd-MM-yyyy HH:mm zzz", CultureInfo.InvariantCulture)
        : "-";
}
