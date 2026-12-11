using SeminarSched.Domain.MasterData;

namespace SeminarSched.Domain.Tests;

public sealed class MasterDataTests
{
    [Fact]
    public void Student_NormalizesTextAndRejectsInvalidMaximum()
    {
        var student = new Student(0, " S-001 ", " 架空 ", " 生徒 ", " 中2 ", 3, note: " memo ");
        Assert.Equal("S-001", student.ExternalId);
        Assert.Equal("架空", student.FamilyName);
        Assert.Equal("生徒", student.GivenName);
        Assert.Equal("架空 生徒", student.FullName);
        Assert.Throws<ArgumentOutOfRangeException>(() => new Student(0, "S", "Family", "Given", "中2", 0));
    }

    [Fact]
    public void Subject_RequiresPositiveSortOrderAndShortAbbreviation()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Subject(0, "MATH", "数学", "数", "中学", 0));
        // 略称は当初、Python版validate_subjectと同じ「空欄か、ちょうど1文字」という制約だったが、
        // ユーザー指摘（IME変換途中のひらがな2文字以上がMaxLengthで打ち切られ、漢字1文字へすら
        // 変換できなかった）→いったん4文字までに緩和→「4文字の制約ではなく制約をつけないで
        // ください」という指示を経て、文字数の制約自体を撤廃した（Python版からの意図的な逸脱）。
        _ = new Subject(0, "MATH", "数学", "", "中学", 1);
        _ = new Subject(0, "MATH", "数学", "数", "中学", 1);
        _ = new Subject(0, "MATH", "数学", "数学（中学受験）", "中学", 1);
    }

    [Fact]
    public void RegularLessonPriority_IsOneThroughFive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new RegularLessonProfile(0, 1, 1, null, 6));
    }

    // ユーザー要望（checkpoint201）「0.4通常授業担当設定の各行に、他優先講師を第一・第二で追加
    // できるようにしたい」への対応。RegularTeacherIdと同じ「0以下はnullへ正規化する」規則を
    // 新しい2つの代替候補フィールドにも適用する。
    [Fact]
    public void RegularLessonProfile_NormalizesNonPositiveBackupTeacherIdsToNull()
    {
        var profile = new RegularLessonProfile(0, 1, 1, null, preferredBackupTeacher1Id: 0, preferredBackupTeacher2Id: -5);
        Assert.Null(profile.PreferredBackupTeacher1Id);
        Assert.Null(profile.PreferredBackupTeacher2Id);

        var withBackups = new RegularLessonProfile(0, 1, 1, null, preferredBackupTeacher1Id: 10, preferredBackupTeacher2Id: 20);
        Assert.Equal(10, withBackups.PreferredBackupTeacher1Id);
        Assert.Equal(20, withBackups.PreferredBackupTeacher2Id);
    }

    // ユーザー要望（checkpoint201）「複数行で同じ生徒・科目があった場合、優先度の高い方をできるだけ
    // 使う」＋「他優先講師を第一・第二で追加できるようにしたい」の優先順位規則（checkpoint205で
    // CourseSurveyImportServiceとImportPageの手動追加で共通化）。実在する追加の正規担当講師を
    // 他優先候補より先に埋めること、3枠を超える分は切り捨てることを確認する。
    [Fact]
    public void LessonRequestPreferenceDerivation_FillsRealRegularTeachersBeforeBackupCandidates()
    {
        var (p1, p2, p3) = LessonRequestPreferenceDerivation.DerivePreferredTeachers([11, 12], 21, 22);
        Assert.Equal(11, p1);
        Assert.Equal(12, p2);
        Assert.Equal(21, p3);

        var (q1, q2, q3) = LessonRequestPreferenceDerivation.DerivePreferredTeachers([], 21, 22);
        Assert.Equal(21, q1);
        Assert.Equal(22, q2);
        Assert.Null(q3);

        var (r1, r2, r3) = LessonRequestPreferenceDerivation.DerivePreferredTeachers([11, 12, 13, 14], 21, 22);
        Assert.Equal(11, r1);
        Assert.Equal(12, r2);
        Assert.Equal(13, r3);
    }

    // ユーザー要望「生徒と講師の組み合わせで、絶対に同じ授業を組んではいけないNGペアを設定したい」
    // への対応。TeacherQualificationのNormalize()と同じ方針（必須の外部キーは0以下を拒否、
    // Noteは前後の空白を除去）。
    [Fact]
    public void StudentTeacherExclusion_Normalize_TrimsNoteAndRejectsMissingForeignKeys()
    {
        var normalized = new StudentTeacherExclusion(0, 1, 2, " memo ").Normalize();
        Assert.Equal("memo", normalized.Note);
        Assert.Throws<ArgumentOutOfRangeException>(() => new StudentTeacherExclusion(0, 0, 2).Normalize());
        Assert.Throws<ArgumentOutOfRangeException>(() => new StudentTeacherExclusion(0, 1, 0).Normalize());
    }

    [Theory]
    [InlineData("中2", "中3", false)]
    [InlineData("小6", "中1", false)]
    [InlineData("高2", "高3", false)]
    [InlineData("高3", "既卒", true)]
    [InlineData("既卒", "既卒", false)]
    [InlineData("不明", "不明", false)]
    public void GradeAdvancement_AdvancesOneYearAndGraduatesAfterHigh3(string current, string expected, bool expectedGraduate)
    {
        var (grade, becameGraduate) = GradeAdvancement.Advance(current);
        Assert.Equal(expected, grade);
        Assert.Equal(expectedGraduate, becameGraduate);
    }

    [Theory]
    [InlineData("数学", null, "数")]
    [InlineData("高校・数学IA", "", "数")]
    [InlineData("算数", null, "算")]
    [InlineData("英語", "", "英")]
    [InlineData("独自の科目", null, "目")]
    [InlineData("", null, "科")]
    public void SubjectAbbreviation_FallsBackToKeywordOrLastCharacterWhenShortNameIsEmpty(string displayName, string? shortName, string expected)
    {
        Assert.Equal(expected, SubjectAbbreviation.Resolve(displayName, shortName));
    }

    [Fact]
    public void SubjectAbbreviation_PrefersExplicitShortNameWhenPresent()
    {
        Assert.Equal("数", SubjectAbbreviation.Resolve("数学", "数"));
    }
}
