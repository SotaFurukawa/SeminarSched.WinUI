using ClosedXML.Excel;
using SeminarSched.Domain.CourseSettings;
using SeminarSched.Domain.MasterData;
using SeminarSched.Domain.Output;
using SeminarSched.Domain.Projects;
using SeminarSched.Infrastructure.CourseSettings;
using SeminarSched.Infrastructure.MasterData;
using SeminarSched.Infrastructure.Output;
using SeminarSched.Infrastructure.Projects;
using SeminarSched.Reporting.Renderers;

namespace SeminarSched.Infrastructure.Tests;

/// <summary>
/// ユーザー要望「デフォルトレイアウトをダウンロード→編集→再取込み方式」の検証。列幅・行高さだけが
/// 対象で、配置・内容・色は対象外（ExcelLayoutSizesのコメント参照）。
/// </summary>
public sealed class ExcelLayoutTemplateServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SeminarSched.Tests", Guid.NewGuid().ToString("N"));

    private async Task<string> CreateProjectWithOneAssignmentAsync(string fileName)
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, fileName);
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 20)));
        var m = new SqliteMasterDataRepository();
        var student = await m.SaveStudentAsync(path, new Student(0, "S-001", "架空", "生徒", "中2"));
        var teacher = await m.SaveTeacherAsync(path, new Teacher(0, "T-001", "架空", "講師"));
        var subject = await m.SaveSubjectAsync(path, new Subject(0, "MATH", "数学", "数", "中学", 1));
        var course = new SqliteCourseSettingsRepository();
        var slot = await course.SaveTimeSlotAsync(path, new TimeSlot(0, "1", "1限", new TimeOnly(9, 0), new TimeOnly(10, 0), 1));
        await course.SaveCourseDayAsync(path, new CourseDay(new DateOnly(2026, 7, 20), true, "", [slot.Id]));
        await using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False");
        await c.OpenAsync(); await using var q = c.CreateCommand();
        q.CommandText = $"INSERT INTO LessonRequest(Id,ProjectId,StudentId,SubjectId,RequiredSessions) VALUES(1,1,{student.Id},{subject.Id},1);INSERT INTO Assignment(Id,LessonRequestId,TeacherId,OpenDateId,TimeSlotId,IsLocked,Source) SELECT 1,1,{teacher.Id},d.Id,{slot.Id},0,'test' FROM OpenDate d LIMIT 1;";
        await q.ExecuteNonQueryAsync();
        return path;
    }

    [Fact]
    public async Task ExportLayoutTemplateAsync_ProducesTheTwoFixedSampleSheets()
    {
        var path = await CreateProjectWithOneAssignmentAsync("project.jukuschedule");
        var templatePath = Path.Combine(_directory, "layout-template.xlsx");

        await new ExcelLayoutTemplateService().ExportLayoutTemplateAsync(path, templatePath);

        using var workbook = new XLWorkbook(templatePath);
        Assert.True(workbook.Worksheets.Contains(ExcelScheduleReportRenderer.LayoutTemplateHandoutSheetName));
        Assert.True(workbook.Worksheets.Contains(ExcelScheduleReportRenderer.LayoutTemplateOverviewSheetName));
    }

    [Fact]
    public async Task ExportThenImport_UnmodifiedTemplate_DoesNotChangeSubsequentRenderedColumnWidthsOrRowHeights()
    {
        // ユーザー要望の「デフォルトレイアウトをダウンロード→編集→再取込み方式」は、何も編集せずに
        // 再取込みした場合に出力の見た目が変わってしまっては意味がない（「元に戻ってしまう」問題の
        // 裏返しとして、カスタマイズしていないのに別の値へドリフトしても困る）。列幅はpx⇔Excel列幅
        // 単位の変換が非可逆（丸め誤差が生じる）ため、取込んだ値をそのまま数値比較するのではなく、
        // 「取込んだ値を使って出力した結果」と「一切カスタマイズせずに出力した結果」が実際に同じ
        // 列幅・行高さになることを確認する（変換の丸め誤差が実際の出力へ影響しないことの証明）。
        var path = await CreateProjectWithOneAssignmentAsync("project.jukuschedule");
        var service = new ExcelLayoutTemplateService();
        var templatePath = Path.Combine(_directory, "layout-template.xlsx");
        await service.ExportLayoutTemplateAsync(path, templatePath);
        var importedSizes = await service.ImportLayoutTemplateAsync(templatePath);

        var repository = new SqliteOutputSettingsRepository();
        await repository.SaveAsync(path, new OutputSettings(layoutSizes: importedSizes));
        var resultWithImported = await new SqliteOutputPackageService().GenerateAsync(path, Path.Combine(_directory, "with-imported"));

        await repository.SaveAsync(path, OutputSettings.Default);
        var resultDefault = await new SqliteOutputPackageService().GenerateAsync(path, Path.Combine(_directory, "default"));

        using var handoutImported = new XLWorkbook(resultWithImported.StudentHandoutsExcelPath);
        using var handoutDefault = new XLWorkbook(resultDefault.StudentHandoutsExcelPath);
        var sheetImported = handoutImported.Worksheet("中2_架空 生徒");
        var sheetDefault = handoutDefault.Worksheet("中2_架空 生徒");
        for (var column = 1; column <= 9; column++)
            Assert.Equal(sheetDefault.Column(column).Width, sheetImported.Column(column).Width, 2);
        Assert.Equal(sheetDefault.Row(1).Height, sheetImported.Row(1).Height, 2);

        using var overallImported = new XLWorkbook(resultWithImported.OverallExcelPath);
        using var overallDefault = new XLWorkbook(resultDefault.OverallExcelPath);
        var overviewImported = overallImported.Worksheet(ExcelScheduleReportRenderer.OverviewConsolidatedSheetName);
        var overviewDefault = overallDefault.Worksheet(ExcelScheduleReportRenderer.OverviewConsolidatedSheetName);
        for (var column = 1; column <= 3; column++)
            Assert.Equal(overviewDefault.Column(column).Width, overviewImported.Column(column).Width, 2);
        for (var row = 2; row <= 7; row++)
            Assert.Equal(overviewDefault.Row(row).Height, overviewImported.Row(row).Height, 2);
    }

    [Fact]
    public async Task ImportLayoutTemplateAsync_ReadsBackDeliberatelyEditedColumnWidthsAndRowHeights()
    {
        var path = await CreateProjectWithOneAssignmentAsync("project.jukuschedule");
        var service = new ExcelLayoutTemplateService();
        var templatePath = Path.Combine(_directory, "layout-template.xlsx");
        await service.ExportLayoutTemplateAsync(path, templatePath);

        // 校舎側が列幅・行高さだけをExcel上で直接編集して保存する操作を模擬する。
        using (var workbook = new XLWorkbook(templatePath))
        {
            var handoutSheet = workbook.Worksheet(ExcelScheduleReportRenderer.LayoutTemplateHandoutSheetName);
            handoutSheet.Column(1).Width = 20; // 任意の新しい幅（Excel列幅単位）
            handoutSheet.Row(1).Height = 80;
            var overviewSheet = workbook.Worksheet(ExcelScheduleReportRenderer.LayoutTemplateOverviewSheetName);
            overviewSheet.Column(2).Width = 10;
            overviewSheet.Row(6).Height = 100;
            workbook.Save();
        }

        var sizes = await service.ImportLayoutTemplateAsync(templatePath);

        // Column(1).Width=20（Excel列幅単位）→ px変換(20*7+5=145px)→ 戻す変換((145-5)/7=20)で、
        // この往復（ちょうど割り切れる値を選んでいる）には丸め誤差が出ない。
        Assert.Equal(145, sizes.HandoutColumnAWidthPx);
        Assert.Equal(80, sizes.HandoutTitleRowHeight);
        Assert.Equal(75, sizes.OverviewDataColumnWidthPx);
        Assert.Equal(100, sizes.OverviewNameRowHeight);
    }

    [Fact]
    public async Task ImportedEditedLayout_ChangesSubsequentRenderedOutput()
    {
        var path = await CreateProjectWithOneAssignmentAsync("project.jukuschedule");
        var service = new ExcelLayoutTemplateService();
        var templatePath = Path.Combine(_directory, "layout-template.xlsx");
        await service.ExportLayoutTemplateAsync(path, templatePath);

        using (var workbook = new XLWorkbook(templatePath))
        {
            workbook.Worksheet(ExcelScheduleReportRenderer.LayoutTemplateHandoutSheetName).Column(1).Width = 20;
            workbook.Worksheet(ExcelScheduleReportRenderer.LayoutTemplateHandoutSheetName).Row(1).Height = 80;
            workbook.Worksheet(ExcelScheduleReportRenderer.LayoutTemplateOverviewSheetName).Column(2).Width = 10;
            workbook.Worksheet(ExcelScheduleReportRenderer.LayoutTemplateOverviewSheetName).Row(6).Height = 100;
            workbook.Save();
        }
        var sizes = await service.ImportLayoutTemplateAsync(templatePath);
        await new SqliteOutputSettingsRepository().SaveAsync(path, new OutputSettings(layoutSizes: sizes));

        var result = await new SqliteOutputPackageService().GenerateAsync(path, _directory);

        using var handout = new XLWorkbook(result.StudentHandoutsExcelPath);
        var handoutSheet = handout.Worksheet("中2_架空 生徒");
        Assert.Equal(20, handoutSheet.Column(1).Width, 2);
        Assert.Equal(80, handoutSheet.Row(1).Height, 2);

        using var overall = new XLWorkbook(result.OverallExcelPath);
        var overviewSheet = overall.Worksheet(ExcelScheduleReportRenderer.OverviewConsolidatedSheetName);
        Assert.Equal(10, overviewSheet.Column(2).Width, 2);
        // 対象プロジェクトは開校日1日・コマ1つなので、集約シートでも週block1個分の構造は
        // レイアウトテンプレートのサンプルと同じ相対位置（startRow=1、生徒氏名行=6行目）になる。
        Assert.Equal(100, overviewSheet.Row(6).Height, 2);
    }

    [Fact]
    public async Task ImportLayoutTemplateAsync_WithoutExpectedSheets_FallsBackToAllDefaultsInsteadOfThrowing()
    {
        Directory.CreateDirectory(_directory);
        var brokenPath = Path.Combine(_directory, "not-a-template.xlsx");
        using (var workbook = new XLWorkbook())
        {
            workbook.AddWorksheet("無関係なシート");
            workbook.SaveAs(brokenPath);
        }

        var sizes = await new ExcelLayoutTemplateService().ImportLayoutTemplateAsync(brokenPath);

        Assert.Null(sizes.HandoutColumnAWidthPx);
        Assert.Null(sizes.OverviewNameRowHeight);
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }
}
