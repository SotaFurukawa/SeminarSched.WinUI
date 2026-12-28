using SeminarSched.Application.Output;
using SeminarSched.Reporting;
using SeminarSched.Reporting.Renderers;

namespace SeminarSched.Infrastructure.Output;

/// <summary>
/// <see cref="IOutputPreviewService"/>実装。ExcelScheduleReportRenderer/PdfScheduleReportRendererの
/// RenderLayoutTemplate（「デフォルトレイアウトをダウンロード→編集→再取込み方式」のために作った、
/// サンプルデータから生徒配布ページ1件・全体時間割1件をまとめる描画）をそのまま再利用し、
/// プロジェクトの現在のOutputSettingsを反映した見本xlsx/pdfをtargetDirectoryへ書き出す。
/// 実データに依存しないため、自動作成を一度も実行していないプロジェクトでも使える。
/// </summary>
public sealed class OutputPreviewService : IOutputPreviewService
{
    public async Task<OutputPreviewResult> GeneratePreviewAsync(string projectPath, string targetDirectory, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(targetDirectory);
        var settings = await new SqliteOutputSettingsRepository().GetAsync(projectPath, cancellationToken).ConfigureAwait(false);
        var sample = SampleScheduleReportFactory.Build();

        var excelPath = Path.Combine(targetDirectory, "出力プレビュー.xlsx");
        var pdfPath = Path.Combine(targetDirectory, "出力プレビュー.pdf");
        var excel = new ExcelScheduleReportRenderer();
        var pdf = new PdfScheduleReportRenderer();
        await Task.Run(() => excel.RenderLayoutTemplate(sample, excelPath, settings.LayoutSizes, settings.MarginMm), cancellationToken).ConfigureAwait(false);
        await Task.Run(() => pdf.RenderLayoutTemplate(sample, pdfPath, settings), cancellationToken).ConfigureAwait(false);
        return new OutputPreviewResult(excelPath, pdfPath);
    }
}
