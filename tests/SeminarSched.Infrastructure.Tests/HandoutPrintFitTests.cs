using ClosedXML.Excel;
using SeminarSched.Reporting.Layout;
using SeminarSched.Reporting.Models;
using SeminarSched.Reporting.Renderers;

namespace SeminarSched.Infrastructure.Tests;

/// <summary>
/// v1.18.0 ユーザー要望「授業日が3週間ある場合と5週間ある場合では、印刷するときに高さが異なる。
/// 授業のマス目や空白行などの高さを調節して、ちょうど収まるようにしてほしい」の検証。
/// 生徒名・講師名はすべて架空。
/// </summary>
public sealed class HandoutPrintFitTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SeminarSched.Tests", Guid.NewGuid().ToString("N"));

    public HandoutPrintFitTests() => Directory.CreateDirectory(_directory);

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, recursive: true);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(5)]
    public void StudentHandoutPage_FillsOneA4PortraitPage_RegardlessOfWeekCount(int weeks)
    {
        var sheet = RenderHandoutSheet(weeks, out var workbook);
        using (workbook)
        {
            var printable = PrintFitCalculator.A4PortraitPrintableHeightPoints(8);
            var total = TotalHeight(sheet);

            Assert.True(total <= printable + 0.01, $"{weeks}週: 合計{total}pt が印刷可能な高さ{printable}ptを超えています");
            Assert.True(total >= printable * 0.97, $"{weeks}週: 合計{total}pt が印刷可能な高さ{printable}ptに対して余りすぎています");
            Assert.Equal(XLPaperSize.A4Paper, sheet.PageSetup.PaperSize);
            Assert.Equal(XLPageOrientation.Portrait, sheet.PageSetup.PageOrientation);
            Assert.Equal(1, sheet.PageSetup.PagesWide);
            Assert.Equal(1, sheet.PageSetup.PagesTall);
        }
    }

    [Fact]
    public void LessonCells_AreTallerWhenThereAreFewerWeeks()
    {
        var threeWeekSheet = RenderHandoutSheet(3, out var threeWeekBook);
        var fiveWeekSheet = RenderHandoutSheet(5, out var fiveWeekBook);
        using (threeWeekBook)
        using (fiveWeekBook)
        {
            // 7行目=最初の週の月見出し、8=曜日、9=日、10=最初のコマ（授業のマス目）。
            Assert.True(threeWeekSheet.Row(10).Height > fiveWeekSheet.Row(10).Height);
            // 1行目（タイトル）はどちらも固定の50pt。
            Assert.Equal(50, threeWeekSheet.Row(1).Height);
            Assert.Equal(50, fiveWeekSheet.Row(1).Height);
        }
    }

    [Fact]
    public void Fit_ClampsToMinimumAndMaximum()
    {
        var rows = new[] { new FlexibleRowHeight(20, 10, 30), FlexibleRowHeight.Fixed(50) };

        Assert.Equal(new double[] { 30, 50 }, PrintFitCalculator.Fit(rows, 1000));
        Assert.Equal(new double[] { 10, 50 }, PrintFitCalculator.Fit(rows, 10));
        var fitted = PrintFitCalculator.Fit(rows, 75);
        Assert.Equal(50, fitted[1]);
        Assert.InRange(fitted[0], 24, 25);
        Assert.True(fitted.Sum() <= 75);
    }

    private IXLWorksheet RenderHandoutSheet(int weeks, out XLWorkbook workbook)
    {
        var report = BuildReport(weeks);
        var path = Path.Combine(_directory, $"handout-{weeks}-{Guid.NewGuid():N}.xlsx");
        new ExcelScheduleReportRenderer().RenderStudentHandouts(report, path, marginMm: 8);
        workbook = new XLWorkbook(path);
        return workbook.Worksheets.First(w => w.Name.Contains("テスト生徒", StringComparison.Ordinal));
    }

    private static double TotalHeight(IXLWorksheet sheet)
    {
        var lastRow = sheet.LastRowUsed()!.RowNumber();
        return Enumerable.Range(1, lastRow).Sum(r => sheet.Row(r).Height);
    }

    // 日曜始まりのweeks週ぶん（月〜土が開校日）、コマ5つ。生徒1名が毎週1回だけ受講する。
    private static ScheduleReport BuildReport(int weeks)
    {
        var start = new DateOnly(2027, 7, 4); // 日曜日
        var end = start.AddDays((weeks * 7) - 1);
        var openDates = Enumerable.Range(0, weeks * 7).Select(start.AddDays).Where(d => d.DayOfWeek != DayOfWeek.Sunday).ToArray();
        var slots = Enumerable.Range(0, 5)
            .Select(i => new SlotDefinition($"コマ{i}", ((char)('A' + i)).ToString(), $"{13 + i:00}:00", $"{14 + i:00}:00"))
            .ToArray();
        var rows = Enumerable.Range(0, weeks)
            .Select(w => new ScheduleReportRow(
                start.AddDays((w * 7) + 1).ToString("yyyy-MM-dd"), slots[0].Label,
                Student: "テスト生徒", StudentGrade: "中2", Subject: "テスト科目", SubjectShortName: "数",
                Teacher: "テスト講師", IsLocked: false, IsRegularTeacher: true, OneToOneRequired: false, IsManual: false,
                AcademicTestResponse: ""))
            .ToArray();
        return new ScheduleReport("テスト", 2027, "夏期講習", "", start, end, openDates, slots, rows, [], [], [], [], [], []);
    }
}
