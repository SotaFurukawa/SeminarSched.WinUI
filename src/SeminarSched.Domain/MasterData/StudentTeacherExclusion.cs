namespace SeminarSched.Domain.MasterData;

// ユーザー要望「生徒と講師の組み合わせで、絶対に同じ授業を組んではいけない『NGペア』を設定したい」
// への対応。TeacherQualification（指導可能科目＝生徒に無関係な講師単位の制約）とは異なり、
// 特定の生徒と特定の講師の組み合わせそのものを禁止するハード制約（優先度・ソフト警告ではなく、
// 自動作成の候補にも手動配置にも絶対に出してはならない）。SqliteScheduleRunService.BuildProblemAsync
// （候補生成時点でのフィルタ）・SqliteFixedLessonService（手動配置のRED判定）・
// ScheduleSolutionValidator/SqliteScheduleRunService.ValidateDatabaseAsync（保存前の独立検証、
// 防御的二重チェック）の3か所すべてで同じ組み合わせを参照する。
public sealed record StudentTeacherExclusion(long Id, long StudentId, long TeacherId, string Note = "")
{
    public StudentTeacherExclusion Normalize()
    {
        if (Id < 0) throw new ArgumentOutOfRangeException(nameof(Id));
        if (StudentId <= 0) throw new ArgumentOutOfRangeException(nameof(StudentId));
        if (TeacherId <= 0) throw new ArgumentOutOfRangeException(nameof(TeacherId));
        return this with { Note = Note?.Trim() ?? "" };
    }
}
