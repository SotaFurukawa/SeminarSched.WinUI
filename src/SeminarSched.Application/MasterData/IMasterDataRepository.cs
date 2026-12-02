using SeminarSched.Domain.MasterData;

namespace SeminarSched.Application.MasterData;

public interface IMasterDataRepository
{
    Task<IReadOnlyList<Student>> GetStudentsAsync(string projectPath, bool includeInactive = true, CancellationToken cancellationToken = default);
    Task<Student> SaveStudentAsync(string projectPath, Student student, CancellationToken cancellationToken = default);
    Task DeleteStudentAsync(string projectPath, long studentId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Teacher>> GetTeachersAsync(string projectPath, bool includeInactive = true, CancellationToken cancellationToken = default);
    Task<Teacher> SaveTeacherAsync(string projectPath, Teacher teacher, CancellationToken cancellationToken = default);
    Task DeleteTeacherAsync(string projectPath, long teacherId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<Subject>> GetSubjectsAsync(string projectPath, bool includeInactive = true, CancellationToken cancellationToken = default);
    Task<Subject> SaveSubjectAsync(string projectPath, Subject subject, CancellationToken cancellationToken = default);
    Task SaveQualificationAsync(string projectPath, TeacherQualification qualification, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<TeacherQualification>> GetQualificationsAsync(string projectPath, CancellationToken cancellationToken = default);
    Task SaveRegularLessonAsync(string projectPath, RegularLessonProfile profile, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RegularLessonProfile>> GetRegularLessonsAsync(string projectPath, CancellationToken cancellationToken = default);
    Task SaveLessonRequestAsync(string projectPath, LessonRequest request, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<LessonRequest>> GetLessonRequestsAsync(string projectPath, CancellationToken cancellationToken = default);
    Task DeleteLessonRequestAsync(string projectPath, long studentId, long subjectId, CancellationToken cancellationToken = default);

    /// <summary>
    /// ユーザー要望「受講希望にまだない生徒を新規で追加する場合、出欠を編集しなければ時間割に
    /// 配置されないという警告を出してほしい。毎回は煩わしいので『しばらく表示しない』を付けて
    /// 1週間後にまた出す」への対応。nullまたは現在時刻より過去なら警告を表示するべき状態。
    /// </summary>
    Task<DateTimeOffset?> GetNewLessonRequestWarningSnoozedUntilAsync(string projectPath, CancellationToken cancellationToken = default);
    Task SetNewLessonRequestWarningSnoozedUntilAsync(string projectPath, DateTimeOffset snoozedUntilUtc, CancellationToken cancellationToken = default);
}
