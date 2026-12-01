namespace SeminarSched.Application.Importing;

public enum CourseSurveyIssueSeverity { Error, Warning }

public sealed record CourseSurveyIssue(CourseSurveyIssueSeverity Severity, string Source, int Row, string PersonName, string Message, string Resolution);

public sealed record CourseSurveyPreview(
    string StudentPath,
    string TeacherPath,
    string StudentSha256,
    string TeacherSha256,
    int StudentCount,
    int TeacherCount,
    int RequestCount,
    IReadOnlyList<CourseSurveyIssue> Issues)
{
    public bool HasErrors => Issues.Any(issue => issue.Severity == CourseSurveyIssueSeverity.Error);
}

public sealed record CourseSurveyApplyResult(int Students, int Teachers, int LessonRequests, int TrialStudents, int WarningCount, int SkippedAlreadyScheduled = 0);

/// <summary>
/// Googleフォームが生成した生の回答CSV/XLSX（質問文そのままの列名、日付ごとに分かれた
/// 受講不可日時列、教科ごとに分かれた受講教科・受講回数・学校区分列）を2ファイルまとめて
/// 検証・反映する。生徒・講師ごとに受講希望・可用性を全置換する。
/// </summary>
public interface ICourseSurveyImportService
{
    Task<CourseSurveyPreview> PreviewAsync(string projectPath, string studentPath, string teacherPath, CancellationToken cancellationToken = default);
    Task<CourseSurveyApplyResult> ApplyAsync(string projectPath, CourseSurveyPreview preview, CancellationToken cancellationToken = default);

    /// <summary>
    /// ユーザー要望「体験生は今回限りの生徒なので、できれば基本情報に入れたくない」への対応。
    /// アンケート回答が基本情報に一致しない場合の自動登録と同じ仕組み（TRIAL-連番の外部ID）で、
    /// 口頭などで聞いた体験生を手動で登録する。共通の基本情報（共通名簿）へは一切反映されず、
    /// このプロジェクトのファイルだけに追加される。
    /// </summary>
    Task<long> AddTrialStudentAsync(string projectPath, string familyName, string givenName, string grade, CancellationToken cancellationToken = default);
}
