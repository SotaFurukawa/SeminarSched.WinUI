namespace SeminarSched.Domain.MasterData;

public sealed record RegularLessonProfile
{
    public RegularLessonProfile(long id, long studentId, long subjectId, long? regularTeacherId,
        int regularTeacherPriority = 3, bool oneToOneRequired = false, string note = "",
        long? preferredBackupTeacher1Id = null, long? preferredBackupTeacher2Id = null)
    {
        if (id < 0) throw new ArgumentOutOfRangeException(nameof(id));
        if (studentId <= 0) throw new ArgumentOutOfRangeException(nameof(studentId));
        if (subjectId <= 0) throw new ArgumentOutOfRangeException(nameof(subjectId));
        if (regularTeacherId <= 0) regularTeacherId = null;
        if (regularTeacherPriority is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(regularTeacherPriority));
        if (preferredBackupTeacher1Id <= 0) preferredBackupTeacher1Id = null;
        if (preferredBackupTeacher2Id <= 0) preferredBackupTeacher2Id = null;
        Id = id; StudentId = studentId; SubjectId = subjectId; RegularTeacherId = regularTeacherId;
        RegularTeacherPriority = regularTeacherPriority; OneToOneRequired = oneToOneRequired; Note = note?.Trim() ?? "";
        PreferredBackupTeacher1Id = preferredBackupTeacher1Id; PreferredBackupTeacher2Id = preferredBackupTeacher2Id;
    }
    public long Id { get; }
    public long StudentId { get; }
    public long SubjectId { get; }
    public long? RegularTeacherId { get; }
    public int RegularTeacherPriority { get; }
    public bool OneToOneRequired { get; }
    public string Note { get; }

    // ユーザー要望「他優先講師を第一・第二で追加できるようにしたい」（checkpoint201以降）への対応。
    // v1.3.0の複数行機構（同じ生徒・科目でも通常担当講師が異なれば複数行を許す）はそのまま残し、
    // 各行に「正規の通常担当講師が都合悪い場合の代替候補」を2人まで追加できるようにしたもの。
    // 実在する追加の正規担当講師（この生徒・科目の他の行）と役割が異なるため、別フィールドで持つ。
    public long? PreferredBackupTeacher1Id { get; }
    public long? PreferredBackupTeacher2Id { get; }
}
