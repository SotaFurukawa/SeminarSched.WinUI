using ClosedXML.Excel;
using SeminarSched.Domain.Projects;
using SeminarSched.Infrastructure.Output;
using SeminarSched.Infrastructure.Projects;
using SeminarSched.Reporting.Renderers;

namespace SeminarSched.Infrastructure.Tests;

/// <summary>
/// ユーザー要望「出力（Excel/PDF生成）の実行前に確認」への対応。「プレビューは例でOK」の方針どおり、
/// 実データ（生徒・講師・配置が一件も無い＝自動作成を一度も実行していないプロジェクト）でも
/// サンプルデータで見本を生成できることを確認する。
/// </summary>
public sealed class OutputPreviewServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SeminarSched.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task GeneratePreviewAsync_ProjectWithNoStudentsTeachersOrAssignments_StillProducesNonTrivialExcelAndPdf()
    {
        Directory.CreateDirectory(_directory);
        var projectPath = Path.Combine(_directory, "empty-project.jukuschedule");
        // プロジェクト定義だけを作成し、生徒・講師・コース設定・配置は一切登録しない
        // （自動作成を一度も実行していない状態を模擬する）。
        await new SqliteProjectRepository().CreateAsync(projectPath, CourseProjectDefinition.Create(2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 20)));
        var targetDirectory = Path.Combine(_directory, "preview");

        var result = await new OutputPreviewService().GeneratePreviewAsync(projectPath, targetDirectory);

        Assert.True(File.Exists(result.ExcelPath));
        Assert.True(File.Exists(result.PdfPath));
        Assert.True(new FileInfo(result.ExcelPath).Length > 500, "プレビューxlsxは空でない実体のある帳票であるべき。");

        using var workbook = new XLWorkbook(result.ExcelPath);
        Assert.True(workbook.Worksheets.Contains(ExcelScheduleReportRenderer.LayoutTemplateHandoutSheetName));
        Assert.True(workbook.Worksheets.Contains(ExcelScheduleReportRenderer.LayoutTemplateOverviewSheetName));

        var pdfBytes = await File.ReadAllBytesAsync(result.PdfPath);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdfBytes, 0, 4));
    }

    [Fact]
    public async Task GeneratePreviewAsync_CalledTwice_OverwritesThePreviousPreviewInPlaceInsteadOfAccumulatingFiles()
    {
        // WorkspacePaths.Previewの運用方針（毎回同じ場所へ上書きする使い捨てフォルダー）に合わせ、
        // サービス自身も同じtargetDirectory・同じファイル名で複数回呼んでも問題なく上書きできること
        // （ファイルロック等で失敗しないこと）を確認する。
        Directory.CreateDirectory(_directory);
        var projectPath = Path.Combine(_directory, "project.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(projectPath, CourseProjectDefinition.Create(2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 20)));
        var targetDirectory = Path.Combine(_directory, "preview");
        var service = new OutputPreviewService();

        var first = await service.GeneratePreviewAsync(projectPath, targetDirectory);
        var second = await service.GeneratePreviewAsync(projectPath, targetDirectory);

        Assert.Equal(first.ExcelPath, second.ExcelPath);
        Assert.Equal(first.PdfPath, second.PdfPath);
        Assert.True(File.Exists(second.ExcelPath));
        Assert.True(File.Exists(second.PdfPath));
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
