using SeminarSched.Optimization.Core;

namespace SeminarSched.Optimization.Tests;

// ユーザー要望「生徒と講師の組み合わせで、絶対に同じ授業を組んではいけないNGペアを設定したい」
// への対応。AGENTS.md「最適化結果はsolverの出力をそのまま保存せず、独立validatorを通してから
// transactionで保存する」に基づく、候補生成フィルタとは独立した防御的二重チェックを検証する。
public sealed class ScheduleSolutionValidatorTests
{
    // 候補生成が本来除外するはずのNGペアが、何らかの理由でCandidatesへ紛れ込み、solverがそれを
    // 選んでしまった場合（＝候補生成側の実装漏れを想定した最悪のケース）でも、独立validatorが
    // 検出して拒否することを確認する。
    [Fact]
    public void Validate_PlacementUsesExcludedStudentTeacherPair_ThrowsEvenWhenCandidateSetAllowsIt()
    {
        var demand = new LessonDemand(1, 10, 1, 0);
        var candidate = new PlacementCandidate(1, 10, 100, 1, 1);
        var problem = new ScheduleProblem([demand], [candidate], ExcludedPairs: [(10, 100)]);
        var solution = new ScheduleSolution([new SchedulePlacement(1, 10, 100, 1, 1)], 0, 0, TimeSpan.Zero);

        Assert.Throws<InvalidDataException>(() => ScheduleSolutionValidator.Validate(problem, solution));
    }

    // solverを経由しない既存の固定配置（手動配置・ロック済みのAssignment行）がNGペアだった場合も
    // 検出すること（NGルール導入前に作られた既存データ、または他の経路での書き込み漏れへの
    // 防御）を確認する。
    [Fact]
    public void Validate_ExistingFixedPlacementUsesExcludedStudentTeacherPair_Throws()
    {
        var fixedPlacement = new FixedPlacement(1, 10, 999, 1, 1, 0, 1);
        var problem = new ScheduleProblem([], [], FixedPlacements: [fixedPlacement], ExcludedPairs: [(10, 999)]);
        var solution = new ScheduleSolution([], 0, 0, TimeSpan.Zero);

        Assert.Throws<InvalidDataException>(() => ScheduleSolutionValidator.Validate(problem, solution));
    }

    // NGペアの一覧に無関係な組み合わせが含まれていても、過剰検出（無関係な配置まで拒否する）が
    // 起きないことを確認する。
    [Fact]
    public void Validate_PlacementNotInExcludedPairs_DoesNotThrow()
    {
        var demand = new LessonDemand(1, 10, 1, 0);
        var candidate = new PlacementCandidate(1, 10, 100, 1, 1);
        var problem = new ScheduleProblem([demand], [candidate], ExcludedPairs: [(10, 999)]);
        var solution = new ScheduleSolution([new SchedulePlacement(1, 10, 100, 1, 1)], 0, 0, TimeSpan.Zero);

        ScheduleSolutionValidator.Validate(problem, solution);
    }
}
