using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using SeminarSched.Domain.MasterData;

namespace SeminarSched.Infrastructure.Projects;

internal static class SqliteProjectSchema
{
    internal const string ProductMarker = "SeminarSched.WinUI";
    internal const int CurrentVersion = 2;

    // 性能対策: EnsureCurrentAsyncは呼び出し側（15箇所超）のほぼ全てが「projectを開く→都度新しい
    // connectionでこれを呼ぶ」構成のため、1画面の表示だけでも同じ未変更ファイルに対して何度も
    // PRAGMA table_info・CREATE TABLE・ALTER TABLE一式を繰り返し実行していた（低速なPCで体感できる
    // 遅延の原因）。同一ファイルパス・同一の最終更新日時＋サイズであれば「このprocess内では検証済み」
    // とみなして丸ごと省略する。ファイルが外部から置き換えられた場合（バックアップ復元等）はmtime/サイズ
    // が変わるため自動的に再検証される。呼び出し側の接続管理・トランザクション境界は一切変更しない。
    private static readonly ConcurrentDictionary<string, (DateTime WriteTimeUtc, long Length)> VerifiedFingerprints = new(StringComparer.OrdinalIgnoreCase);

    internal static async Task EnsureCurrentAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken = default)
    {
        var path = connection.DataSource;
        if (TryGetFingerprint(path) is { } current && VerifiedFingerprints.TryGetValue(path, out var cached) && cached == current)
        {
            return;
        }

        var version = await ReadVersionAsync(connection, cancellationToken).ConfigureAwait(false);
        if (version != CurrentVersion)
        {
            throw new InvalidDataException($"対応していないproject schema versionです: {version}");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = CompleteSchemaSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await EnsureColumnsAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await BackfillTeacherMinGapMinutesAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await BackfillInvalidSubjectShortNamesAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await BackfillFamilyGivenNameAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await DowngradeRemovedPriorityAvailabilityLevelAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await DropRemovedGroupLessonTeacherTableAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await RelaxRegularLessonProfileUniqueConstraintAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        if (TryGetFingerprint(path) is { } verified)
        {
            VerifiedFingerprints[path] = verified;
        }
    }

    private static (DateTime WriteTimeUtc, long Length)? TryGetFingerprint(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        var info = new FileInfo(path);
        return info.Exists ? (info.LastWriteTimeUtc, info.Length) : null;
    }

    // 過去のバグ（共通名簿Excel取込みが略称列を「表示名をそのまま（10文字まで）切り詰めた値」で
    // 上書きしていた）により、略称が空でも1文字でもない科目が既存プロジェクトに残っている場合がある。
    // 自己修復として、該当する科目だけをSubjectAbbreviation.Resolveで正しい1文字へ再計算する
    // （新規保存・再取込みは既に修正済みで、このメソッドは既存データの後始末専用）。
    private static async Task BackfillInvalidSubjectShortNamesAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var invalid = new List<(long Id, string DisplayName, string Code)>();
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT Id,DisplayName,Code FROM Subject WHERE length(trim(ShortName)) NOT IN (0,1);";
            await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                invalid.Add((reader.GetInt64(0), reader.GetString(1), reader.GetString(2)));
        }
        if (invalid.Count == 0) return;

        await using var update = connection.CreateCommand();
        update.Transaction = transaction;
        update.CommandText = "UPDATE Subject SET ShortName=$short WHERE Id=$id;";
        var idParameter = update.Parameters.Add("$id", SqliteType.Integer);
        var shortParameter = update.Parameters.Add("$short", SqliteType.Text);
        foreach (var (id, displayName, code) in invalid)
        {
            idParameter.Value = id;
            shortParameter.Value = SubjectAbbreviation.Resolve(displayName, null, code);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // ユーザー指示（checkpoint111）「出勤出席可能日の可能と優先がありますが...優先は削除してください」
    // への対応。既存プロジェクトのCHECK制約はSQLiteの性質上さかのぼって0〜1へ厳格化できない（既存
    // テーブルのCHECK制約はCREATE TABLE IF NOT EXISTSでは変更されない）が、新規に書き込まれることは
    // 今後無くなるため、既存データだけ2（優先）を1（可能）へ格下げしておく自己修復。
    private static async Task DowngradeRemovedPriorityAvailabilityLevelAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        foreach (var table in new[] { "StudentAvailability", "TeacherAvailability" })
        {
            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = $"UPDATE {table} SET AvailabilityLevel=1 WHERE AvailabilityLevel=2;";
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    // ユーザー指示（checkpoint117）「3.2の既存機能（担当講師の複数人チェックボックス、記録のみで
    // 自動作成・手動配置とは未連携）を廃止し、3.1の単一担当講師（任意）機能へ一元化する」への対応。
    // GroupLessonTeacherは今後どのコードからも参照されなくなるため、テーブル自体を削除する
    // （このversionはまだ公開前のbeta版で実データが存在しないため、削除して問題ない）。
    private static async Task DropRemovedGroupLessonTeacherTableAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var drop = connection.CreateCommand();
        drop.Transaction = transaction;
        drop.CommandText = "DROP TABLE IF EXISTS GroupLessonTeacher;";
        await drop.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ユーザー指示「通常授業について、複数の行で同じ氏名、科目があった場合、重複を許してください」
    // （週に2回同じ科目を受講するが、曜日によって通常担当講師が異なる生徒がいるため）への対応。
    // 当初はUNIQUE(ProjectId,StudentId,SubjectId)で「生徒・科目につき1行だけ」という制約だったが、
    // UNIQUE(ProjectId,StudentId,SubjectId,RegularTeacherId)へ緩和し、同じ生徒・科目でも通常担当
    // 講師が異なれば複数行を許すようにした（優先度が複数行の中での使用順。
    // CourseSurveyImportService.LoadRegularLessonProfilesが、優先度の高い行を「通常担当講師」、
    // 次点以下を「第1〜3希望講師」として新規LessonRequestへ割り当てる）。SQLiteはテーブル内蔵の
    // UNIQUE制約を直接変更できないため、既存プロジェクトファイルに対してはテーブルを作り直して
    // 移行する自己修復（他テーブルからRegularLessonProfileへの外部キー参照は無いため、
    // RENAME→作り直し→コピー→DROPで安全に行える）。
    private static async Task RelaxRegularLessonProfileUniqueConstraintAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        string? currentSql;
        await using (var select = connection.CreateCommand())
        {
            select.Transaction = transaction;
            select.CommandText = "SELECT sql FROM sqlite_master WHERE type='table' AND name='RegularLessonProfile';";
            currentSql = (string?)await select.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
        if (currentSql is null || currentSql.Contains("StudentId, SubjectId, RegularTeacherId", StringComparison.Ordinal))
        {
            return; // テーブルが無い（新規作成前）、または既に新しい制約へ移行済み。
        }

        // この時点でのRegularLessonProfile_oldは、EnsureColumnsAsyncが本メソッドより先に実行
        // される関係上、PreferredBackupTeacher1/2Idが既にALTER TABLEで追加済みのことがある
        // （新しい2列を追加したv1.16.0以降に初めて開く、旧UNIQUE制約の古いプロジェクトファイルの
        // ケース）。無ければ列自体が存在しないため、INSERT INTO...SELECTの列リストを両テーブルで
        // 揃えるのではなく、"SELECT *"相当で全列をそのまま引き継ぎ、無い列はCREATE TABLE側の
        // DEFAULT（NULL）で埋める方式にはできない（SQLiteのINSERT INTO target(cols) SELECT...は
        // 列数一致が必要）ため、新テーブル側に先に新2列を含めておき、古いテーブル側に無い場合は
        // 明示的にNULLを補ってSELECTする。
        bool hasBackupColumns;
        await using (var checkColumns = connection.CreateCommand())
        {
            checkColumns.Transaction = transaction;
            checkColumns.CommandText = "SELECT COUNT(*) FROM pragma_table_info('RegularLessonProfile') WHERE name='PreferredBackupTeacher1Id';";
            hasBackupColumns = Convert.ToInt64(await checkColumns.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)) > 0;
        }
        var backupSelectExpr = hasBackupColumns
            ? "PreferredBackupTeacher1Id, PreferredBackupTeacher2Id"
            : "NULL, NULL";

        await using var rebuild = connection.CreateCommand();
        rebuild.Transaction = transaction;
        rebuild.CommandText = $"""
            ALTER TABLE RegularLessonProfile RENAME TO RegularLessonProfile_old;
            CREATE TABLE RegularLessonProfile (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
                StudentId INTEGER NOT NULL REFERENCES Student(Id) ON DELETE CASCADE,
                SubjectId INTEGER NOT NULL REFERENCES Subject(Id) ON DELETE CASCADE,
                RegularTeacherId INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL,
                RegularTeacherPriority INTEGER NOT NULL DEFAULT 3 CHECK (RegularTeacherPriority BETWEEN 1 AND 5),
                OneToOneRequired INTEGER NOT NULL DEFAULT 0 CHECK (OneToOneRequired IN (0, 1)),
                Note TEXT NOT NULL DEFAULT '',
                PreferredBackupTeacher1Id INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL,
                PreferredBackupTeacher2Id INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL,
                UNIQUE (ProjectId, StudentId, SubjectId, RegularTeacherId)
            );
            INSERT INTO RegularLessonProfile (Id, ProjectId, StudentId, SubjectId, RegularTeacherId, RegularTeacherPriority, OneToOneRequired, Note, PreferredBackupTeacher1Id, PreferredBackupTeacher2Id)
                SELECT Id, ProjectId, StudentId, SubjectId, RegularTeacherId, RegularTeacherPriority, OneToOneRequired, Note, {backupSelectExpr} FROM RegularLessonProfile_old;
            DROP TABLE RegularLessonProfile_old;
            """;
        await rebuild.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<int> ReadVersionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT SchemaVersion FROM ApplicationMetadata WHERE Id=1 AND Product=$product;";
        command.Parameters.AddWithValue("$product", ProductMarker);
        object? value;
        try
        {
            value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            // Not every .jukuschedule-shaped file is one of ours: the Python reference app's own
            // files (and any unrelated/corrupt SQLite file) predate this table entirely.
            throw new InvalidDataException("このファイルはSeminarSched.WinUIのprojectファイルではありません。Python版projectのcopy-importは未実装です。");
        }
        if (value is null or DBNull)
        {
            throw new InvalidDataException("現在のWinUI projectではありません。");
        }

        return Convert.ToInt32(value);
    }

    internal static async Task MigrateV1ToV2Async(
        SqliteConnection connection,
        CancellationToken cancellationToken = default)
    {
        var version = await ReadVersionAsync(connection, cancellationToken).ConfigureAwait(false);
        if (version == CurrentVersion)
        {
            await EnsureCurrentAsync(connection, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (version != 1)
        {
            throw new InvalidDataException($"対応していないproject schema versionです: {version}");
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)transaction;
        command.CommandText = CompleteSchemaSql;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await EnsureColumnsAsync(connection, (SqliteTransaction)transaction, cancellationToken).ConfigureAwait(false);
        command.CommandText = "UPDATE ApplicationMetadata SET SchemaVersion=$version WHERE Id=1; PRAGMA user_version=2;";
        command.Parameters.Clear();
        command.Parameters.AddWithValue("$version", CurrentVersion);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task EnsureColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "RegularTeacherId", "INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "RegularTeacherPriority", "INTEGER NOT NULL DEFAULT 1 CHECK(RegularTeacherPriority BETWEEN 1 AND 5)", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "PreferredTeacher1Id", "INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "PreferredTeacher2Id", "INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "PreferredTeacher3Id", "INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "OneToOneRequired", "INTEGER NOT NULL DEFAULT 0 CHECK(OneToOneRequired IN(0,1))", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "MaxConsecutiveSlotsOverride", "INTEGER CHECK(MaxConsecutiveSlotsOverride IS NULL OR MaxConsecutiveSlotsOverride>0)", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "AllowGapOverride", "INTEGER CHECK(AllowGapOverride IS NULL OR AllowGapOverride IN(0,1))", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "Note", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        // ユーザー要望「実力テストを受験するに「はい」と答えた人には出力xlsxの受験する・受験しない
        // 欄へ反映してほしい」への対応。アンケート（③アンケート取込）の「学力テスト」設問の回答
        // （受験する／受験しない／対象外（小1～小3・高校生）のいずれか、または未回答なら空文字列）を
        // CourseSurveyImportService.InsertLessonRequestが生徒の全LessonRequest行へ同一の値で書き込む
        // （特記事項のNoteと同じ「生徒単位の値をLessonRequestへ複製する」既存の設計を踏襲した。
        // この値はSqliteMasterDataRepositoryのLessonRequest CRUD（手動の受講希望編集フォーム）では
        // 一切読み書きしないため、既存のON CONFLICT DO UPDATEで上書き・消去されない）。
        await AddColumnIfMissingAsync(connection, transaction, "LessonRequest", "AcademicTestResponse", "TEXT NOT NULL DEFAULT ''", cancellationToken);

        await AddColumnIfMissingAsync(connection, transaction, "Assignment", "SessionIndex", "INTEGER NOT NULL DEFAULT 1 CHECK(SessionIndex>0)", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "Assignment", "OptimizationRunId", "INTEGER REFERENCES OptimizationRun(Id) ON DELETE SET NULL", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "Assignment", "IsManual", "INTEGER NOT NULL DEFAULT 0 CHECK(IsManual IN(0,1))", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "Assignment", "Note", "TEXT NOT NULL DEFAULT ''", cancellationToken);

        // ホーム画面「新しい講習プロジェクト」の「集団授業の日程を考慮する」チェックボックス（既定オフ）。
        // オンの場合のみ③アンケート取込みに3.1/3.2（集団授業クラスの登録・受講登録）を表示する。
        await AddColumnIfMissingAsync(connection, transaction, "CourseProject", "ConsiderGroupLessons", "INTEGER NOT NULL DEFAULT 0 CHECK(ConsiderGroupLessons IN(0,1))", cancellationToken);

        // クラスは科目も持つ（①設定のSubjectマスタとは独立した自由入力）。既存行は空文字列のままになるが、
        // ドメイン型（GroupLessonClass）は空文字列を許容するため読み戻しでは壊れず、3.1画面での保存時に
        // 入力を促す。
        await AddColumnIfMissingAsync(connection, transaction, "GroupLessonClass", "Subject", "TEXT NOT NULL DEFAULT ''", cancellationToken);

        // checkpoint95で追加したSchedulingPolicyテーブル（CREATE TABLE IF NOT EXISTSは新規プロジェクト
        // にしか列を追加しないため、v0.7.4〜v0.7.5時点で既にプロジェクトを作成済みのユーザーにも
        // この新しい列が届くよう、既存テーブルへのALTER TABLEでも追加する）。
        await AddColumnIfMissingAsync(connection, transaction, "SchedulingPolicy", "ContinueBeyondNominalTimeIfIncomplete", "INTEGER NOT NULL DEFAULT 1 CHECK(ContinueBeyondNominalTimeIfIncomplete IN(0,1))", cancellationToken);

        // ユーザー要望（checkpoint104）「講師の出勤日について、考慮しない・できるだけ減らす・分散する、
        // を追加してほしい」。既存プロジェクトにも同じ理由でALTER TABLEで届ける。
        await AddColumnIfMissingAsync(connection, transaction, "SchedulingPolicy", "TeacherAttendanceDaysPreference", "INTEGER NOT NULL DEFAULT 0 CHECK(TeacherAttendanceDaysPreference BETWEEN 0 AND 2)", cancellationToken);

        // ユーザー要望（checkpoint107）「同一講師が同一生徒を連続コマで担当するのを避ける/優遇する
        // について...『考慮しない』と『できるだけ連続にする』にして」。既存プロジェクトにも同じ理由で
        // ALTER TABLEで届ける。
        await AddColumnIfMissingAsync(connection, transaction, "SchedulingPolicy", "TeacherStudentConsecutivePreference", "INTEGER NOT NULL DEFAULT 0 CHECK(TeacherStudentConsecutivePreference BETWEEN 0 AND 1)", cancellationToken);

        // ユーザー要望（checkpoint123）「自動作成のオプション機能（探索方針）について、この優先度を
        // 変えられるようにしたい」。7つの探索方針（SchedulingPolicyDimension、0=TeacherCountPerDay・
        // 1=TeacherLoadBalance・2=StudentAttendanceDays・3=TeacherAttendanceDays・4=PairingSize・
        // 5=TimeOfDay・6=TeacherStudentConsecutive）を優先度の高い順にカンマ区切りで並べたもの。
        // 既定値'2,3,4,6,0,1,5'は、この機能を導入する以前に内部で固定されていた重み付けの大小関係
        // （SchedulingPolicy.DefaultPreferenceOrderと同一）と一致させてあるため、既存プロジェクトにも
        // 同じ理由でALTER TABLEで届けても挙動は変わらない。
        await AddColumnIfMissingAsync(connection, transaction, "SchedulingPolicy", "PreferenceOrder", "TEXT NOT NULL DEFAULT '2,3,4,6,0,1,5'", cancellationToken);

        // ユーザー要望（checkpoint112）「集団授業のクラスに担当講師（任意）を割り当て、その日時に
        // 個別授業を持てないようにブロックし、全体時間割にはその講師のその時間を『集団』と表示して
        // ほしい」への対応。既存プロジェクトにも同じ理由でALTER TABLEで届ける。
        await AddColumnIfMissingAsync(connection, transaction, "GroupLessonClass", "TeacherId", "INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL", cancellationToken);
        // TeacherUnavailabilityは④時間割編集の手動「出勤不可」指定と共有するテーブルのため、上の
        // 担当講師割り当てから自動生成した行だけを後から正しく取り消せるよう、由来を記録する
        // （'manual'=手動指定、'group_lesson'=集団授業の担当講師割り当てから自動生成）。
        await AddColumnIfMissingAsync(connection, transaction, "TeacherUnavailability", "Source", "TEXT NOT NULL DEFAULT 'manual' CHECK(Source IN('manual','group_lesson'))", cancellationToken);

        // ユーザー要望（checkpoint145）「生徒や講師の氏名...苗字と名前をわけてかいてください。
        // 姓と名を分けて保存」。既存プロジェクトにも同じ理由でALTER TABLEで届ける。CHECK制約は
        // ALTER TABLE ADD COLUMNの直後は既存行がDEFAULT値（空文字列）を持つため、ここでは付けず
        // （空文字列はCHECKに違反する）、直後のBackfillFamilyGivenNameAsyncで正しい値へ埋めた後も
        // C#側（Student/Teacherレコードのコンストラクタ検証）でのみ保証する。
        await AddColumnIfMissingAsync(connection, transaction, "Student", "FamilyName", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "Student", "GivenName", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "Teacher", "FamilyName", "TEXT NOT NULL DEFAULT ''", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "Teacher", "GivenName", "TEXT NOT NULL DEFAULT ''", cancellationToken);

        // ユーザー要望（checkpoint155）「集団授業と個別指導の間の空き時間の最小値を指定させる。
        // 負数も入力可とする。個別指導の時間を5分くらいずらせば集団授業クラスに参加できるとした場合、
        // マイナス値を設定しておけば個別指導に入ることが可能になる」への対応。
        // RecomputeTeacherBlocksForClassAsyncの重なり判定（講師のTeacherUnavailability自動生成）で、
        // 集団授業の開講時間帯をこの分だけ前後に広げる（正の値）／狭める（負の値）ために使う。
        // 既存プロジェクトにも同じ理由でALTER TABLEで届ける。
        await AddColumnIfMissingAsync(connection, transaction, "GroupLessonClass", "MinGapMinutes", "INTEGER NOT NULL DEFAULT 0", cancellationToken);

        // ユーザー要望（checkpoint156）「集団授業と個別指導の間の空き時間の最小値について、講師側と
        // 生徒側で分けてほしい」への対応。checkpoint155のMinGapMinutes（講師側にしか効果が無かった）
        // をTeacherMinGapMinutes（講師側）・StudentMinGapMinutes（生徒側、新規）へ分割する。
        // 既存プロジェクトにも同じ理由でALTER TABLEで届ける。
        await AddColumnIfMissingAsync(connection, transaction, "GroupLessonClass", "TeacherMinGapMinutes", "INTEGER NOT NULL DEFAULT 0", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "GroupLessonClass", "StudentMinGapMinutes", "INTEGER NOT NULL DEFAULT 0", cancellationToken);

        // ユーザー要望「講師の一日最低コマ数を設定できるようにしましょう。デフォルトは1で、2にすると、
        // 一日に2コマは確定で入れなければならない」への対応。既存プロジェクトにも同じ理由でALTER
        // TABLEで届ける（既定1は「制約なし」と同義のため、既存プロジェクトの挙動は変わらない）。
        await AddColumnIfMissingAsync(connection, transaction, "SchedulingPolicy", "MinDailyLessonsPerTeacher", "INTEGER NOT NULL DEFAULT 1 CHECK(MinDailyLessonsPerTeacher BETWEEN 1 AND 10)", cancellationToken);

        // ユーザー要望（checkpoint201）「0.4通常授業担当設定の各行に、他優先講師を第一・第二で
        // 追加できるようにしたい」への対応。v1.3.0の複数行機構（同じ生徒・科目でも通常担当講師が
        // 異なれば複数行を許す）はそのまま残し、各行に追加する任意の代替候補2名。既存プロジェクトにも
        // 同じ理由でALTER TABLEで届ける。
        // 重要: この直後に実行されるRelaxRegularLessonProfileUniqueConstraintAsyncは、旧い狭い
        // UNIQUE制約のプロジェクトファイルに対してテーブルを作り直す（RENAME→CREATE→INSERT→DROP）。
        // その作り直し後のCREATE TABLE・INSERT INTOのSQLにもこの2列を含めてあるため、ここで先に
        // ALTER TABLEしても、未移行のファイルで値が失われることはない。
        await AddColumnIfMissingAsync(connection, transaction, "RegularLessonProfile", "PreferredBackupTeacher1Id", "INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL", cancellationToken);
        await AddColumnIfMissingAsync(connection, transaction, "RegularLessonProfile", "PreferredBackupTeacher2Id", "INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL", cancellationToken);
    }

    // 旧MinGapMinutes（checkpoint155、講師側にしか効果が無かった）に値が入ったまま運用していた
    // 既存プロジェクトのための自己修復バックフィル。TeacherMinGapMinutesへ値を移し、旧列は0へ
    // 戻して以後は未使用の列として残す（列削除は行わない。他の列と同じ既定の移行方針）。
    // MinGapMinutes<>0の行だけを対象にするため、一度移行すれば再実行されない。
    private static async Task BackfillTeacherMinGapMinutesAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "UPDATE GroupLessonClass SET TeacherMinGapMinutes=MinGapMinutes, MinGapMinutes=0 WHERE MinGapMinutes<>0;";
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    // ユーザー要望（checkpoint145）「姓と名を分けて保存」で追加したFamilyName/GivenName列を、
    // 既存プロジェクトの生徒・講師については旧来の単一Name列から自己修復で埋める。分割規則は
    // SharedRosterWorkbookWriter.SplitNameと完全に同じ（最初の半角スペースで分割、無ければ全体を
    // 姓としGivenNameは空文字列のまま）。FamilyNameが空文字列（=ALTER TABLE直後の初期値、まだ
    // 一度もこのバックフィルを通っていない）の行だけを対象にする。
    private static async Task BackfillFamilyGivenNameAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        foreach (var table in new[] { "Student", "Teacher" })
        {
            var pending = new List<(long Id, string Name)>();
            await using (var select = connection.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = $"SELECT Id,Name FROM {table} WHERE FamilyName='';";
                await using var reader = await select.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    pending.Add((reader.GetInt64(0), reader.GetString(1)));
            }
            if (pending.Count == 0) continue;

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = $"UPDATE {table} SET FamilyName=$family, GivenName=$given WHERE Id=$id;";
            var idParameter = update.Parameters.Add("$id", SqliteType.Integer);
            var familyParameter = update.Parameters.Add("$family", SqliteType.Text);
            var givenParameter = update.Parameters.Add("$given", SqliteType.Text);
            foreach (var (id, name) in pending)
            {
                var spaceIndex = name.IndexOf(' ');
                idParameter.Value = id;
                familyParameter.Value = spaceIndex < 0 ? name : name[..spaceIndex];
                givenParameter.Value = spaceIndex < 0 ? "" : name[(spaceIndex + 1)..];
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static async Task AddColumnIfMissingAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        string column,
        string definition,
        CancellationToken cancellationToken)
    {
        await using var info = connection.CreateCommand();
        info.Transaction = transaction;
        info.CommandText = $"PRAGMA table_info({table});";
        await using var reader = await info.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        await reader.DisposeAsync().ConfigureAwait(false);
        await using var alter = connection.CreateCommand();
        alter.Transaction = transaction;
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private const string CompleteSchemaSql = """
        CREATE TABLE IF NOT EXISTS LessonRequest (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            StudentId INTEGER NOT NULL REFERENCES Student(Id) ON DELETE RESTRICT,
            SubjectId INTEGER NOT NULL REFERENCES Subject(Id) ON DELETE RESTRICT,
            RequiredSessions INTEGER NOT NULL CHECK(RequiredSessions>0),
            RegularTeacherId INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL,
            RegularTeacherPriority INTEGER NOT NULL DEFAULT 1 CHECK(RegularTeacherPriority BETWEEN 1 AND 5),
            PreferredTeacher1Id INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL,
            PreferredTeacher2Id INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL,
            PreferredTeacher3Id INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL,
            OneToOneRequired INTEGER NOT NULL DEFAULT 0 CHECK(OneToOneRequired IN(0,1)),
            MaxConsecutiveSlotsOverride INTEGER CHECK(MaxConsecutiveSlotsOverride IS NULL OR MaxConsecutiveSlotsOverride>0),
            AllowGapOverride INTEGER CHECK(AllowGapOverride IS NULL OR AllowGapOverride IN(0,1)),
            Note TEXT NOT NULL DEFAULT '',
            AcademicTestResponse TEXT NOT NULL DEFAULT '',
            UNIQUE(ProjectId,StudentId,SubjectId)
        );
        CREATE TABLE IF NOT EXISTS TeacherUnavailability (
            TeacherId INTEGER NOT NULL REFERENCES Teacher(Id) ON DELETE CASCADE,
            OpenDateId INTEGER NOT NULL REFERENCES OpenDate(Id) ON DELETE CASCADE,
            TimeSlotId INTEGER NOT NULL REFERENCES TimeSlot(Id) ON DELETE CASCADE,
            Source TEXT NOT NULL DEFAULT 'manual' CHECK(Source IN('manual','group_lesson')),
            PRIMARY KEY(TeacherId,OpenDateId,TimeSlotId)
        );
        CREATE TABLE IF NOT EXISTS StudentAvailability (
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            StudentId INTEGER NOT NULL REFERENCES Student(Id) ON DELETE CASCADE,
            OpenDateId INTEGER NOT NULL REFERENCES OpenDate(Id) ON DELETE CASCADE,
            TimeSlotId INTEGER NOT NULL REFERENCES TimeSlot(Id) ON DELETE CASCADE,
            AvailabilityLevel INTEGER NOT NULL CHECK(AvailabilityLevel BETWEEN 0 AND 1),
            PRIMARY KEY(ProjectId,StudentId,OpenDateId,TimeSlotId)
        );
        -- ユーザー要望（checkpoint156）「集団授業と個別指導の間の空き時間の最小値を講師側と生徒側で
        -- 分けてほしい」への対応。TeacherUnavailabilityの生徒版。StudentAvailability（アンケート出欠、
        -- 未回答なら既定で出席可の緩い規約）とは別の、常に絶対的にブロックするテーブルとして新設する
        -- （TeacherAvailability/TeacherUnavailabilityの関係と同じ設計。詳細はSqliteGroupLessonService.
        -- RecomputeStudentBlocksForClassAsync参照）。
        CREATE TABLE IF NOT EXISTS StudentUnavailability (
            StudentId INTEGER NOT NULL REFERENCES Student(Id) ON DELETE CASCADE,
            OpenDateId INTEGER NOT NULL REFERENCES OpenDate(Id) ON DELETE CASCADE,
            TimeSlotId INTEGER NOT NULL REFERENCES TimeSlot(Id) ON DELETE CASCADE,
            Source TEXT NOT NULL DEFAULT 'group_lesson' CHECK(Source IN('group_lesson')),
            PRIMARY KEY(StudentId,OpenDateId,TimeSlotId)
        );
        -- GroupLessonTeacherBlockの生徒版。どの(生徒,日時,コマ)ブロックがどのクラス由来かを記録し、
        -- 受講登録解除・開講日程削除・空き時間設定変更時に、このクラス由来の分だけ正しく取り消せる
        -- ようにする。
        CREATE TABLE IF NOT EXISTS GroupLessonStudentBlock (
            ClassId INTEGER NOT NULL REFERENCES GroupLessonClass(Id) ON DELETE CASCADE,
            StudentId INTEGER NOT NULL REFERENCES Student(Id) ON DELETE CASCADE,
            OpenDateId INTEGER NOT NULL REFERENCES OpenDate(Id) ON DELETE CASCADE,
            TimeSlotId INTEGER NOT NULL REFERENCES TimeSlot(Id) ON DELETE CASCADE,
            PRIMARY KEY(ClassId,StudentId,OpenDateId,TimeSlotId)
        );
        CREATE TABLE IF NOT EXISTS TeacherAvailability (
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            TeacherId INTEGER NOT NULL REFERENCES Teacher(Id) ON DELETE CASCADE,
            OpenDateId INTEGER NOT NULL REFERENCES OpenDate(Id) ON DELETE CASCADE,
            TimeSlotId INTEGER NOT NULL REFERENCES TimeSlot(Id) ON DELETE CASCADE,
            AvailabilityLevel INTEGER NOT NULL CHECK(AvailabilityLevel BETWEEN 0 AND 1),
            PRIMARY KEY(ProjectId,TeacherId,OpenDateId,TimeSlotId)
        );
        CREATE TABLE IF NOT EXISTS ImportBatch (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            ImportType TEXT NOT NULL,
            SourceFileName TEXT NOT NULL,
            ImportedUtc TEXT NOT NULL,
            RowCount INTEGER NOT NULL CHECK(RowCount>=0),
            SuccessCount INTEGER NOT NULL CHECK(SuccessCount>=0),
            WarningCount INTEGER NOT NULL CHECK(WarningCount>=0),
            ErrorCount INTEGER NOT NULL CHECK(ErrorCount>=0),
            MappingJson TEXT NOT NULL DEFAULT '{}'
        );
        CREATE TABLE IF NOT EXISTS ImportSourceSnapshot (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            ImportType TEXT NOT NULL,
            SourceFileName TEXT NOT NULL,
            Content BLOB NOT NULL,
            Sha256 TEXT NOT NULL,
            SizeBytes INTEGER NOT NULL CHECK(SizeBytes>=0),
            ImportedUtc TEXT NOT NULL,
            UNIQUE(ProjectId,ImportType)
        );
        CREATE TABLE IF NOT EXISTS ValidationIssue (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            Severity TEXT NOT NULL CHECK(Severity IN('error','warning','info')),
            IssueType TEXT NOT NULL,
            EntityType TEXT NOT NULL,
            EntityId TEXT,
            Message TEXT NOT NULL,
            DetailsJson TEXT NOT NULL DEFAULT '{}',
            Resolved INTEGER NOT NULL DEFAULT 0 CHECK(Resolved IN(0,1)),
            CreatedUtc TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS AuditLog (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            TimestampUtc TEXT NOT NULL,
            Action TEXT NOT NULL,
            EntityType TEXT NOT NULL,
            EntityId TEXT NOT NULL,
            BeforeJson TEXT,
            AfterJson TEXT,
            Reason TEXT,
            Source TEXT NOT NULL CHECK(Source IN('system','manual','automatic','undo','redo','import')),
            OperationId TEXT
        );
        CREATE TABLE IF NOT EXISTS OptimizationRun (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            StartedUtc TEXT NOT NULL,
            FinishedUtc TEXT,
            Status TEXT NOT NULL CHECK(Status IN('running','completed','cancelled','failed')),
            SolverStatus TEXT NOT NULL DEFAULT 'UNKNOWN',
            QualityLevel INTEGER NOT NULL DEFAULT 3 CHECK(QualityLevel BETWEEN 1 AND 5),
            TimeLimitSeconds INTEGER NOT NULL CHECK(TimeLimitSeconds>0),
            ObjectiveSummaryJson TEXT NOT NULL DEFAULT '{}',
            UnassignedCount INTEGER NOT NULL DEFAULT 0 CHECK(UnassignedCount>=0),
            WarningCount INTEGER NOT NULL DEFAULT 0 CHECK(WarningCount>=0),
            InputSnapshotJson TEXT NOT NULL DEFAULT '{}',
            ResultSnapshotJson TEXT NOT NULL DEFAULT '{}',
            RandomSeed INTEGER NOT NULL DEFAULT 0,
            ElapsedSeconds REAL
        );
        CREATE TABLE IF NOT EXISTS Assignment (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            LessonRequestId INTEGER NOT NULL REFERENCES LessonRequest(Id) ON DELETE CASCADE,
            TeacherId INTEGER NOT NULL REFERENCES Teacher(Id) ON DELETE RESTRICT,
            OpenDateId INTEGER NOT NULL REFERENCES OpenDate(Id) ON DELETE RESTRICT,
            TimeSlotId INTEGER NOT NULL REFERENCES TimeSlot(Id) ON DELETE RESTRICT,
            IsLocked INTEGER NOT NULL DEFAULT 0 CHECK(IsLocked IN(0,1)),
            Source TEXT NOT NULL,
            SessionIndex INTEGER NOT NULL DEFAULT 1 CHECK(SessionIndex>0),
            OptimizationRunId INTEGER REFERENCES OptimizationRun(Id) ON DELETE SET NULL,
            IsManual INTEGER NOT NULL DEFAULT 0 CHECK(IsManual IN(0,1)),
            Note TEXT NOT NULL DEFAULT '',
            UNIQUE(LessonRequestId,OpenDateId,TimeSlotId)
        );
        CREATE TABLE IF NOT EXISTS OutputSetting (
            ProjectId INTEGER PRIMARY KEY REFERENCES CourseProject(Id) ON DELETE CASCADE,
            PaperSize TEXT NOT NULL DEFAULT 'A4',
            Orientation TEXT NOT NULL DEFAULT 'landscape',
            VisibleFieldsJson TEXT NOT NULL DEFAULT '{}',
            DaysPerPage INTEGER NOT NULL DEFAULT 7 CHECK(DaysPerPage BETWEEN 1 AND 7),
            TeacherColumnsPerPage INTEGER NOT NULL DEFAULT 10 CHECK(TeacherColumnsPerPage BETWEEN 1 AND 20),
            FontSize REAL NOT NULL DEFAULT 9 CHECK(FontSize BETWEEN 5 AND 18),
            MarginMm REAL NOT NULL DEFAULT 8 CHECK(MarginMm BETWEEN 0 AND 30),
            FileNamePattern TEXT NOT NULL DEFAULT '{title}_{kind}',
            DefaultOutputDirectory TEXT,
            StudentPageMode TEXT NOT NULL DEFAULT 'one_per_page',
            CsvWithBom INTEGER NOT NULL DEFAULT 1 CHECK(CsvWithBom IN(0,1)),
            StyleRulesJson TEXT NOT NULL DEFAULT '{}'
        );
        CREATE TABLE IF NOT EXISTS GroupLessonClass (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            Name TEXT NOT NULL CHECK(length(trim(Name))>0),
            Grade TEXT NOT NULL CHECK(length(trim(Grade))>0),
            AllowOtherGrades INTEGER NOT NULL DEFAULT 0 CHECK(AllowOtherGrades IN(0,1)),
            Active INTEGER NOT NULL DEFAULT 1 CHECK(Active IN(0,1)),
            TeacherId INTEGER REFERENCES Teacher(Id) ON DELETE SET NULL,
            MinGapMinutes INTEGER NOT NULL DEFAULT 0,
            TeacherMinGapMinutes INTEGER NOT NULL DEFAULT 0,
            StudentMinGapMinutes INTEGER NOT NULL DEFAULT 0,
            UNIQUE(ProjectId,Name)
        );
        CREATE TABLE IF NOT EXISTS GroupLessonSession (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ClassId INTEGER NOT NULL REFERENCES GroupLessonClass(Id) ON DELETE CASCADE,
            OpenDateId INTEGER NOT NULL REFERENCES OpenDate(Id) ON DELETE CASCADE,
            StartTime TEXT NOT NULL,
            EndTime TEXT NOT NULL CHECK(EndTime>StartTime),
            UNIQUE(ClassId,OpenDateId,StartTime,EndTime)
        );
        CREATE TABLE IF NOT EXISTS GroupLessonEnrollment (
            ClassId INTEGER NOT NULL REFERENCES GroupLessonClass(Id) ON DELETE CASCADE,
            StudentId INTEGER NOT NULL REFERENCES Student(Id) ON DELETE CASCADE,
            PRIMARY KEY(ClassId,StudentId)
        );
        CREATE TABLE IF NOT EXISTS GroupLessonTeacherBlock (
            ClassId INTEGER NOT NULL REFERENCES GroupLessonClass(Id) ON DELETE CASCADE,
            TeacherId INTEGER NOT NULL REFERENCES Teacher(Id) ON DELETE CASCADE,
            OpenDateId INTEGER NOT NULL REFERENCES OpenDate(Id) ON DELETE CASCADE,
            TimeSlotId INTEGER NOT NULL REFERENCES TimeSlot(Id) ON DELETE CASCADE,
            PRIMARY KEY(ClassId,OpenDateId,TimeSlotId)
        );
        CREATE TABLE IF NOT EXISTS SchedulingPolicy (
            ProjectId INTEGER PRIMARY KEY REFERENCES CourseProject(Id) ON DELETE CASCADE,
            MaxStudentsPerTeacher INTEGER NOT NULL DEFAULT 2 CHECK(MaxStudentsPerTeacher BETWEEN 1 AND 10),
            TeacherCountPerDayPreference INTEGER NOT NULL DEFAULT 0 CHECK(TeacherCountPerDayPreference BETWEEN 0 AND 2),
            TeacherLoadBalancePreference INTEGER NOT NULL DEFAULT 0 CHECK(TeacherLoadBalancePreference BETWEEN 0 AND 1),
            StudentAttendanceDaysPreference INTEGER NOT NULL DEFAULT 0 CHECK(StudentAttendanceDaysPreference BETWEEN 0 AND 2),
            TeacherAttendanceDaysPreference INTEGER NOT NULL DEFAULT 0 CHECK(TeacherAttendanceDaysPreference BETWEEN 0 AND 2),
            PairingSizePreference INTEGER NOT NULL DEFAULT 0 CHECK(PairingSizePreference BETWEEN 0 AND 2),
            TimeOfDayPreference INTEGER NOT NULL DEFAULT 0 CHECK(TimeOfDayPreference BETWEEN 0 AND 2),
            TeacherStudentConsecutivePreference INTEGER NOT NULL DEFAULT 0 CHECK(TeacherStudentConsecutivePreference BETWEEN 0 AND 1),
            MaxConcurrentSeats INTEGER NOT NULL DEFAULT 0 CHECK(MaxConcurrentSeats >= 0),
            ContinueBeyondNominalTimeIfIncomplete INTEGER NOT NULL DEFAULT 1 CHECK(ContinueBeyondNominalTimeIfIncomplete IN(0,1)),
            PreferenceOrder TEXT NOT NULL DEFAULT '2,3,4,6,0,1,5',
            MinDailyLessonsPerTeacher INTEGER NOT NULL DEFAULT 1 CHECK(MinDailyLessonsPerTeacher BETWEEN 1 AND 10)
        );
        -- ユーザー要望「受講希望にまだない生徒を新規で追加する場合、出欠を編集しなければ時間割に
        -- 配置されないという警告を出してほしい。毎回は煩わしいので『しばらく表示しない』を付けて
        -- 1週間後にまた出す」への対応。プロジェクトにつき1行だけの単純なスヌーズ状態。
        -- NewLessonRequestWarningSnoozedUntilUtcがNULL、または現在時刻より過去なら警告を表示する。
        CREATE TABLE IF NOT EXISTS ImportPageReminderState (
            ProjectId INTEGER PRIMARY KEY REFERENCES CourseProject(Id) ON DELETE CASCADE,
            NewLessonRequestWarningSnoozedUntilUtc TEXT
        );
        -- ユーザー要望「生徒と講師の組み合わせで、絶対に同じ授業を組んではいけないNGペアを設定
        -- したい」への対応。TeacherQualificationと対になる「配置してはいけない」ハード制約。
        -- このプロジェクトのDBファイル内に閉じたデータ（StudentTeacherExclusion.csのコメント
        -- 参照）で、①設定の新タブ（①-6 生徒・講師NGリスト）から編集する。
        CREATE TABLE IF NOT EXISTS StudentTeacherExclusion (
            Id INTEGER PRIMARY KEY AUTOINCREMENT,
            ProjectId INTEGER NOT NULL REFERENCES CourseProject(Id) ON DELETE CASCADE,
            StudentId INTEGER NOT NULL REFERENCES Student(Id) ON DELETE CASCADE,
            TeacherId INTEGER NOT NULL REFERENCES Teacher(Id) ON DELETE CASCADE,
            Note TEXT NOT NULL DEFAULT '',
            UNIQUE(ProjectId,StudentId,TeacherId)
        );
        CREATE INDEX IF NOT EXISTS IX_AuditLog_Project_Timestamp ON AuditLog(ProjectId,TimestampUtc);
        CREATE INDEX IF NOT EXISTS IX_ValidationIssue_Project_Resolved ON ValidationIssue(ProjectId,Resolved,Severity);
        CREATE INDEX IF NOT EXISTS IX_OptimizationRun_Project_Started ON OptimizationRun(ProjectId,StartedUtc);
        """;
}
