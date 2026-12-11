namespace SeminarSched.Domain.MasterData;

/// <summary>
/// 受講希望（LessonRequest）の第1〜3希望講師（PreferredTeacher1〜3Id）を、同じ生徒・科目の
/// 通常授業担当設定（RegularLessonProfile）の複数行と他優先候補（PreferredBackupTeacher1/2Id）
/// から導出する規則。アンケート取込一括反映（CourseSurveyImportService）と、③アンケート取込
/// タブでの受講希望の個別追加・編集（ImportPage、受講希望にまだ無い行を手動で追加する場合）の
/// 両方で同じ規則を使うために共通化した（checkpoint205。以前は手動追加した行だけ自動導出を
/// 経由せず、PreferredTeacher1〜3Idが常にnullのままになっていた）。
///
/// 優先順位は「実在する追加の正規担当講師（通常担当講師以外の行）を先に埋め、残り枠だけを
/// 他優先候補で埋める」（逆ではない）。これはSqliteScheduleRunService.
/// RestrictPriorityFiveCandidatesToPreferredTeachersがPreferredTeacher1〜3Idを優先度5デマンドの
/// 代替候補のハード制限として使うため、実在しない候補を実在する候補より先に埋めると、本来使える
/// はずの実在講師がスロット不足で漏れる可能性があるため。
/// </summary>
public static class LessonRequestPreferenceDerivation
{
    public static (long? Preferred1, long? Preferred2, long? Preferred3) DerivePreferredTeachers(
        IReadOnlyList<long?> otherRegularTeacherIdsInPriorityOrder, long? preferredBackupTeacher1Id, long? preferredBackupTeacher2Id)
    {
        var slots = new long?[3];
        var slotIndex = 0;
        foreach (var teacherId in otherRegularTeacherIdsInPriorityOrder)
        {
            if (slotIndex >= slots.Length) break;
            slots[slotIndex++] = teacherId;
        }
        if (slotIndex < slots.Length && preferredBackupTeacher1Id is not null) slots[slotIndex++] = preferredBackupTeacher1Id;
        if (slotIndex < slots.Length && preferredBackupTeacher2Id is not null) slots[slotIndex++] = preferredBackupTeacher2Id;
        return (slots[0], slots[1], slots[2]);
    }
}
