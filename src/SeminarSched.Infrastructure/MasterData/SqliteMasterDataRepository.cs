using Microsoft.Data.Sqlite;
using SeminarSched.Application.MasterData;
using SeminarSched.Domain.MasterData;
using SeminarSched.Infrastructure.Projects;

namespace SeminarSched.Infrastructure.MasterData;

public sealed class SqliteMasterDataRepository : IMasterDataRepository
{
    public async Task<IReadOnlyList<Student>> GetStudentsAsync(string projectPath, bool includeInactive = true, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT Id, ExternalId, FamilyName, GivenName, Grade, DefaultMaxConsecutiveSlots, AllowGap, Note, Active FROM Student {(includeInactive ? "" : "WHERE Active = 1")} ORDER BY ExternalId;";
        var result = new List<Student>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new Student(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5), reader.GetBoolean(6), reader.GetString(7), reader.GetBoolean(8)));
        return result;
    }

    public async Task<Student> SaveStudentAsync(string projectPath, Student student, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(student);
        await using var connection = await OpenAsync(projectPath, cancellationToken);
        await EnsureSchemaAsync(connection, cancellationToken);
        // Name列は廃止した単一氏名フィールドの名残りで、FamilyName/GivenNameを正式な保存元としつつ、
        // この列を直接参照する他の生SQL（候補ラベル組み立て等、checkpoint145時点では未移行）が
        // 動き続けるよう、保存のたびにFamilyName+GivenNameから計算して書き込み続ける。
        var id = await SaveAsync(connection, "Student", student.Id,
            "ExternalId, Name, FamilyName, GivenName, Grade, DefaultMaxConsecutiveSlots, AllowGap, Note, Active",
            "@externalId, @name, @family, @given, @grade, @maximum, @allowGap, @note, @active",
            "ExternalId=@externalId, Name=@name, FamilyName=@family, GivenName=@given, Grade=@grade, DefaultMaxConsecutiveSlots=@maximum, AllowGap=@allowGap, Note=@note, Active=@active",
            command => { command.Parameters.AddWithValue("@externalId", student.ExternalId); command.Parameters.AddWithValue("@name", student.FullName); command.Parameters.AddWithValue("@family", student.FamilyName); command.Parameters.AddWithValue("@given", student.GivenName); command.Parameters.AddWithValue("@grade", student.Grade); command.Parameters.AddWithValue("@maximum", student.DefaultMaxConsecutiveSlots); command.Parameters.AddWithValue("@allowGap", student.AllowGap); command.Parameters.AddWithValue("@note", student.Note); command.Parameters.AddWithValue("@active", student.Active); }, cancellationToken);
        return student with { Id = id };
    }

    // ユーザー要望（checkpoint148）「誤ってテストデータを入れてしまった場合など、そもそもの存在を
    // 抹消したい」への対応。LessonRequest.StudentIdはON DELETE RESTRICTのため、受講希望が
    // 1件でも存在する生徒を削除しようとするとSqliteExceptionが飛ぶ（呼び出し側で捕捉してエラー
    // 表示する）。RegularLessonProfile/StudentAvailability/GroupLessonEnrollmentはON DELETE
    // CASCADEのため自動的に削除される。
    public async Task DeleteStudentAsync(string projectPath, long studentId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Student WHERE Id=@id; SELECT changes();";
        command.Parameters.AddWithValue("@id", studentId);
        var changed = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        if (changed != 1) throw new InvalidOperationException("削除対象の生徒が見つかりません。");
    }

    public async Task<IReadOnlyList<Teacher>> GetTeachersAsync(string projectPath, bool includeInactive = true, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT Id, ExternalId, FamilyName, GivenName, AllowGap, Note, Active FROM Teacher {(includeInactive ? "" : "WHERE Active = 1")} ORDER BY ExternalId;";
        var result = new List<Teacher>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new Teacher(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetBoolean(4), reader.GetString(5), reader.GetBoolean(6)));
        return result;
    }

    public async Task<Teacher> SaveTeacherAsync(string projectPath, Teacher teacher, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(teacher); await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        // Name列についてはSaveStudentAsyncと同じ理由（他の生SQLとの互換のため維持）。
        var id = await SaveAsync(connection, "Teacher", teacher.Id, "ExternalId, Name, FamilyName, GivenName, AllowGap, Note, Active", "@externalId, @name, @family, @given, @allowGap, @note, @active",
            "ExternalId=@externalId, Name=@name, FamilyName=@family, GivenName=@given, AllowGap=@allowGap, Note=@note, Active=@active",
            command => { command.Parameters.AddWithValue("@externalId", teacher.ExternalId); command.Parameters.AddWithValue("@name", teacher.FullName); command.Parameters.AddWithValue("@family", teacher.FamilyName); command.Parameters.AddWithValue("@given", teacher.GivenName); command.Parameters.AddWithValue("@allowGap", teacher.AllowGap); command.Parameters.AddWithValue("@note", teacher.Note); command.Parameters.AddWithValue("@active", teacher.Active); }, cancellationToken);
        return teacher with { Id = id };
    }

    // DeleteStudentAsyncと同じ理由。Assignment.TeacherIdはON DELETE RESTRICTのため、既に時間割へ
    // 配置済みの講師は削除できない。TeacherQualification/TeacherUnavailability/TeacherAvailability/
    // GroupLessonTeacherBlockはON DELETE CASCADEで自動削除、LessonRequestの通常担当講師・
    // 第1〜3希望講師とGroupLessonClassの担当講師はON DELETE SET NULLで参照が外れるだけで残る。
    public async Task DeleteTeacherAsync(string projectPath, long teacherId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM Teacher WHERE Id=@id; SELECT changes();";
        command.Parameters.AddWithValue("@id", teacherId);
        var changed = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        if (changed != 1) throw new InvalidOperationException("削除対象の講師が見つかりません。");
    }

    public async Task<IReadOnlyList<Subject>> GetSubjectsAsync(string projectPath, bool includeInactive = true, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = $"SELECT Id, Code, DisplayName, ShortName, SchoolLevel, SortOrder, Active FROM Subject {(includeInactive ? "" : "WHERE Active = 1")} ORDER BY SortOrder, Code;";
        var result = new List<Subject>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new Subject(reader.GetInt64(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.GetInt32(5), reader.GetBoolean(6)));
        return result;
    }

    public async Task<Subject> SaveSubjectAsync(string projectPath, Subject subject, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(subject); await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        var id = await SaveAsync(connection, "Subject", subject.Id, "Code, DisplayName, ShortName, SchoolLevel, SortOrder, Active", "@code, @name, @short, @level, @sort, @active",
            "Code=@code, DisplayName=@name, ShortName=@short, SchoolLevel=@level, SortOrder=@sort, Active=@active",
            command => { command.Parameters.AddWithValue("@code", subject.Code); command.Parameters.AddWithValue("@name", subject.DisplayName); command.Parameters.AddWithValue("@short", subject.ShortName); command.Parameters.AddWithValue("@level", subject.SchoolLevel); command.Parameters.AddWithValue("@sort", subject.SortOrder); command.Parameters.AddWithValue("@active", subject.Active); }, cancellationToken);
        return subject with { Id = id };
    }

    public async Task SaveQualificationAsync(string projectPath, TeacherQualification qualification, CancellationToken cancellationToken = default)
    {
        qualification = qualification.Normalize(); await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "INSERT INTO TeacherQualification (TeacherId, SubjectId, CanTeach, Note) VALUES (@teacher, @subject, @can, @note) ON CONFLICT(TeacherId, SubjectId) DO UPDATE SET CanTeach=excluded.CanTeach, Note=excluded.Note;";
        command.Parameters.AddWithValue("@teacher", qualification.TeacherId); command.Parameters.AddWithValue("@subject", qualification.SubjectId); command.Parameters.AddWithValue("@can", qualification.CanTeach); command.Parameters.AddWithValue("@note", qualification.Note); await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<TeacherQualification>> GetQualificationsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        await using var connection=await OpenAsync(projectPath,cancellationToken);await EnsureSchemaAsync(connection,cancellationToken);await using var command=connection.CreateCommand();command.CommandText="SELECT TeacherId,SubjectId,CanTeach,Note FROM TeacherQualification ORDER BY TeacherId,SubjectId;";var result=new List<TeacherQualification>();await using var reader=await command.ExecuteReaderAsync(cancellationToken);while(await reader.ReadAsync(cancellationToken))result.Add(new TeacherQualification(reader.GetInt64(0),reader.GetInt64(1),reader.GetBoolean(2),reader.GetString(3)));return result;
    }

    // ユーザー指示「通常授業について、複数の行で同じ氏名、科目があった場合、重複を許してください」
    // （週2回同じ科目を受講するが、通常担当講師が曜日で異なる生徒がいるため）への対応。以前は
    // (StudentId,SubjectId)をキーにしたUPSERTのみで、Idは常に0（未使用）で呼ばれていたため、
    // 生徒・科目が同じ行は常に1行へ上書きされていた。既存行の更新（profile.Id>0）はIdで対象行を
    // 特定してUPDATEし、新規行（profile.Id==0）はINSERTする（(StudentId,SubjectId,RegularTeacherId)
    // が完全一致する場合だけ、誤った二重登録を防ぐため既存行へ上書きする）。
    public async Task SaveRegularLessonAsync(string projectPath, RegularLessonProfile profile, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(profile); await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        if (profile.Id > 0)
            command.CommandText = "UPDATE RegularLessonProfile SET StudentId=@student, SubjectId=@subject, RegularTeacherId=@teacher, RegularTeacherPriority=@priority, OneToOneRequired=@one, Note=@note, PreferredBackupTeacher1Id=@backup1, PreferredBackupTeacher2Id=@backup2 WHERE Id=@id;";
        else
            command.CommandText = "INSERT INTO RegularLessonProfile (ProjectId, StudentId, SubjectId, RegularTeacherId, RegularTeacherPriority, OneToOneRequired, Note, PreferredBackupTeacher1Id, PreferredBackupTeacher2Id) VALUES (1, @student, @subject, @teacher, @priority, @one, @note, @backup1, @backup2) ON CONFLICT(ProjectId, StudentId, SubjectId, RegularTeacherId) DO UPDATE SET RegularTeacherPriority=excluded.RegularTeacherPriority, OneToOneRequired=excluded.OneToOneRequired, Note=excluded.Note, PreferredBackupTeacher1Id=excluded.PreferredBackupTeacher1Id, PreferredBackupTeacher2Id=excluded.PreferredBackupTeacher2Id;";
        command.Parameters.AddWithValue("@id", profile.Id);
        command.Parameters.AddWithValue("@student", profile.StudentId); command.Parameters.AddWithValue("@subject", profile.SubjectId); command.Parameters.AddWithValue("@teacher", (object?)profile.RegularTeacherId ?? DBNull.Value); command.Parameters.AddWithValue("@priority", profile.RegularTeacherPriority); command.Parameters.AddWithValue("@one", profile.OneToOneRequired); command.Parameters.AddWithValue("@note", profile.Note); command.Parameters.AddWithValue("@backup1", (object?)profile.PreferredBackupTeacher1Id ?? DBNull.Value); command.Parameters.AddWithValue("@backup2", (object?)profile.PreferredBackupTeacher2Id ?? DBNull.Value); await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<RegularLessonProfile>> GetRegularLessonsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        await using var connection=await OpenAsync(projectPath,cancellationToken);await EnsureSchemaAsync(connection,cancellationToken);await using var command=connection.CreateCommand();command.CommandText="SELECT Id,StudentId,SubjectId,RegularTeacherId,RegularTeacherPriority,OneToOneRequired,Note,PreferredBackupTeacher1Id,PreferredBackupTeacher2Id FROM RegularLessonProfile WHERE ProjectId=1 ORDER BY StudentId,SubjectId,RegularTeacherPriority DESC,Id;";var result=new List<RegularLessonProfile>();await using var reader=await command.ExecuteReaderAsync(cancellationToken);while(await reader.ReadAsync(cancellationToken))result.Add(new RegularLessonProfile(reader.GetInt64(0),reader.GetInt64(1),reader.GetInt64(2),reader.IsDBNull(3)?null:reader.GetInt64(3),reader.GetInt32(4),reader.GetBoolean(5),reader.GetString(6),reader.IsDBNull(7)?null:reader.GetInt64(7),reader.IsDBNull(8)?null:reader.GetInt64(8)));return result;
    }

    // ユーザー要望「生徒と講師の組み合わせで、絶対に同じ授業を組んではいけないNGペアを設定したい」
    // への対応。(ProjectId,StudentId,TeacherId)が一意キーのため、RegularLessonProfileのような
    // Id分岐（更新/新規）は不要で、常にUPSERTでよい（既存行の編集はNoteの変更のみ想定し、UI側も
    // 既存行では生徒・講師のComboBoxを読み取り専用にする＝別の組み合わせにしたい場合は削除して
    // 追加し直す）。
    public async Task SaveExclusionAsync(string projectPath, StudentTeacherExclusion exclusion, CancellationToken cancellationToken = default)
    {
        exclusion = exclusion.Normalize();
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO StudentTeacherExclusion (ProjectId, StudentId, TeacherId, Note) VALUES (1, @student, @teacher, @note)
            ON CONFLICT(ProjectId, StudentId, TeacherId) DO UPDATE SET Note=excluded.Note;
            """;
        command.Parameters.AddWithValue("@student", exclusion.StudentId); command.Parameters.AddWithValue("@teacher", exclusion.TeacherId); command.Parameters.AddWithValue("@note", exclusion.Note);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<StudentTeacherExclusion>> GetExclusionsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT Id,StudentId,TeacherId,Note FROM StudentTeacherExclusion WHERE ProjectId=1 ORDER BY StudentId,TeacherId;";
        var result = new List<StudentTeacherExclusion>(); await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken)) result.Add(new StudentTeacherExclusion(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetString(3)));
        return result;
    }

    public async Task DeleteExclusionAsync(string projectPath, long id, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "DELETE FROM StudentTeacherExclusion WHERE Id=@id; SELECT changes();";
        command.Parameters.AddWithValue("@id", id);
        var changed = Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
        if (changed != 1) throw new InvalidOperationException("削除対象のNG設定が見つかりません。");
    }

    public async Task SaveLessonRequestAsync(string projectPath, LessonRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO LessonRequest(ProjectId,StudentId,SubjectId,RequiredSessions,RegularTeacherId,RegularTeacherPriority,PreferredTeacher1Id,PreferredTeacher2Id,PreferredTeacher3Id,OneToOneRequired,MaxConsecutiveSlotsOverride,AllowGapOverride,Note)
            VALUES(1,@student,@subject,@sessions,@regular,@priority,@preferred1,@preferred2,@preferred3,@one,@maximum,@gap,@note)
            ON CONFLICT(ProjectId,StudentId,SubjectId) DO UPDATE SET RequiredSessions=excluded.RequiredSessions,RegularTeacherId=excluded.RegularTeacherId,RegularTeacherPriority=excluded.RegularTeacherPriority,PreferredTeacher1Id=excluded.PreferredTeacher1Id,PreferredTeacher2Id=excluded.PreferredTeacher2Id,PreferredTeacher3Id=excluded.PreferredTeacher3Id,OneToOneRequired=excluded.OneToOneRequired,MaxConsecutiveSlotsOverride=excluded.MaxConsecutiveSlotsOverride,AllowGapOverride=excluded.AllowGapOverride,Note=excluded.Note;
            """;
        command.Parameters.AddWithValue("@student", request.StudentId); command.Parameters.AddWithValue("@subject", request.SubjectId); command.Parameters.AddWithValue("@sessions", request.RequiredSessions);
        command.Parameters.AddWithValue("@regular", (object?)request.RegularTeacherId ?? DBNull.Value); command.Parameters.AddWithValue("@priority", request.RegularTeacherPriority);
        command.Parameters.AddWithValue("@preferred1", (object?)request.PreferredTeacher1Id ?? DBNull.Value); command.Parameters.AddWithValue("@preferred2", (object?)request.PreferredTeacher2Id ?? DBNull.Value); command.Parameters.AddWithValue("@preferred3", (object?)request.PreferredTeacher3Id ?? DBNull.Value);
        command.Parameters.AddWithValue("@one", request.OneToOneRequired); command.Parameters.AddWithValue("@maximum", (object?)request.MaxConsecutiveSlotsOverride ?? DBNull.Value); command.Parameters.AddWithValue("@gap", (object?)request.AllowGapOverride ?? DBNull.Value); command.Parameters.AddWithValue("@note", request.Note);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<LessonRequest>> GetLessonRequestsAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Id,StudentId,SubjectId,RequiredSessions,RegularTeacherId,RegularTeacherPriority,PreferredTeacher1Id,PreferredTeacher2Id,PreferredTeacher3Id,OneToOneRequired,MaxConsecutiveSlotsOverride,AllowGapOverride,Note FROM LessonRequest WHERE ProjectId=1 ORDER BY StudentId,SubjectId;";
        var result = new List<LessonRequest>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            result.Add(new LessonRequest(reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt32(3),
                reader.IsDBNull(4) ? null : reader.GetInt64(4), reader.GetInt32(5),
                reader.IsDBNull(6) ? null : reader.GetInt64(6), reader.IsDBNull(7) ? null : reader.GetInt64(7), reader.IsDBNull(8) ? null : reader.GetInt64(8),
                reader.GetBoolean(9), reader.IsDBNull(10) ? null : reader.GetInt32(10), reader.IsDBNull(11) ? null : reader.GetBoolean(11), reader.GetString(12)));
        return result;
    }

    public async Task DeleteLessonRequestAsync(string projectPath, long studentId, long subjectId, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "DELETE FROM LessonRequest WHERE ProjectId=1 AND StudentId=@student AND SubjectId=@subject;";
        command.Parameters.AddWithValue("@student", studentId); command.Parameters.AddWithValue("@subject", subjectId);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    // ユーザー要望「受講希望にまだない生徒を新規で追加する場合、出欠を編集しなければ時間割に
    // 配置されないという警告を出してほしい。毎回は煩わしいので『しばらく表示しない』を付けて
    // 1週間後にまた出す」への対応。プロジェクトにつき1行だけの単純なスヌーズ状態
    // （ImportPageReminderState）。
    public async Task<DateTimeOffset?> GetNewLessonRequestWarningSnoozedUntilAsync(string projectPath, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand(); command.CommandText = "SELECT NewLessonRequestWarningSnoozedUntilUtc FROM ImportPageReminderState WHERE ProjectId=1;";
        var value = await command.ExecuteScalarAsync(cancellationToken);
        return value is null or DBNull ? null : DateTimeOffset.Parse((string)value, System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task SetNewLessonRequestWarningSnoozedUntilAsync(string projectPath, DateTimeOffset snoozedUntilUtc, CancellationToken cancellationToken = default)
    {
        await using var connection = await OpenAsync(projectPath, cancellationToken); await EnsureSchemaAsync(connection, cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO ImportPageReminderState(ProjectId,NewLessonRequestWarningSnoozedUntilUtc) VALUES(1,@until)
            ON CONFLICT(ProjectId) DO UPDATE SET NewLessonRequestWarningSnoozedUntilUtc=excluded.NewLessonRequestWarningSnoozedUntilUtc;
            """;
        command.Parameters.AddWithValue("@until", snoozedUntilUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<long> SaveAsync(SqliteConnection connection, string table, long id, string columns, string values, string updates, Action<SqliteCommand> bind, CancellationToken token)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = id == 0 ? $"INSERT INTO {table} ({columns}) VALUES ({values}); SELECT last_insert_rowid();" : $"UPDATE {table} SET {updates} WHERE Id=@id; SELECT changes();";
        bind(command); if (id != 0) command.Parameters.AddWithValue("@id", id);
        var value = Convert.ToInt64(await command.ExecuteScalarAsync(token));
        if (id != 0 && value != 1) throw new InvalidOperationException("更新対象が見つかりません。");
        return id == 0 ? value : id;
    }

    private static async Task<SqliteConnection> OpenAsync(string path, CancellationToken token)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.GetFullPath(path), Mode = SqliteOpenMode.ReadWrite, ForeignKeys = true, Pooling = false }.ToString());
        await connection.OpenAsync(token); return connection;
    }

    private static async Task EnsureSchemaAsync(SqliteConnection connection, CancellationToken token)
    {
        await SqliteProjectSchema.EnsureCurrentAsync(connection, token).ConfigureAwait(false);
    }
}
