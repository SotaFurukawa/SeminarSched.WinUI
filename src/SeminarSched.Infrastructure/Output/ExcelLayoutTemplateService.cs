using ClosedXML.Excel;
using SeminarSched.Application.Output;
using SeminarSched.Domain.Output;
using SeminarSched.Reporting;
using SeminarSched.Reporting.Renderers;

namespace SeminarSched.Infrastructure.Output;

/// <summary>
/// <see cref="IExcelLayoutTemplateService"/>実装。サンプルデータの構造
/// （<see cref="SampleScheduleReportFactory"/>参照）とExcelScheduleReportRenderer.
/// RenderLayoutTemplateが書き出すシートの固定レイアウトを前提に、列幅・行高さを「位置」で
/// 読み戻す。校舎側の直接編集で行・列が増減した場合でも、対象の行・列番号自体は固定（内容編集は
/// 想定していない）ため、位置指定で問題ない。
/// </summary>
public sealed class ExcelLayoutTemplateService : IExcelLayoutTemplateService
{
    // ExcelScheduleReportRenderer.RenderLayoutTemplateが作るサンプルの構造から導かれる固定位置。
    // サンプルデータ（1コマ・1開校日+直後の1休校日）を変えた場合はここも合わせて直すこと。
    private const int HandoutColumnA = 1, HandoutColumnB = 2, HandoutDayColumn = 3, HandoutTitleRow = 1;
    private const int OverviewLabelColumn = 1, OverviewDataColumn = 2, OverviewClosedColumn = 4;
    private const int OverviewStandardRow = 4, OverviewNameRow = 6, OverviewSpacerRow = 7;

    public async Task ExportLayoutTemplateAsync(string projectPath, string targetPath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        var settings = await new SqliteOutputSettingsRepository().GetAsync(projectPath, cancellationToken).ConfigureAwait(false);
        var sample = SampleScheduleReportFactory.Build();
        await Task.Run(() => new ExcelScheduleReportRenderer().RenderLayoutTemplate(sample, Path.GetFullPath(targetPath), settings.LayoutSizes, settings.MarginMm), cancellationToken).ConfigureAwait(false);
    }

    public Task<ExcelLayoutSizes> ImportLayoutTemplateAsync(string sourcePath, CancellationToken cancellationToken = default) =>
        Task.Run(() => ReadLayoutSizes(sourcePath), cancellationToken);

    private static ExcelLayoutSizes ReadLayoutSizes(string sourcePath)
    {
        using var workbook = new XLWorkbook(Path.GetFullPath(sourcePath));

        double? handoutColumnA = null, handoutColumnB = null, handoutDayColumn = null, handoutTitleRow = null;
        var handoutSheet = workbook.Worksheets.FirstOrDefault(w => w.Name == ExcelScheduleReportRenderer.LayoutTemplateHandoutSheetName);
        if (handoutSheet is not null)
        {
            handoutColumnA = ExcelLayoutSizes.SanitizePixelsOrNull(ColumnWidthToPixels(handoutSheet.Column(HandoutColumnA).Width));
            handoutColumnB = ExcelLayoutSizes.SanitizePixelsOrNull(ColumnWidthToPixels(handoutSheet.Column(HandoutColumnB).Width));
            handoutDayColumn = ExcelLayoutSizes.SanitizePixelsOrNull(ColumnWidthToPixels(handoutSheet.Column(HandoutDayColumn).Width));
            handoutTitleRow = ExcelLayoutSizes.SanitizePointsOrNull(handoutSheet.Row(HandoutTitleRow).Height);
        }

        double? overviewLabelColumn = null, overviewDataColumn = null, overviewClosedColumn = null, overviewStandardRow = null, overviewNameRow = null, overviewSpacerRow = null;
        var overviewSheet = workbook.Worksheets.FirstOrDefault(w => w.Name == ExcelScheduleReportRenderer.LayoutTemplateOverviewSheetName);
        if (overviewSheet is not null)
        {
            overviewLabelColumn = ExcelLayoutSizes.SanitizePixelsOrNull(ColumnWidthToPixels(overviewSheet.Column(OverviewLabelColumn).Width));
            overviewDataColumn = ExcelLayoutSizes.SanitizePixelsOrNull(ColumnWidthToPixels(overviewSheet.Column(OverviewDataColumn).Width));
            overviewClosedColumn = ExcelLayoutSizes.SanitizePixelsOrNull(ColumnWidthToPixels(overviewSheet.Column(OverviewClosedColumn).Width));
            overviewStandardRow = ExcelLayoutSizes.SanitizePointsOrNull(overviewSheet.Row(OverviewStandardRow).Height);
            overviewNameRow = ExcelLayoutSizes.SanitizePointsOrNull(overviewSheet.Row(OverviewNameRow).Height);
            overviewSpacerRow = ExcelLayoutSizes.SanitizePointsOrNull(overviewSheet.Row(OverviewSpacerRow).Height);
        }

        return new ExcelLayoutSizes(
            handoutColumnA, handoutColumnB, handoutDayColumn, handoutTitleRow,
            overviewLabelColumn, overviewDataColumn, overviewClosedColumn,
            overviewStandardRow, overviewNameRow, overviewSpacerRow);
    }

    // ExcelScheduleReportRenderer.PixelsToColumnWidthの逆変換（OOXML標準変換式の逆: pixels = width*7+5）。
    private static double ColumnWidthToPixels(double width) => Math.Round(width * 7.0 + 5, 2);
}
