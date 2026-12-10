using System.Text;
using Microsoft.Data.Sqlite;
using SeminarSched.Application.Importing;
using SeminarSched.Domain.CourseSettings;
using SeminarSched.Domain.MasterData;
using SeminarSched.Domain.Projects;
using SeminarSched.Infrastructure.CourseSettings;
using SeminarSched.Infrastructure.Importing;
using SeminarSched.Infrastructure.MasterData;
using SeminarSched.Infrastructure.Projects;

namespace SeminarSched.Infrastructure.Tests;

public sealed class CourseSurveyImportServiceTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SeminarSched.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task PreviewAndApply_RawGoogleFormsResponses_ImportsStudentAndTeacher()
    {
        var state = await CreateStateAsync();
        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        WriteStudentCsv(studentPath, "架空", "太郎", "中2", "中学校", "英語", "2", "生徒備考",
            [(state.Date1, "1 09:00-10:00"), (state.Date2, "")]);
        WriteTeacherCsv(teacherPath, "架空", "花子", "講師備考",
            [(state.Date1, ""), (state.Date2, "2 10:10-11:10")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));
        Assert.Equal(1, preview.StudentCount); Assert.Equal(1, preview.TeacherCount); Assert.Equal(1, preview.RequestCount);

        var result = await service.ApplyAsync(state.Path, preview);
        Assert.Equal(1, result.Students); Assert.Equal(1, result.Teachers); Assert.Equal(1, result.LessonRequests); Assert.Equal(0, result.TrialStudents);

        await using var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM LessonRequest r JOIN Subject s ON s.Id=r.SubjectId WHERE s.Code='JH_ENG' AND r.RequiredSessions=2 AND r.Note='生徒備考'"));
        // 「学力テスト」列が回答シート自体に存在しない（この整形済みシートはv1.12系以前の形式を
        // 模している）場合は、空文字列のまま（⑥出力は従来どおり中立の「受験する・受験しない」を表示）。
        Assert.Equal("", await ScalarStringAsync(connection, $"SELECT AcademicTestResponse FROM LessonRequest WHERE StudentId={state.StudentId}"));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT AvailabilityLevel FROM StudentAvailability WHERE StudentId={state.StudentId} AND OpenDateId=(SELECT Id FROM OpenDate WHERE Date='{state.Date1:yyyy-MM-dd}') AND TimeSlotId={state.Slot1Id}"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT AvailabilityLevel FROM StudentAvailability WHERE StudentId={state.StudentId} AND OpenDateId=(SELECT Id FROM OpenDate WHERE Date='{state.Date1:yyyy-MM-dd}') AND TimeSlotId={state.Slot2Id}"));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT AvailabilityLevel FROM TeacherAvailability WHERE TeacherId={state.TeacherId} AND OpenDateId=(SELECT Id FROM OpenDate WHERE Date='{state.Date2:yyyy-MM-dd}') AND TimeSlotId={state.Slot2Id}"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM TeacherUnavailability"));
    }

    // v1.5.0で「他学年を含む」ページの科目名へ「（学校区分）」を付記する変更を一度入れたが、
    // ユーザーのデモで「学校区分」欄（回答者自身の学年）と科目名の付記（受けたい科目の学校区分）が
    // 矛盾する回答（例: 高2の生徒が学校区分「高校」・科目「理科（中学校）」を選んでしまう）が
    // 実際に発生したため差し戻した。差し戻し後は、学校区分は明示的なドロップダウン回答（同じ
    // 教科目番号の「学校区分」列）だけを信頼し、科目名は付記の無い元の表記（「理科」）のまま
    // 正しく解決できることを確認する。
    [Fact]
    public async Task PreviewAndApply_OtherGradeSubjectWithExplicitSchoolLevel_ResolvesWithoutSuffix()
    {
        var state = await CreateStateAsync();
        await new SqliteMasterDataRepository().SaveSubjectAsync(state.Path, new Subject(0, "JH_SCIENCE", "中学校・理科", "理", "中学校", 2));
        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        WriteStudentCsv(studentPath, "架空", "太郎", "中2", "中学校", "理科", "2", "生徒備考",
            [(state.Date1, "1 09:00-10:00"), (state.Date2, "")]);
        WriteTeacherCsv(teacherPath, "架空", "花子", "講師備考", [(state.Date1, ""), (state.Date2, "2 10:10-11:10")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));

        var result = await service.ApplyAsync(state.Path, preview);
        Assert.Equal(1, result.LessonRequests);

        await using var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM LessonRequest r JOIN Subject s ON s.Id=r.SubjectId WHERE s.Code='JH_SCIENCE' AND r.RequiredSessions=2"));
    }

    // ユーザー要望「体験生は今回限りの生徒なので、できれば基本情報に入れたくない」への対応の
    // 回帰テスト。アンケートファイルを一切使わず、プロジェクトのStudentテーブルへ直接TRIAL-連番の
    // 生徒が追加され、その後は通常の生徒と同じく受講希望・出欠を設定できることを確認する。
    [Fact]
    public async Task AddTrialStudentAsync_CreatesProjectOnlyStudentWithTrialExternalId()
    {
        var state = await CreateStateAsync();
        var service = new CourseSurveyImportService();

        var id = await service.AddTrialStudentAsync(state.Path, "口頭", "体験", "中2");

        await using var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal(
            "TRIAL-0001",
            await ScalarStringAsync(connection, $"SELECT ExternalId FROM Student WHERE Id={id}"));
        Assert.Equal(
            "体験生（手動登録）",
            await ScalarStringAsync(connection, $"SELECT Note FROM Student WHERE Id={id}"));

        // 既存のLessonRequest追加と同じ経路で受講希望を設定できる（通常の生徒と同じ扱い）。
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO LessonRequest(ProjectId,StudentId,SubjectId,RequiredSessions) VALUES(1,$student,$subject,1);";
            command.Parameters.AddWithValue("$student", id);
            command.Parameters.AddWithValue("$subject", state.SubjectId);
            await command.ExecuteNonQueryAsync();
        }
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT COUNT(*) FROM LessonRequest WHERE StudentId={id}"));
    }

    private static async Task<string> ScalarStringAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return (string)(await command.ExecuteScalarAsync())!;
    }

    // 「精査してほしい」依頼を受けて発見した不具合の再現テスト。「他学年を含む」ページでは、
    // 1教科目以外の「学校区分」ドロップダウンは必須回答ではないため、回答者が一度選んだ後に
    // その教科目を使わないことにして受講教科・受講回数を空欄のまま提出する、という状況が
    // 起こり得る（Googleフォームのリスト設問は一度選択すると後から「未選択」へ戻す手段が無い）。
    // この場合、学校区分だけが埋まっていて受講教科・受講回数が空の教科目は、エラーにせず
    // 単純に無視されるべきだが、実際には「受講教科と受講回数は組で入力してください」という
    // 誤ったエラーになっていた。
    [Fact]
    public async Task PreviewAndApply_OtherGradeUnusedSlotWithSchoolLevelOnly_IsIgnoredWithoutError()
    {
        var state = await CreateStateAsync();
        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        var headers = new List<string>
        {
            "Timestamp", "Email Address", "個人情報の利用目的への同意（必須）", "姓（苗字）（必須）", "名（必須）",
            "学年（必須）",
            "学校区分（1教科目）", "受講教科（1教科目）（必須）", "受講回数（1教科目）（必須）",
            "学校区分（2教科目）", "受講教科（2教科目）", "受講回数（2教科目）",
            $"受講不可日時（チェックしたコマは受講不可） [{state.Date1:yyyy-MM-dd}（月）]",
            $"受講不可日時（チェックしたコマは受講不可） [{state.Date2:yyyy-MM-dd}（火）]",
            "特記事項",
        };
        var values = new List<string>
        {
            "2026-09-11 0:37:00", "dummy@example.com", "同意します", "架空", "太郎",
            "中2",
            "中学校", "英語", "2",
            "高校", "", "", // 学校区分だけ選んで、受講教科・受講回数は未入力のまま提出した想定
            "", "",
            "生徒備考",
        };
        File.WriteAllText(studentPath, CsvLine(headers) + "\n" + CsvLine(values) + "\n", new UTF8Encoding(false));
        WriteTeacherCsv(teacherPath, "架空", "花子", "講師備考", [(state.Date1, ""), (state.Date2, "")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));
        Assert.Equal(1, preview.RequestCount);
    }

    // ユーザー報告「アンケート取込時にこの優先度などの引継ぎが行われていない。設定にて、優先度が5に
    // なっているマッチングが、アンケート取り込み後に受講希望から生徒の優先度を見てみると変わって
    // いないことがわかる」を再現・検証する。「通常授業担当設定」（RegularLessonProfile）で
    // 生徒・科目の組み合わせに優先度5・通常担当講師を設定した状態でアンケート取込みを実行し、
    // 生成されるLessonRequestがこの設定を正しく引き継ぐことを確認する。
    [Fact]
    public async Task ApplyAsync_CarriesOverRegularTeacherPriorityFromExistingRegularLessonProfile()
    {
        var state = await CreateStateAsync();
        var master = new SqliteMasterDataRepository();
        await master.SaveRegularLessonAsync(state.Path, new RegularLessonProfile(0, state.StudentId, state.SubjectId, state.TeacherId, 5, false, ""));

        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        WriteStudentCsv(studentPath, "架空", "太郎", "中2", "中学校", "英語", "2", "",
            [(state.Date1, ""), (state.Date2, "")]);
        WriteTeacherCsv(teacherPath, "架空", "花子", "", [(state.Date1, ""), (state.Date2, "")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));
        await service.ApplyAsync(state.Path, preview);

        await using var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection,
            $"SELECT COUNT(*) FROM LessonRequest WHERE StudentId={state.StudentId} AND SubjectId={state.SubjectId} AND RegularTeacherPriority=5 AND RegularTeacherId={state.TeacherId}"));
    }

    // ユーザー指示「通常授業について、複数の行で同じ氏名、科目があった場合、重複を許してください。
    // 優先度の高い方をできるだけ使う、週に2回同じ科目を見てほしいが同じ講師でない場合がある」への
    // 対応。同じ(生徒,科目)に対してRegularLessonProfileが2行（通常担当講師違い）ある場合、優先度が
    // 高い方がLessonRequest.RegularTeacherId（通常担当講師）へ、優先度が低い方がPreferredTeacher1Id
    // （第1希望講師）へ引き継がれることを確認する。
    [Fact]
    public async Task ApplyAsync_MultipleRegularLessonProfilesForSameStudentAndSubject_HighestPriorityBecomesRegularAndRestBecomePreferred()
    {
        var state = await CreateStateAsync();
        var master = new SqliteMasterDataRepository();
        var secondTeacher = await master.SaveTeacherAsync(state.Path, new Teacher(0, "T-0002", "架空", "次郎"));
        await master.SaveRegularLessonAsync(state.Path, new RegularLessonProfile(0, state.StudentId, state.SubjectId, state.TeacherId, 5, false, ""));
        await master.SaveRegularLessonAsync(state.Path, new RegularLessonProfile(0, state.StudentId, state.SubjectId, secondTeacher.Id, 3, false, ""));

        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        WriteStudentCsv(studentPath, "架空", "太郎", "中2", "中学校", "英語", "2", "",
            [(state.Date1, ""), (state.Date2, "")]);
        WriteTeacherCsv(teacherPath, "架空", "花子", "", [(state.Date1, ""), (state.Date2, "")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));
        await service.ApplyAsync(state.Path, preview);

        await using var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection,
            $"SELECT COUNT(*) FROM LessonRequest WHERE StudentId={state.StudentId} AND SubjectId={state.SubjectId} " +
            $"AND RegularTeacherId={state.TeacherId} AND RegularTeacherPriority=5 AND PreferredTeacher1Id={secondTeacher.Id}"));
    }

    // ユーザー要望（checkpoint201）「0.4通常授業担当設定の各行に、他優先講師を第一・第二で追加
    // できるようにしたい」で追加したPreferredBackupTeacher1/2Idの導出順序を確認する。実在する
    // 追加の正規担当講師（曜日違いの2行目、v1.3.0）が先にPreferredTeacher1Idを占有し、残り枠だけ
    // トップ優先度行のPreferredBackupTeacher1/2Idで埋まることを確認する（SqliteScheduleRunService.
    // RestrictPriorityFiveCandidatesToPreferredTeachersのハード制限の正しさを優先し、実在しない
    // 候補を実在する候補より先に埋めない）。
    [Fact]
    public async Task ApplyAsync_RealExtraRegularTeacherAndPreferredBackupTeachers_RealRowFillsBeforeBackup()
    {
        var state = await CreateStateAsync();
        var master = new SqliteMasterDataRepository();
        var secondTeacher = await master.SaveTeacherAsync(state.Path, new Teacher(0, "T-0002", "架空", "次郎"));
        var backup1 = await master.SaveTeacherAsync(state.Path, new Teacher(0, "T-0003", "架空", "三郎"));
        var backup2 = await master.SaveTeacherAsync(state.Path, new Teacher(0, "T-0004", "架空", "四郎"));
        // トップ優先度行（通常担当講師、優先度5）に他優先候補を2人設定し、同じ生徒・科目に
        // 実在する追加の正規担当講師（曜日違い、優先度3）も1行加える。
        await master.SaveRegularLessonAsync(state.Path, new RegularLessonProfile(0, state.StudentId, state.SubjectId, state.TeacherId,
            5, false, "", backup1.Id, backup2.Id));
        await master.SaveRegularLessonAsync(state.Path, new RegularLessonProfile(0, state.StudentId, state.SubjectId, secondTeacher.Id, 3, false, ""));

        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        WriteStudentCsv(studentPath, "架空", "太郎", "中2", "中学校", "英語", "2", "",
            [(state.Date1, ""), (state.Date2, "")]);
        WriteTeacherCsv(teacherPath, "架空", "花子", "", [(state.Date1, ""), (state.Date2, "")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));
        await service.ApplyAsync(state.Path, preview);

        await using var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection,
            $"SELECT COUNT(*) FROM LessonRequest WHERE StudentId={state.StudentId} AND SubjectId={state.SubjectId} " +
            $"AND RegularTeacherId={state.TeacherId} AND RegularTeacherPriority=5 " +
            $"AND PreferredTeacher1Id={secondTeacher.Id} AND PreferredTeacher2Id={backup1.Id} AND PreferredTeacher3Id={backup2.Id}"));
    }

    // ユーザー要望「実力テストを受験するに『はい』と答えた人には出力xlsxの受験する・受験しない欄へ
    // 反映してほしい」への対応。アンケートの「学力テスト」設問（季節ラベル付きの3択）の回答文字列
    // （例:「夏期学力テストを受験する」）から季節ラベルを取り除いた正規化済みの値
    // （「受験する」「受験しない」）がLessonRequest.AcademicTestResponseへ保存されることを確認する。
    [Fact]
    public async Task ApplyAsync_AcademicTestQuestionAnswer_IsNormalizedAndStoredOnLessonRequest()
    {
        var state = await CreateStateAsync();
        var master = new SqliteMasterDataRepository();
        var decliningStudent = await master.SaveStudentAsync(state.Path, new Student(0, "S-0002", "架空", "二郎", "中1"));

        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        var headers = new List<string> { "Timestamp", "Email Address", "個人情報の利用目的への同意（必須）", "姓（苗字）（必須）", "名（必須）", "学年（必須）", "学校区分（1教科目）", "受講教科（1教科目）（必須）", "受講回数（1教科目）（必須）",
            $"受講不可日時（チェックしたコマは受講不可） [{state.Date1:yyyy-MM-dd}（月）]", $"受講不可日時（チェックしたコマは受講不可） [{state.Date2:yyyy-MM-dd}（月）]", "特記事項", "学力テスト" };
        var takingRow = new List<string> { "2026-09-11 0:37:00", "dummy@example.com", "同意します", "架空", "太郎", "中2", "中学校", "英語", "2", "", "", "", "夏期学力テストを受験する" };
        var decliningRow = new List<string> { "2026-09-11 0:38:00", "dummy2@example.com", "同意します", "架空", "二郎", "中1", "中学校", "英語", "1", "", "", "", "夏期学力テストを受験しない" };
        File.WriteAllText(studentPath, CsvLine(headers) + "\n" + CsvLine(takingRow) + "\n" + CsvLine(decliningRow) + "\n", new UTF8Encoding(false));
        WriteTeacherCsv(teacherPath, "架空", "花子", "", [(state.Date1, ""), (state.Date2, "")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));
        await service.ApplyAsync(state.Path, preview);

        await using var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal("受験する", await ScalarStringAsync(connection, $"SELECT AcademicTestResponse FROM LessonRequest WHERE StudentId={state.StudentId}"));
        Assert.Equal("受験しない", await ScalarStringAsync(connection, $"SELECT AcademicTestResponse FROM LessonRequest WHERE StudentId={decliningStudent.Id}"));
    }

    [Fact]
    public async Task Apply_TrialStudentNotInRoster_CreatesTrialStudentWithWarning()
    {
        var state = await CreateStateAsync();
        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        WriteStudentCsv(studentPath, "新規", "次郎", "中1", "中学校", "英語", "1", "", [(state.Date1, ""), (state.Date2, "")]);
        WriteTeacherCsv(teacherPath, "架空", "花子", "", [(state.Date1, ""), (state.Date2, "")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors);
        Assert.Contains(preview.Issues, issue => issue.Severity == CourseSurveyIssueSeverity.Warning && issue.Message.Contains("体験生"));

        var result = await service.ApplyAsync(state.Path, preview);
        Assert.Equal(1, result.TrialStudents);

        await using var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM Student WHERE ExternalId='TRIAL-0001' AND Grade='中1' AND Active=1"));
    }

    // ユーザー指示「在校生かそうでないかのアンケートは削除します」への対応。以前はこのケース
    // （基本情報に一致しない生徒）を、在籍区分の自己申告が「在籍生」ならエラーにしてimportを
    // ブロックしていた（データ入力ミスを早期に検出するため）。その自己申告の質問自体が無くなり、
    // 「入力ミスなのか本当の体験生なのか」を区別する材料が無くなったため、一律で警告のうえ
    // プロジェクト内だけに自動登録する方式へ変更した（意図的な挙動変更。スタッフは反映前に
    // Previewの警告一覧で気付ける）。
    [Fact]
    public async Task PreviewAndApply_UnmatchedStudentWithoutEnrollmentTypeQuestion_WarnsAndAutoRegistersInsteadOfBlocking()
    {
        var state = await CreateStateAsync();
        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        WriteStudentCsv(studentPath, "未登録", "三郎", "中1", "中学校", "英語", "1", "", [(state.Date1, ""), (state.Date2, "")]);
        WriteTeacherCsv(teacherPath, "架空", "花子", "", [(state.Date1, ""), (state.Date2, "")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));
        Assert.Contains(preview.Issues, issue => issue.Severity == CourseSurveyIssueSeverity.Warning && issue.Message.Contains("基本情報に一致する生徒がいません"));

        var result = await service.ApplyAsync(state.Path, preview);
        Assert.Equal(1, result.TrialStudents);
    }

    // ユーザー要望「時間割配置後にアンケートの追加提出分（期限後提出など）だけを安全に反映
    // したい」への対応。以前はAssignmentが1件でもあれば一括反映そのものを拒否していたが、
    // 「元の回答シートに新たな提出分が増えただけ」（例: 10名ぶん取込み済みのところへ、同じ
    // シートへさらに10名が提出して20名ぶんになった）というよくある状況でも一切反映できなかった。
    // 既に時間割へ配置済みの生徒はその生徒だけ受講希望・出欠を変更せず、まだ配置の無い生徒
    // （新規提出分を含む）は通常どおり反映できることを確認する。
    [Fact]
    public async Task ApplyAsync_StudentAlreadyAssigned_SkipsThatStudentButAppliesNewSubmissions()
    {
        var state = await CreateStateAsync();
        var master = new SqliteMasterDataRepository();
        var newcomer = await master.SaveStudentAsync(state.Path, new Student(0, "S-0002", "新規", "次郎", "中2"));

        await using (var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO LessonRequest(ProjectId,StudentId,SubjectId,RequiredSessions) VALUES(1,$student,$subject,1);
                INSERT INTO Assignment(LessonRequestId,TeacherId,OpenDateId,TimeSlotId,Source) VALUES(last_insert_rowid(),$teacher,(SELECT Id FROM OpenDate WHERE Date=$date),$slot,'cp-sat');
                """;
            command.Parameters.AddWithValue("$student", state.StudentId); command.Parameters.AddWithValue("$subject", state.SubjectId); command.Parameters.AddWithValue("$teacher", state.TeacherId);
            command.Parameters.AddWithValue("$date", state.Date1.ToString("yyyy-MM-dd")); command.Parameters.AddWithValue("$slot", state.Slot1Id);
            await command.ExecuteNonQueryAsync();
        }

        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        var headers = new List<string> { "Timestamp", "Email Address", "個人情報の利用目的への同意（必須）", "姓（苗字）（必須）", "名（必須）", "学年（必須）", "学校区分（1教科目）", "受講教科（1教科目）（必須）", "受講回数（1教科目）（必須）",
            $"受講不可日時（チェックしたコマは受講不可） [{state.Date1:yyyy-MM-dd}（月）]", $"受講不可日時（チェックしたコマは受講不可） [{state.Date2:yyyy-MM-dd}（月）]", "特記事項" };
        // 既に配置済みの「架空 太郎」は回答内容を変えて（受講回数3）再提出された想定。新規の
        // 「新規 次郎」は今回初めて提出した想定（ユーザー例の「期限後に追加提出した10名」に相当）。
        var assignedRow = new List<string> { "2026-09-11 0:37:00", "dummy@example.com", "同意します", "架空", "太郎", "中2", "中学校", "英語", "3", "", "", "" };
        var newcomerRow = new List<string> { "2026-09-11 0:38:00", "dummy2@example.com", "同意します", "新規", "次郎", "中2", "中学校", "英語", "2", "", "", "" };
        File.WriteAllText(studentPath, CsvLine(headers) + "\n" + CsvLine(assignedRow) + "\n" + CsvLine(newcomerRow) + "\n", new UTF8Encoding(false));
        WriteTeacherCsv(teacherPath, "架空", "花子", "", [(state.Date1, ""), (state.Date2, "")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));
        Assert.Contains(preview.Issues, issue => issue.Severity == CourseSurveyIssueSeverity.Warning && issue.PersonName == "架空 太郎" && issue.Message.Contains("既に時間割に配置されている"));

        var result = await service.ApplyAsync(state.Path, preview);
        Assert.Equal(1, result.SkippedAlreadyScheduled);
        Assert.Equal(1, result.LessonRequests);

        await using var verifyConnection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await verifyConnection.OpenAsync();
        // 配置済みだった「架空 太郎」の受講希望（受講回数1）・配置は、再提出の内容（受講回数3）に
        // よらず変更されない。
        Assert.Equal(1L, await ScalarAsync(verifyConnection, $"SELECT RequiredSessions FROM LessonRequest WHERE StudentId={state.StudentId}"));
        Assert.Equal(1L, await ScalarAsync(verifyConnection, "SELECT COUNT(*) FROM Assignment"));
        // 新規提出の「新規 次郎」は通常どおり反映される。
        Assert.Equal(2L, await ScalarAsync(verifyConnection, $"SELECT RequiredSessions FROM LessonRequest WHERE StudentId={newcomer.Id}"));
    }

    // ユーザー報告「アンケート取込をやり直したが、既に配置済みの生徒の実力テスト回答が出力へ
    // 反映されない」への対応。上記ApplyAsync_StudentAlreadyAssigned_SkipsThatStudentButApplies
    // NewSubmissionsが確認する「受講希望（教科・回数）・配置は変更されない」は維持したまま、
    // 配置そのものに影響しないAcademicTestResponseだけはUPDATEで反映し直されることを確認する。
    [Fact]
    public async Task ApplyAsync_StudentAlreadyAssigned_StillUpdatesAcademicTestResponseWithoutTouchingAssignment()
    {
        var state = await CreateStateAsync();

        await using (var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False"))
        {
            await connection.OpenAsync();
            await using var command = connection.CreateCommand();
            command.CommandText = """
                INSERT INTO LessonRequest(ProjectId,StudentId,SubjectId,RequiredSessions) VALUES(1,$student,$subject,1);
                INSERT INTO Assignment(LessonRequestId,TeacherId,OpenDateId,TimeSlotId,Source) VALUES(last_insert_rowid(),$teacher,(SELECT Id FROM OpenDate WHERE Date=$date),$slot,'cp-sat');
                """;
            command.Parameters.AddWithValue("$student", state.StudentId); command.Parameters.AddWithValue("$subject", state.SubjectId); command.Parameters.AddWithValue("$teacher", state.TeacherId);
            command.Parameters.AddWithValue("$date", state.Date1.ToString("yyyy-MM-dd")); command.Parameters.AddWithValue("$slot", state.Slot1Id);
            await command.ExecuteNonQueryAsync();
        }

        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        var headers = new List<string> { "Timestamp", "Email Address", "個人情報の利用目的への同意（必須）", "姓（苗字）（必須）", "名（必須）", "学年（必須）", "学校区分（1教科目）", "受講教科（1教科目）（必須）", "受講回数（1教科目）（必須）",
            $"受講不可日時（チェックしたコマは受講不可） [{state.Date1:yyyy-MM-dd}（月）]", $"受講不可日時（チェックしたコマは受講不可） [{state.Date2:yyyy-MM-dd}（月）]", "特記事項", "学力テスト" };
        var assignedRow = new List<string> { "2026-09-11 0:37:00", "dummy@example.com", "同意します", "架空", "太郎", "中2", "中学校", "英語", "3", "", "", "", "夏期学力テストを受験する" };
        File.WriteAllText(studentPath, CsvLine(headers) + "\n" + CsvLine(assignedRow) + "\n", new UTF8Encoding(false));
        WriteTeacherCsv(teacherPath, "架空", "花子", "", [(state.Date1, ""), (state.Date2, "")]);

        var service = new CourseSurveyImportService();
        var preview = await service.PreviewAsync(state.Path, studentPath, teacherPath);
        Assert.False(preview.HasErrors, string.Join(Environment.NewLine, preview.Issues.Select(issue => issue.Message)));

        var result = await service.ApplyAsync(state.Path, preview);
        Assert.Equal(1, result.SkippedAlreadyScheduled);

        await using var verifyConnection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await verifyConnection.OpenAsync();
        // 受講希望（受講回数1）・配置はこれまでどおり変更されない。
        Assert.Equal(1L, await ScalarAsync(verifyConnection, $"SELECT RequiredSessions FROM LessonRequest WHERE StudentId={state.StudentId}"));
        Assert.Equal(1L, await ScalarAsync(verifyConnection, "SELECT COUNT(*) FROM Assignment"));
        // だがAcademicTestResponseだけは今回の回答へ更新される。
        Assert.Equal("受験する", await ScalarStringAsync(verifyConnection, $"SELECT AcademicTestResponse FROM LessonRequest WHERE StudentId={state.StudentId}"));
    }

    [Fact]
    public async Task Apply_CalledTwiceWithDifferentAvailability_FullyReplacesPreviousData()
    {
        var state = await CreateStateAsync();
        var studentPath = Path.Combine(_directory, "student.csv");
        var teacherPath = Path.Combine(_directory, "teacher.csv");
        var service = new CourseSurveyImportService();

        WriteStudentCsv(studentPath, "架空", "太郎", "中2", "中学校", "英語", "2", "", [(state.Date1, "1 09:00-10:00"), (state.Date2, "")]);
        WriteTeacherCsv(teacherPath, "架空", "花子", "", [(state.Date1, ""), (state.Date2, "")]);
        await service.ApplyAsync(state.Path, await service.PreviewAsync(state.Path, studentPath, teacherPath));

        WriteStudentCsv(studentPath, "架空", "太郎", "中2", "中学校", "英語", "3", "", [(state.Date1, ""), (state.Date2, "2 10:10-11:10")]);
        await service.ApplyAsync(state.Path, await service.PreviewAsync(state.Path, studentPath, teacherPath));

        await using var connection = new SqliteConnection($"Data Source={state.Path};Pooling=False");
        await connection.OpenAsync();
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM LessonRequest"));
        Assert.Equal(3L, await ScalarAsync(connection, "SELECT RequiredSessions FROM LessonRequest"));
        Assert.Equal(1L, await ScalarAsync(connection, $"SELECT AvailabilityLevel FROM StudentAvailability WHERE StudentId={state.StudentId} AND OpenDateId=(SELECT Id FROM OpenDate WHERE Date='{state.Date1:yyyy-MM-dd}') AND TimeSlotId={state.Slot1Id}"));
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT AvailabilityLevel FROM StudentAvailability WHERE StudentId={state.StudentId} AND OpenDateId=(SELECT Id FROM OpenDate WHERE Date='{state.Date2:yyyy-MM-dd}') AND TimeSlotId={state.Slot2Id}"));
    }

    private static void WriteStudentCsv(string path, string surname, string given, string grade, string schoolLevel, string subject, string count, string note, (DateOnly Date, string Cell)[] unavailability)
    {
        var headers = new List<string> { "Timestamp", "Email Address", "個人情報の利用目的への同意（必須）", "姓（苗字）（必須）", "名（必須）", "学年（必須）", "学校区分（1教科目）", "受講教科（1教科目）（必須）", "受講回数（1教科目）（必須）" };
        headers.AddRange(unavailability.Select(entry => $"受講不可日時（チェックしたコマは受講不可） [{entry.Date:yyyy-MM-dd}（月）]"));
        headers.Add("特記事項");
        var values = new List<string> { "2026-09-11 0:37:00", "dummy@example.com", "同意します", surname, given, grade, schoolLevel, subject, count };
        values.AddRange(unavailability.Select(entry => entry.Cell));
        values.Add(note);
        File.WriteAllText(path, CsvLine(headers) + "\n" + CsvLine(values) + "\n", new UTF8Encoding(false));
    }

    private static void WriteTeacherCsv(string path, string surname, string given, string note, (DateOnly Date, string Cell)[] unavailability)
    {
        var headers = new List<string> { "Timestamp", "個人情報の利用目的への同意（必須）", "姓（苗字）（必須）", "名（必須）" };
        headers.AddRange(unavailability.Select(entry => $"出勤不可日時（チェックしたコマは出勤不可） [{entry.Date:yyyy-MM-dd}（月）]"));
        headers.Add("勤務に関する特記事項");
        var values = new List<string> { "2026-09-11 0:40:00", "同意します", surname, given };
        values.AddRange(unavailability.Select(entry => entry.Cell));
        values.Add(note);
        File.WriteAllText(path, CsvLine(headers) + "\n" + CsvLine(values) + "\n", new UTF8Encoding(false));
    }

    private static string CsvLine(IEnumerable<string> fields) => string.Join(",", fields.Select(CsvField));
    private static string CsvField(string value) => value.Contains(',') || value.Contains('"') ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;

    private async Task<TestState> CreateStateAsync()
    {
        Directory.CreateDirectory(_directory);
        var path = Path.Combine(_directory, $"{Guid.NewGuid():N}.jukuschedule");
        await new SqliteProjectRepository().CreateAsync(path, CourseProjectDefinition.Create(2026, CourseSeason.Summer, new DateOnly(2026, 7, 20), new DateOnly(2026, 7, 21)));
        var master = new SqliteMasterDataRepository();
        var course = new SqliteCourseSettingsRepository();
        var student = await master.SaveStudentAsync(path, new Student(0, "S-0001", "架空", "太郎", "中2"));
        var teacher = await master.SaveTeacherAsync(path, new Teacher(0, "T-0001", "架空", "花子"));
        var subject = await master.SaveSubjectAsync(path, new Subject(0, "JH_ENG", "中学校・英語", "英", "中学校", 1));
        var slot1 = await course.SaveTimeSlotAsync(path, new TimeSlot(0, "1", "1限", new TimeOnly(9, 0), new TimeOnly(10, 0), 1));
        var slot2 = await course.SaveTimeSlotAsync(path, new TimeSlot(0, "2", "2限", new TimeOnly(10, 10), new TimeOnly(11, 10), 2));
        var date1 = new DateOnly(2026, 7, 20);
        var date2 = new DateOnly(2026, 7, 21);
        await course.SaveCourseDayAsync(path, new CourseDay(date1, true, "", [slot1.Id, slot2.Id]));
        await course.SaveCourseDayAsync(path, new CourseDay(date2, true, "", [slot1.Id, slot2.Id]));
        return new TestState(path, student.Id, teacher.Id, subject.Id, slot1.Id, slot2.Id, date1, date2);
    }

    private static async Task<long> ScalarAsync(SqliteConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public void Dispose() { if (Directory.Exists(_directory)) Directory.Delete(_directory, true); }

    private sealed record TestState(string Path, long StudentId, long TeacherId, long SubjectId, long Slot1Id, long Slot2Id, DateOnly Date1, DateOnly Date2);
}
