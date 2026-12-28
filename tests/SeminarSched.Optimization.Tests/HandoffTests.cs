using SeminarSched.Optimization.Core;
using SeminarSched.Optimization.Evaluation;

namespace SeminarSched.Optimization.Tests;

/// <summary>
/// v1.18.0 ユーザー要望「通常授業で担当していない生徒の人数を減らす、をスコアに入れてほしい
/// （通常担当aが講師b・c・dへ引継ぎを送るのが面倒、生徒側にも不便）」の検証。
/// テストの講師ID・生徒IDはすべて架空の匿名値。
/// </summary>
public sealed class HandoffTests
{
    [Fact]
    public void CountHandoffs_CountsDistinctNonRegularTeachersPerRequest_IncludingFixedPlacements()
    {
        var demands = new[]
        {
            new LessonDemand(1, 10, 4, 1, RegularTeacherId: 100),
            new LessonDemand(2, 20, 2, 0),
            new LessonDemand(3, 30, 1, 0),
        };
        var problem = new ScheduleProblem(demands, [], FixedPlacements: [new FixedPlacement(1, 10, 400, 9, 1, 9, 1)]);
        var placements = new[]
        {
            // 受講希望1: 通常担当100以外に200・300（2回）と固定済みの400 → 3件
            new SchedulePlacement(1, 10, 100, 1, 1),
            new SchedulePlacement(1, 10, 200, 2, 1),
            new SchedulePlacement(1, 10, 300, 3, 1),
            // 受講希望2: 通常担当なし、200と300の2人 → 2人目の1件
            new SchedulePlacement(2, 20, 200, 1, 2),
            new SchedulePlacement(2, 20, 300, 2, 2),
            // 受講希望3: 通常担当なし、1人だけ → 0件
            new SchedulePlacement(3, 30, 500, 1, 3),
        };

        Assert.Equal(4, ScheduleEvaluationCalculator.CountHandoffs(problem, placements));
    }

    // 通常担当100は1日目にしか入れない。残り2回は講師200か300が担当するしかない。他の条件だけなら
    // 200（2日目）と300（3日目）に分ける方がAvailabilityPreferenceの合計が1だけ高いが、それでは
    // 引継ぎが2件になる。引継ぎの減点により、どちらか1人の講師にまとめる（引継ぎ1件）はず。
    [Fact]
    public async Task SolveAsync_KeepsNonRegularTeachersOfARequestToAMinimum()
    {
        var demands = new[] { new LessonDemand(1, 10, 3, 0, RegularTeacherId: 100) };
        var candidates = new[]
        {
            new PlacementCandidate(1, 10, 100, 1, 1, 1, 1),
            new PlacementCandidate(1, 10, 200, 2, 1, 2, 1, AvailabilityPreference: 2),
            new PlacementCandidate(1, 10, 200, 3, 1, 3, 1),
            new PlacementCandidate(1, 10, 300, 3, 1, 3, 1, AvailabilityPreference: 2),
        };
        var problem = new ScheduleProblem(demands, candidates);

        var solution = await new CpSatScheduleSolver().SolveAsync(problem, TimeSpan.FromSeconds(5));

        Assert.Equal(3, solution.Placements.Count);
        Assert.Single(solution.Placements.Where(p => p.TeacherId != 100).Select(p => p.TeacherId).Distinct());
        Assert.Equal(1, ScheduleEvaluationCalculator.Evaluate(problem, solution).HandoffCount);
    }

    // 通常担当がいない受講希望でも、同じ科目を複数の講師で分け合わないようにする。
    [Fact]
    public async Task SolveAsync_PrefersASingleTeacherWhenTheRequestHasNoRegularTeacher()
    {
        var demands = new[] { new LessonDemand(1, 10, 2, 0) };
        var candidates = new[]
        {
            new PlacementCandidate(1, 10, 200, 1, 1, 1, 1, AvailabilityPreference: 2),
            new PlacementCandidate(1, 10, 300, 1, 1, 1, 1),
            new PlacementCandidate(1, 10, 200, 2, 1, 2, 1),
            new PlacementCandidate(1, 10, 300, 2, 1, 2, 1, AvailabilityPreference: 2),
        };
        var problem = new ScheduleProblem(demands, candidates);

        var solution = await new CpSatScheduleSolver().SolveAsync(problem, TimeSpan.FromSeconds(5));

        Assert.Equal(2, solution.Placements.Count);
        Assert.Single(solution.Placements.Select(p => p.TeacherId).Distinct());
        Assert.Equal(0, ScheduleEvaluationCalculator.Evaluate(problem, solution).HandoffCount);
    }

    // 固定済み（手動配置・ロック）で既に担当している講師を再び使っても、引継ぎは増えない。
    [Fact]
    public async Task SolveAsync_ReusesATeacherAlreadyFixedForTheRequest()
    {
        var demands = new[] { new LessonDemand(1, 10, 2, 1, RegularTeacherId: 100) };
        var candidates = new[]
        {
            new PlacementCandidate(1, 10, 200, 2, 1, 2, 1),
            new PlacementCandidate(1, 10, 300, 2, 1, 2, 1, AvailabilityPreference: 2),
        };
        var problem = new ScheduleProblem(
            demands, candidates,
            Slots: [new ScheduleSlot(1, 1, 1, 1), new ScheduleSlot(2, 1, 2, 1)],
            FixedPlacements: [new FixedPlacement(1, 10, 200, 1, 1, 1, 1)]);

        var solution = await new CpSatScheduleSolver().SolveAsync(problem, TimeSpan.FromSeconds(5));

        Assert.Equal(200, Assert.Single(solution.Placements).TeacherId);
        Assert.Equal(1, ScheduleEvaluationCalculator.Evaluate(problem, solution).HandoffCount);
    }
}
