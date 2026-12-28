namespace SeminarSched.Optimization.Evaluation;

/// <summary>
/// 戦略同士・試行同士の結果を比較するための辞書式（前の項目ほど優先）評価値。
/// </summary>
/// <param name="HandoffCount">
/// ユーザー要望（v1.18.0）「通常授業で担当していない生徒の人数を減らす、というのをスコアに入れて
/// ほしい（探索方針に加えるわけではない）。通常授業で担当しない生徒を持つ際には引継ぎが必要で、
/// 例えば生徒Aを同じ科目内で講師a・b・c・dに対応してもらうと、通常担当の講師aがb・c・dへ引継ぎを
/// 送らなくてはならず、生徒側にとっても不便」への対応。受講希望（＝生徒×科目）ごとに、通常担当講師
/// 以外で担当に入った講師の人数（＝必要になる引継ぎの件数）を数えた合計
/// （<see cref="ScheduleEvaluationCalculator.CountHandoffs"/>）。v1.17.x以前に保存された評価には
/// この項目が無いためnull（表示側は「次回の自動作成から表示」とする）。比較ではnullを0とみなす。
/// 並び順は「通常担当講師の最低回数不足（ImportantPreferenceViolations）」の直後、「講師希望との
/// 不一致ペナルティ（MajorPenalty、配置1件ごとの細かい差）」の前とした（引継ぎ1件の手間は、
/// 希望講師との1コマ分の不一致より重いという判断。ADR 0017）。
/// </param>
public sealed record ScheduleEvaluation(
    int HardConstraintViolations,
    int UnassignedLessons,
    int ImportantPreferenceViolations,
    long MajorPenalty,
    int TeacherGapSlots,
    long DistributionPenalty,
    long SpacingPenalty,
    long OtherSoftPenalty,
    long ObjectiveValue,
    int? HandoffCount = null) : IComparable<ScheduleEvaluation>
{
    public int CompareTo(ScheduleEvaluation? other)
    {
        if (other is null)
        {
            return -1;
        }

        return Compare(HardConstraintViolations, other.HardConstraintViolations)
            ?? Compare(UnassignedLessons, other.UnassignedLessons)
            ?? Compare(ImportantPreferenceViolations, other.ImportantPreferenceViolations)
            ?? Compare(HandoffCount ?? 0, other.HandoffCount ?? 0)
            ?? Compare(MajorPenalty, other.MajorPenalty)
            ?? Compare(TeacherGapSlots, other.TeacherGapSlots)
            ?? Compare(DistributionPenalty, other.DistributionPenalty)
            ?? Compare(SpacingPenalty, other.SpacingPenalty)
            ?? Compare(OtherSoftPenalty, other.OtherSoftPenalty)
            ?? ObjectiveValue.CompareTo(other.ObjectiveValue);
    }

    public bool IsBetterThan(ScheduleEvaluation other) => CompareTo(other) < 0;

    private static int? Compare<T>(T left, T right)
        where T : IComparable<T>
    {
        var result = left.CompareTo(right);
        return result == 0 ? null : result;
    }
}
