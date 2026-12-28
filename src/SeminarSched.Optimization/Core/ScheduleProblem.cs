using SeminarSched.Domain.Scheduling;

namespace SeminarSched.Optimization.Core;

public sealed record LessonDemand(
    long RequestId,
    long StudentId,
    int RequiredSessions,
    int AlreadyFixedSessions,
    long? RegularTeacherId = null,
    int RegularTeacherPriority = 1,
    int FixedRegularTeacherSessions = 0,
    int MaxConsecutiveSlots = 2,
    bool AllowGap = false,
    bool OneToOneRequired = false);

public sealed record PlacementCandidate(
    long RequestId,
    long StudentId,
    long TeacherId,
    long OpenDateId,
    long TimeSlotId,
    int DayOrdinal = 0,
    int SlotOrder = 0,
    int PreferencePenalty = 0,
    int AvailabilityPreference = 1,
    bool OneToOneRequired = false);
public sealed record ScheduleSlot(long OpenDateId, long TimeSlotId, int DayOrdinal, int SlotOrder);
public sealed record FixedPlacement(
    long RequestId,
    long StudentId,
    long TeacherId,
    long OpenDateId,
    long TimeSlotId,
    int DayOrdinal,
    int SlotOrder,
    bool OneToOneRequired = false);
public sealed record ScheduleProblem(
    IReadOnlyList<LessonDemand> Demands,
    IReadOnlyList<PlacementCandidate> Candidates,
    IReadOnlyList<ScheduleSlot>? Slots = null,
    IReadOnlyList<FixedPlacement>? FixedPlacements = null,
    SchedulingPolicy? Policy = null,
    // ユーザー要望「生徒と講師の組み合わせで、絶対に同じ授業を組んではいけないNGペアを設定したい」
    // への対応。候補生成（SqliteScheduleRunService.BuildProblemAsync）は既にこの組み合わせを
    // Candidatesへ一切含めないため、本来はここが空でも矛盾は起きない。それでも
    // ScheduleSolutionValidatorがこの一覧を独立に保持して検証するのは、候補生成側の実装漏れや、
    // ExistingPlacements（手動配置・ロック済みで候補生成を経由しない既存のAssignment行）がNG
    // ルール導入前に作られていた場合を、solverの結果を信用せず防御的に検出するため
    // （AGENTS.md「最適化結果はsolverの出力をそのまま保存せず、独立validatorを通してから
    // transactionで保存する」）。
    IReadOnlyCollection<(long StudentId, long TeacherId)>? ExcludedPairs = null)
{
    // 方針の指定が無い場合は「何も優先しない」中立の方針を使う（v1.18.0でプロジェクトの既定
    // SchedulingPolicy.Defaultが4方針ONへ変わったため、ソルバー単体の既定・ベンチマークの挙動を
    // 変えないよう明示的にNeutralを使う。本番の自動作成は常にプロジェクトの方針を渡す）。
    public SchedulingPolicy Policy { get; } = Policy ?? SchedulingPolicy.Neutral;

    public IReadOnlyList<ScheduleSlot> AvailableSlots { get; } = Slots ??
        Candidates.Select(candidate => new ScheduleSlot(candidate.OpenDateId, candidate.TimeSlotId, candidate.DayOrdinal, candidate.SlotOrder))
            .Distinct()
            .ToArray();

    public IReadOnlyList<FixedPlacement> ExistingPlacements { get; } = FixedPlacements ?? [];

    public IReadOnlySet<(long StudentId, long TeacherId)> ExcludedStudentTeacherPairs { get; } =
        ExcludedPairs is null ? new HashSet<(long StudentId, long TeacherId)>() : new HashSet<(long StudentId, long TeacherId)>(ExcludedPairs);
}
public sealed record SchedulePlacement(long RequestId, long StudentId, long TeacherId, long OpenDateId, long TimeSlotId);
public sealed record ScheduleSolution(IReadOnlyList<SchedulePlacement> Placements, int UnassignedLessons, long ObjectiveValue, TimeSpan Elapsed);
