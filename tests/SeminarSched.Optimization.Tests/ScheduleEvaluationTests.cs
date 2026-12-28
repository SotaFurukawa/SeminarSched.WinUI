using SeminarSched.Optimization.Evaluation;

namespace SeminarSched.Optimization.Tests;

public sealed class ScheduleEvaluationTests
{
    private static readonly ScheduleEvaluation Baseline = new(0, 0, 2, 10, 4, 20, 25, 30, 100);

    [Fact]
    public void HardViolation_DominatesEverySoftImprovement()
    {
        var invalidButOtherwisePerfect = new ScheduleEvaluation(1, 0, 0, 0, 0, 0, 0, 0, 0);

        Assert.True(Baseline.IsBetterThan(invalidButOtherwisePerfect));
    }

    [Fact]
    public void UnassignedLesson_DominatesObjectiveValue()
    {
        var lowerObjectiveWithUnassignedLesson = Baseline with
        {
            UnassignedLessons = 1,
            ImportantPreferenceViolations = 0,
            MajorPenalty = 0,
            TeacherGapSlots = 0,
            DistributionPenalty = 0,
            SpacingPenalty = 0,
            OtherSoftPenalty = 0,
            ObjectiveValue = 0,
        };

        Assert.True(Baseline.IsBetterThan(lowerObjectiveWithUnassignedLesson));
    }

    [Fact]
    public void LaterMetric_BreaksTieOnlyAfterEarlierMetricsMatch()
    {
        var improvedGaps = Baseline with { TeacherGapSlots = 3, ObjectiveValue = 10_000 };

        Assert.True(improvedGaps.IsBetterThan(Baseline));
    }

    // v1.18.0: 引継ぎ数（HandoffCount）は通常担当の最低回数不足の次、講師希望との不一致ペナルティ
    // （配置1件ごとの細かい差）より前で比較する。
    [Fact]
    public void FewerHandoffs_BeatsLowerMajorPenalty_ButNotFewerImportantViolations()
    {
        var oneHandoff = Baseline with { HandoffCount = 1, MajorPenalty = 50 };
        var threeHandoffs = Baseline with { HandoffCount = 3, MajorPenalty = 0 };
        Assert.True(oneHandoff.IsBetterThan(threeHandoffs));

        var threeHandoffsButNoImportantViolation = threeHandoffs with { ImportantPreferenceViolations = 0 };
        Assert.True(threeHandoffsButNoImportantViolation.IsBetterThan(oneHandoff));
    }

    // v1.17.x以前に保存された評価（HandoffCount無し＝null）は0として比較する。
    [Fact]
    public void MissingHandoffCount_ComparesAsZero()
    {
        Assert.Equal(0, Baseline.CompareTo(Baseline with { HandoffCount = 0 }));
    }
}
