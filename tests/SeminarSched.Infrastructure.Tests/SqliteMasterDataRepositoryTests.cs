using SeminarSched.Domain.MasterData;
using SeminarSched.Domain.Projects;
using SeminarSched.Infrastructure.MasterData;
using SeminarSched.Infrastructure.Projects;

namespace SeminarSched.Infrastructure.Tests;

public sealed class SqliteMasterDataRepositoryTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SeminarSched.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SaveAndList_RoundTripsMasterDataAndRelations()
    {
        var path = Path.Combine(_directory, "master.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(
            2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 22)));
        var repository = new SqliteMasterDataRepository();

        var student = await repository.SaveStudentAsync(path, new Student(0, "S-001", "架空", "生徒", "中2", 3));
        var teacher = await repository.SaveTeacherAsync(path, new Teacher(0, "T-001", "架空", "講師"));
        var subject = await repository.SaveSubjectAsync(path, new Subject(0, "JH_MATH", "数学", "数", "中学", 1));
        await repository.SaveQualificationAsync(path, new TeacherQualification(teacher.Id, subject.Id, true));
        await repository.SaveRegularLessonAsync(path, new RegularLessonProfile(0, student.Id, subject.Id, teacher.Id, 4, true));
        await repository.SaveStudentAsync(path, new Student(student.Id, "S-001", "架空", "生徒・更新", "中3", 2, true, "更新", false));
        await repository.SaveTeacherAsync(path, new Teacher(teacher.Id, "T-001", "架空", "講師・更新", true, "更新", false));
        await repository.SaveSubjectAsync(path, new Subject(subject.Id, "JH_MATH", "数学・更新", "数", "中学", 2, false));

        var storedStudent=Assert.Single(await repository.GetStudentsAsync(path));Assert.Equal("架空 生徒・更新",storedStudent.FullName);Assert.False(storedStudent.Active);Assert.True(storedStudent.AllowGap);
        var storedTeacher=Assert.Single(await repository.GetTeachersAsync(path));Assert.Equal("架空 講師・更新",storedTeacher.FullName);Assert.False(storedTeacher.Active);
        var storedSubject=Assert.Single(await repository.GetSubjectsAsync(path));Assert.Equal("JH_MATH",storedSubject.Code);Assert.False(storedSubject.Active);Assert.Equal(2,storedSubject.SortOrder);
        Assert.Empty(await repository.GetStudentsAsync(path,includeInactive:false));
        var qualification=Assert.Single(await repository.GetQualificationsAsync(path));Assert.Equal(teacher.Id,qualification.TeacherId);Assert.True(qualification.CanTeach);
        var regular=Assert.Single(await repository.GetRegularLessonsAsync(path));Assert.Equal(student.Id,regular.StudentId);Assert.Equal(4,regular.RegularTeacherPriority);Assert.True(regular.OneToOneRequired);
        Assert.True((await new SqliteProjectRepository().CheckIntegrityAsync(path)).IsValid);
    }

    // ユーザー指示「通常授業について、複数の行で同じ氏名、科目があった場合、重複を許してください。
    // 優先度の高い方をできるだけ使う、週に2回同じ科目を見てほしいが同じ講師でない場合がある」への
    // 対応。同じ(生徒,科目)でも通常担当講師が異なれば複数行を許すこと、既存行の更新（Idを渡す）は
    // 別の新しい行を作らずその行だけを書き換えることを確認する。
    [Fact]
    public async Task SaveRegularLessonAsync_AllowsMultipleRowsForSameStudentAndSubjectWithDifferentTeachers()
    {
        var path = Path.Combine(_directory, "regular-duplicate.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(
            2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 22)));
        var repository = new SqliteMasterDataRepository();

        var student = await repository.SaveStudentAsync(path, new Student(0, "S-001", "架空", "生徒", "中2"));
        var subject = await repository.SaveSubjectAsync(path, new Subject(0, "JH_ENGLISH", "英語", "英", "中学", 1));
        var teacherA = await repository.SaveTeacherAsync(path, new Teacher(0, "T-001", "架空", "講師A"));
        var teacherB = await repository.SaveTeacherAsync(path, new Teacher(0, "T-002", "架空", "講師B"));

        // 同じ生徒・科目で、通常担当講師が異なる2行を登録する（週2回、曜日ごとに担当が違うケース）。
        await repository.SaveRegularLessonAsync(path, new RegularLessonProfile(0, student.Id, subject.Id, teacherA.Id, 5, false));
        await repository.SaveRegularLessonAsync(path, new RegularLessonProfile(0, student.Id, subject.Id, teacherB.Id, 3, false));

        var rows = await repository.GetRegularLessonsAsync(path);
        Assert.Equal(2, rows.Count);
        // GetRegularLessonsAsyncは優先度の高い順（数値が大きいほど優先）に並ぶ。
        Assert.Equal(teacherA.Id, rows[0].RegularTeacherId);
        Assert.Equal(teacherB.Id, rows[1].RegularTeacherId);

        // 既存行（teacherAの行）の変更は、別の新しい行を作らずその行だけを書き換える。
        var existing = rows[0];
        await repository.SaveRegularLessonAsync(path, new RegularLessonProfile(existing.Id, existing.StudentId, existing.SubjectId,
            existing.RegularTeacherId, existing.RegularTeacherPriority, existing.OneToOneRequired, "更新済み"));
        var afterUpdate = await repository.GetRegularLessonsAsync(path);
        Assert.Equal(2, afterUpdate.Count);
        Assert.Contains(afterUpdate, r => r.RegularTeacherId == teacherA.Id && r.Note == "更新済み");
        Assert.Contains(afterUpdate, r => r.RegularTeacherId == teacherB.Id);
    }

    // ユーザー要望（checkpoint201）「0.4通常授業担当設定の各行に、他優先講師を第一・第二で追加
    // できるようにしたい」への対応。新しいPreferredBackupTeacher1/2Idが保存・取得で正しく
    // 往復し、既存行の更新時にも保持されることを確認する。
    [Fact]
    public async Task SaveRegularLessonAsync_RoundTripsPreferredBackupTeachers()
    {
        var path = Path.Combine(_directory, "regular-backup.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(
            2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 22)));
        var repository = new SqliteMasterDataRepository();

        var student = await repository.SaveStudentAsync(path, new Student(0, "S-001", "架空", "生徒", "中2"));
        var subject = await repository.SaveSubjectAsync(path, new Subject(0, "JH_ENGLISH", "英語", "英", "中学", 1));
        var regularTeacher = await repository.SaveTeacherAsync(path, new Teacher(0, "T-001", "架空", "講師A"));
        var backup1 = await repository.SaveTeacherAsync(path, new Teacher(0, "T-002", "架空", "講師B"));
        var backup2 = await repository.SaveTeacherAsync(path, new Teacher(0, "T-003", "架空", "講師C"));

        await repository.SaveRegularLessonAsync(path, new RegularLessonProfile(0, student.Id, subject.Id, regularTeacher.Id,
            5, false, "", backup1.Id, backup2.Id));

        var saved = Assert.Single(await repository.GetRegularLessonsAsync(path));
        Assert.Equal(backup1.Id, saved.PreferredBackupTeacher1Id);
        Assert.Equal(backup2.Id, saved.PreferredBackupTeacher2Id);

        await repository.SaveRegularLessonAsync(path, new RegularLessonProfile(saved.Id, saved.StudentId, saved.SubjectId,
            saved.RegularTeacherId, saved.RegularTeacherPriority, saved.OneToOneRequired, saved.Note, backup2.Id, null));
        var afterUpdate = Assert.Single(await repository.GetRegularLessonsAsync(path));
        Assert.Equal(backup2.Id, afterUpdate.PreferredBackupTeacher1Id);
        Assert.Null(afterUpdate.PreferredBackupTeacher2Id);
    }

    // ユーザー要望「生徒と講師の組み合わせで、絶対に同じ授業を組んではいけないNGペアを設定したい」
    // への対応。(StudentId,TeacherId)キーのUPSERT・一覧取得・削除の往復を確認する。
    [Fact]
    public async Task SaveGetDeleteExclusion_RoundTripsAndUpsertsNoteOnConflict()
    {
        var path = Path.Combine(_directory, "exclusion.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(
            2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 22)));
        var repository = new SqliteMasterDataRepository();
        var student = await repository.SaveStudentAsync(path, new Student(0, "S-NG", "架空", "NG生徒", "中2"));
        var teacher = await repository.SaveTeacherAsync(path, new Teacher(0, "T-NG", "架空", "NG講師"));

        await repository.SaveExclusionAsync(path, new StudentTeacherExclusion(0, student.Id, teacher.Id, "初回"));
        var stored = Assert.Single(await repository.GetExclusionsAsync(path));
        Assert.Equal(student.Id, stored.StudentId); Assert.Equal(teacher.Id, stored.TeacherId); Assert.Equal("初回", stored.Note);

        // 同じ(StudentId,TeacherId)での再保存はUPSERT（Noteだけ更新、行は増えない）。
        await repository.SaveExclusionAsync(path, new StudentTeacherExclusion(0, student.Id, teacher.Id, "更新済み"));
        var afterUpdate = Assert.Single(await repository.GetExclusionsAsync(path));
        Assert.Equal("更新済み", afterUpdate.Note);

        await repository.DeleteExclusionAsync(path, afterUpdate.Id);
        Assert.Empty(await repository.GetExclusionsAsync(path));
        await Assert.ThrowsAsync<InvalidOperationException>(() => repository.DeleteExclusionAsync(path, afterUpdate.Id));
    }

    [Fact]
    public async Task SaveGetDeleteLessonRequest_RoundTripsAllFieldsAndUpsertsOnConflict()
    {
        var path = Path.Combine(_directory, "request.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(
            2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 22)));
        var repository = new SqliteMasterDataRepository();
        var student = await repository.SaveStudentAsync(path, new Student(0, "S-001", "架空", "生徒", "中2"));
        var teacher1 = await repository.SaveTeacherAsync(path, new Teacher(0, "T-001", "架空", "講師1"));
        var teacher2 = await repository.SaveTeacherAsync(path, new Teacher(0, "T-002", "架空", "講師2"));
        var subject = await repository.SaveSubjectAsync(path, new Subject(0, "JH_MATH", "数学", "数", "中学", 1));

        await repository.SaveLessonRequestAsync(path, new LessonRequest(0, student.Id, subject.Id, 4,
            teacher1.Id, 5, teacher1.Id, teacher2.Id, null, true, 3, false, "初回"));
        var stored = Assert.Single(await repository.GetLessonRequestsAsync(path));
        Assert.Equal(4, stored.RequiredSessions); Assert.Equal(teacher1.Id, stored.RegularTeacherId); Assert.Equal(5, stored.RegularTeacherPriority);
        Assert.Equal(teacher1.Id, stored.PreferredTeacher1Id); Assert.Equal(teacher2.Id, stored.PreferredTeacher2Id); Assert.Null(stored.PreferredTeacher3Id);
        Assert.True(stored.OneToOneRequired); Assert.Equal(3, stored.MaxConsecutiveSlotsOverride); Assert.False(stored.AllowGapOverride); Assert.Equal("初回", stored.Note);

        await repository.SaveLessonRequestAsync(path, new LessonRequest(0, student.Id, subject.Id, 6, note: "更新"));
        var updated = Assert.Single(await repository.GetLessonRequestsAsync(path));
        Assert.Equal(6, updated.RequiredSessions); Assert.Null(updated.RegularTeacherId); Assert.Equal("更新", updated.Note);

        await repository.DeleteLessonRequestAsync(path, student.Id, subject.Id);
        Assert.Empty(await repository.GetLessonRequestsAsync(path));
    }

    [Fact]
    public async Task SaveStudent_DuplicateExternalId_IsRejectedByDatabase()
    {
        var path = Path.Combine(_directory, "duplicate.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(
            2026, CourseSeason.Spring, new DateOnly(2026, 3, 1), new DateOnly(2026, 3, 2)));
        var repository = new SqliteMasterDataRepository();
        await repository.SaveStudentAsync(path, new Student(0, "S-001", "架空", "一郎", "中1"));

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() =>
            repository.SaveStudentAsync(path, new Student(0, "S-001", "架空", "二郎", "中2")));
    }

    // 過去のバグ（共通名簿Excel取込みが略称列を表示名そのままで上書きしていた）で作られた既存の
    // 壊れた略称データを、SqliteProjectSchema.EnsureCurrentAsync（各リポジトリ呼び出しのたびに実行
    // される）が自己修復することを確認する。新規保存はドメイン層のバリデーションで防げるが、
    // 既にファイルへ書き込まれてしまった過去のデータはこの自己修復でしか直せないため。
    [Fact]
    public async Task GetSubjectsAsync_SelfHealsShortNamesLeftInvalidByThePastImportBug()
    {
        var path = Path.Combine(_directory, "backfill.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(
            2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 22)));
        var repository = new SqliteMasterDataRepository();
        var subject = await repository.SaveSubjectAsync(path, new Subject(0, "JH_MATH", "中学校・数学", "数", "中学校", 1));

        await using (var connection = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={path};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = "UPDATE Subject SET ShortName='中学校・数学' WHERE Id=$id;";
            command.Parameters.AddWithValue("$id", subject.Id);
            await command.ExecuteNonQueryAsync();
        }

        var healed = Assert.Single(await repository.GetSubjectsAsync(path));
        Assert.Equal("数", healed.ShortName);
    }

    // ユーザー要望「受講希望にまだない生徒を新規で追加する場合、出欠を編集しなければ時間割に
    // 配置されないという警告を出してほしい。毎回は煩わしいので『しばらく表示しない』を付けて
    // 1週間後にまた出す」への対応の回帰テスト。
    [Fact]
    public async Task NewLessonRequestWarningSnooze_DefaultsToNullAndRoundTripsAFutureTimestamp()
    {
        var path = Path.Combine(_directory, "snooze.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(
            2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 20)));
        var repository = new SqliteMasterDataRepository();

        Assert.Null(await repository.GetNewLessonRequestWarningSnoozedUntilAsync(path));

        var until = DateTimeOffset.UtcNow.AddDays(7);
        await repository.SetNewLessonRequestWarningSnoozedUntilAsync(path, until);
        var stored = await repository.GetNewLessonRequestWarningSnoozedUntilAsync(path);
        Assert.NotNull(stored);
        Assert.Equal(until, stored!.Value, TimeSpan.FromSeconds(1));

        // 2回目の設定は既存の1行を上書きする（ON CONFLICT DO UPDATE）。
        var again = DateTimeOffset.UtcNow.AddDays(14);
        await repository.SetNewLessonRequestWarningSnoozedUntilAsync(path, again);
        var updated = await repository.GetNewLessonRequestWarningSnoozedUntilAsync(path);
        Assert.Equal(again, updated!.Value, TimeSpan.FromSeconds(1));
    }

    public void Dispose()
    {
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
