using SeminarSched.Reporting.Models;

namespace SeminarSched.Reporting;

/// <summary>
/// 「デフォルトレイアウトをダウンロード→編集→再取込み方式」（レイアウトサイズのテンプレート、
/// ユーザー要望）と、出力実行前の「プレビュー」（ユーザー要望「出力（Excel/PDF生成）の実行前に
/// 確認」、架空のサンプルデータでよい＝「プレビューは例でOK」）の両方が、実プロジェクトのデータに
/// 依存せず常に同じ構造のScheduleReportを必要とするため、ここへ一元化する。
///
/// 構造は意図的に次の形に固定している（ExcelLayoutTemplateService側が列・行の役割を「位置」で
/// 読み戻すための前提でもあるため、変更する場合は読み戻し側も合わせて直すこと）。
/// ・開校日が1日（講師1名・生徒1名・コマ1つの授業1件）→直後に、期間内だが開校日ではない1日
///   （休校日列）が続く。全体時間割の集約シートで「出勤講師の列」と「休校日の列」が両方、
///   かつ1種類ずつだけ現れるようにするため。
/// ・コマは1つだけ→全体時間割の「コマブロック」（5行）が1個だけになり、生徒氏名行・空白行の
///   位置が一意に決まる。
/// </summary>
public static class SampleScheduleReportFactory
{
    private static readonly DateOnly OpenDay = new(2027, 1, 4); // 月曜日
    private static readonly DateOnly ClosedDay = new(2027, 1, 5); // 翌火曜日、期間内だが休校日

    public static ScheduleReport Build()
    {
        var slot = new SlotDefinition("サンプル 09:00-10:00", "A", "09:00", "10:00");
        var row = new ScheduleReportRow(
            OpenDay.ToString("yyyy-MM-dd"), slot.Label,
            Student: "サンプル生徒", StudentGrade: "中1",
            Subject: "サンプル科目", SubjectShortName: "数",
            Teacher: "サンプル講師",
            IsLocked: false, IsRegularTeacher: true, OneToOneRequired: false, IsManual: false,
            AcademicTestResponse: "");

        return new ScheduleReport(
            ProjectTitle: "レイアウト確認用サンプル",
            AcademicYear: OpenDay.Year,
            SeasonName: "サンプル",
            GeneratedAtText: "",
            StartDate: OpenDay,
            EndDate: ClosedDay,
            OpenDates: [OpenDay],
            SlotDefinitions: [slot],
            Rows: [row],
            UnassignedRequests: [],
            AbsentStudents: [],
            Warnings: [],
            TeacherUnavailabilities: [],
            GroupLessonAttendances: [],
            GroupLessonTeacherAttendances: []);
    }
}
