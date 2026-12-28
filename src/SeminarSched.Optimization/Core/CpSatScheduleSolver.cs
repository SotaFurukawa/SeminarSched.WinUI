using System.Diagnostics;
using System.Globalization;
using Google.OrTools.Sat;
using SeminarSched.Domain.Scheduling;
using SeminarSched.Optimization.Diagnostics;

namespace SeminarSched.Optimization.Core;

/// <summary>
/// Tuning knobs shared by every CP-SAT-based strategy. <see cref="Hint"/> is a previously found
/// solution used to warm-start the search (via CpModel.AddHint); when <see cref="FreeRequestIds"/>
/// is also supplied, every request NOT in that set is additionally hard-fixed to its hint decision
/// (Large Neighborhood Search: re-optimize only the "free" requests' neighborhood while trusting the
/// rest of a known-good solution unchanged - always feasible, since the hint itself already satisfies
/// every hard constraint).
/// </summary>
/// <remarks>
/// <see cref="NumSearchWorkers"/> defaults to 0 ("let OR-Tools decide"), not 1. Measured directly
/// against a real 57-student/83-request import (41,575 candidate variables): num_search_workers:1
/// (true single-threaded search) never even reached a feasible solution in 40 seconds, while 0 solved
/// it in 32.4s - CP-SAT's own automatic parallelism matters enormously at this problem size, so no
/// caller should have to remember to override this just to get the previously-working behavior back.
/// A caller-supplied 0 is not passed to CP-SAT literally, though: <see cref="CpSatScheduleSolver"/>
/// resolves it to <see cref="ResolvedAutoSearchWorkers"/> (a capped worker count), since letting
/// OR-Tools pick unbounded parallelism pins every logical core for the run's entire duration - tolerable
/// for a solve that finishes in seconds, but a real problem for the "grinding" strategies that now
/// deliberately keep re-solving for the whole nominal budget (reported by a user as unacceptably heavy
/// CPU load on their machine during Highest-quality runs). Until checkpoint93, every concrete strategy
/// in <c>CpSatStrategies.cs</c> explicitly passed a positive worker count anyway (matching
/// <c>Environment.ProcessorCount</c>), which silently defeated this whole mechanism - the cap existed
/// but nothing ever actually asked for "auto". Fixed alongside a report that Highest-quality still
/// would not finish in 2 hours even with the OS-level throttling from checkpoint92, since the search
/// itself had never actually been running at a reduced worker count.
/// </remarks>
public sealed record CpSatSolveOptions(
    TimeSpan MaximumDuration,
    int RandomSeed = 1,
    int NumSearchWorkers = 0,
    string? SearchBranching = null,
    ScheduleSolution? Hint = null,
    IReadOnlySet<long>? FreeRequestIds = null);

public sealed class CpSatScheduleSolver
{
    /// <summary>Set false to let a caller's <c>NumSearchWorkers: 0</c> pass through to CP-SAT literally
    /// (true unbounded auto-parallelism) instead of being resolved to <see cref="ResolvedAutoSearchWorkers"/>.
    /// This is the "CPU使用率を制限しない" escape hatch checkbox on the ⑤画面: a single process-wide
    /// switch is safe here because only one optimization run is ever active at a time
    /// (<c>OptimizationRunState.StartAsync</c> throws if one is already running), so there is no
    /// concurrent-run race to worry about. Defaults to true (limited).</summary>
    public static bool WorkerLimitEnabled { get; set; } = true;

    /// <summary>ユーザー要望（checkpoint108）「品質プロファイルのリバランス...スコアを上回っていたら
    /// 多めの負荷、下回っていたらあまり負荷はかけないようにする」への対応。<see cref="HardwareBenchmark"/>
    /// が実測した機体の性能tier（<c>OptimizationRunState</c>が初回自動作成時に一度だけ計測し、以降は
    /// 設定へ永続化して再利用する）。ベンチマーク未実施・呼び出し元が特に指定しない場合は、従来からの
    /// 既定動作（論理コアの半分）と一致する<see cref="HardwareTier.Standard"/>を既定値とする。</summary>
    public static HardwareTier HardwareTier { get; set; } = HardwareTier.Standard;

    private static readonly IReadOnlyDictionary<HardwareTier, double> WorkerFractionByTier = new Dictionary<HardwareTier, double>
    {
        [HardwareTier.VeryLow] = 0.25,
        [HardwareTier.Low] = 0.35,
        [HardwareTier.Standard] = 0.5,
        [HardwareTier.High] = 0.65,
        [HardwareTier.VeryHigh] = 0.85,
    };

    /// <summary>Worker count used in place of a caller's <c>NumSearchWorkers: 0</c> ("auto") while
    /// <see cref="WorkerLimitEnabled"/> is true. <see cref="HardwareTier.Standard"/>（既定）は論理コアの
    /// 半分（floor 2、従来からの固定値と同じ）で、<see cref="HardwareTier"/>が高性能側/非力側に判定
    /// されるほど、この割合を段階的に増減する（<see cref="WorkerFractionByTier"/>）。この半分という
    /// 値は、CP-SATの並列探索を単一スレッドより意味のある速さに保ちつつ、長時間のgrinding実行中も
    /// 機体の他の作業に余地を残すためのものだった。Briefly lowered to a third of the processors alongside
    /// a hard OS-level CPU rate cap (ProcessResourceLimiter, a separate project this one does not
    /// reference), but that cap turned out to throttle the search even while the machine was otherwise
    /// idle, and a user reported Highest-quality runs no longer finishing even after 2 hours as a direct
    /// result. The OS-level cap was replaced with a process-priority reduction (which only yields CPU
    /// time under real contention), so this worker count was restored to half the processors - it alone
    /// is enough to keep CP-SAT from pinning every core, without also starving the search on an idle
    /// machine. When disabled, returns 0 so the caller's "auto" passes straight through to CP-SAT.</summary>
    public static int ResolvedAutoSearchWorkers => WorkerLimitEnabled ? Math.Max(2, (int)Math.Round(Environment.ProcessorCount * WorkerFractionByTier[HardwareTier])) : 0;

    public Task<ScheduleSolution> SolveAsync(
        ScheduleProblem problem,
        TimeSpan maximumDuration,
        int randomSeed = 1,
        CancellationToken cancellationToken = default)
    {
        if (maximumDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(maximumDuration));
        return SolveAsync(problem, new CpSatSolveOptions(maximumDuration, randomSeed), cancellationToken);
    }

    public Task<ScheduleSolution> SolveAsync(
        ScheduleProblem problem,
        CpSatSolveOptions options,
        CancellationToken cancellationToken = default)
    {
        if (options.MaximumDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(options));
        return Task.Run(() => Solve(problem, options, cancellationToken), cancellationToken);
    }

    private static ScheduleSolution Solve(ScheduleProblem problem, CpSatSolveOptions options, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        var model = new CpModel();
        var variables = problem.Candidates
            .Select((candidate, index) => (candidate, variable: model.NewBoolVar($"x_{index}")))
            .ToArray();

        foreach (var group in variables.GroupBy(item => item.candidate.RequestId))
        {
            var demand = problem.Demands.Single(item => item.RequestId == group.Key);
            model.Add(LinearExpr.Sum(group.Select(item => item.variable)) <= Math.Max(0, demand.RequiredSessions - demand.AlreadyFixedSessions));
        }

        foreach (var group in variables.GroupBy(item => (item.candidate.StudentId, item.candidate.OpenDateId, item.candidate.TimeSlotId)))
            model.Add(LinearExpr.Sum(group.Select(item => item.variable)) <= 1);

        // ユーザー要望「担当する生徒の人数（既定1対2）を1対3・1対4等へ変更できるようにしたい」への
        // 対応。checkpoint93までは容量・ウェイトとも常に「2」固定だった箇所を、
        // problem.Policy.MaxStudentsPerTeacher（既定2）へ一般化した。1対1必須の受講希望は容量を
        // 丸ごと占有する点は変わらない（ウェイトを固定の2からmaxCapacityへ変更しただけ）。
        var maxCapacity = problem.Policy.MaxStudentsPerTeacher;
        foreach (var group in variables.GroupBy(item => (item.candidate.TeacherId, item.candidate.OpenDateId, item.candidate.TimeSlotId)))
        {
            var weighted = group.Select(item => LinearExpr.Term(item.variable, item.candidate.OneToOneRequired ? maxCapacity : 1));
            var fixedLoad = problem.ExistingPlacements
                .Where(item => item.TeacherId == group.Key.TeacherId && item.OpenDateId == group.Key.OpenDateId && item.TimeSlotId == group.Key.TimeSlotId)
                .Sum(item => item.OneToOneRequired ? maxCapacity : 1);
            model.Add(LinearExpr.Sum(weighted) <= maxCapacity - fixedLoad);
        }

        // ユーザー要望⑥「同時に使える座席数を『N人までに設定する』、0で考慮しない」への対応。
        // 教室単位ではなく学校（プロジェクト）全体で、同じ日付・時間帯に授業を受けている生徒の
        // 合計人数（1対1必須かどうかに関わらず、生徒1名につき1席）を上限で縛るハード制約。
        if (problem.Policy.MaxConcurrentSeats > 0)
        {
            foreach (var group in variables.GroupBy(item => (item.candidate.OpenDateId, item.candidate.TimeSlotId)))
            {
                var fixedSeats = problem.ExistingPlacements
                    .Count(item => item.OpenDateId == group.Key.OpenDateId && item.TimeSlotId == group.Key.TimeSlotId);
                model.Add(LinearExpr.Sum(group.Select(item => item.variable)) <= problem.Policy.MaxConcurrentSeats - fixedSeats);
            }
        }

        AddMinimumDailyLessonsPerTeacherConstraint(model, problem, variables);
        var regularTeacherShortfallTerms = AddRegularTeacherMinimums(model, problem, variables).ToArray();
        AddStudentConsecutiveAndGapConstraints(model, problem, variables);
        ApplyHintAndNeighborhoodFreeze(model, variables, options);

        // Assignment count dominates every soft penalty, so a prettier timetable can never
        // replace an otherwise assignable lesson with an unassigned lesson. Day-spread ranks
        // above teacher-preference matching per the Python reference's lexicographic order
        // (v1.9.5 objectives.py), so it is weighted above the *100 preference term but stays
        // far below the 1,000,000-per-placement floor. The regular-teacher shortfall penalty
        // (see AddRegularTeacherMinimums) ranks between day-spread and the placement floor.
        // EvenSpacing/SubjectSpacing (see BuildEvenSpacingTerms/BuildSubjectSpacingTerms) refine
        // day-spread further - even interval, not just distinct-day count - and rank just below it.
        var totalPlacementsToSchedule = problem.Demands.Sum(demand => Math.Max(0, demand.RequiredSessions - demand.AlreadyFixedSessions));
        var preferenceWeights = BuildPreferenceWeights(problem.Policy.PreferenceOrder, totalPlacementsToSchedule);
        var objectiveTerms = variables.Select(item =>
            LinearExpr.Term(item.variable, 1_000_000L - (item.candidate.PreferencePenalty * 100L) + item.candidate.AvailabilityPreference))
            .Concat(BuildDayDispersionTerms(model, variables, problem.Policy.StudentAttendanceDaysPreference, preferenceWeights[SchedulingPolicyDimension.StudentAttendanceDays]))
            .Concat(BuildTeacherDayDispersionTerms(model, variables, problem.Policy.TeacherAttendanceDaysPreference, preferenceWeights[SchedulingPolicyDimension.TeacherAttendanceDays]))
            .Concat(BuildEvenSpacingTerms(model, problem, variables))
            .Concat(BuildPairingSizeTerms(model, variables, problem.Policy.PairingSizePreference, problem.Policy.MaxStudentsPerTeacher, preferenceWeights[SchedulingPolicyDimension.PairingSize]))
            .Concat(BuildSubjectSpacingTerms(model, problem, variables))
            .Concat(BuildTeacherGapAvoidanceTerms(model, problem, variables))
            .Concat(BuildTeacherCountPerDayTerms(model, variables, problem.Policy.TeacherCountPerDayPreference, preferenceWeights[SchedulingPolicyDimension.TeacherCountPerDay]))
            .Concat(BuildTeacherLoadBalanceTerms(model, problem, variables, problem.Policy.TeacherLoadBalancePreference, preferenceWeights[SchedulingPolicyDimension.TeacherLoadBalance]))
            .Concat(BuildTimeOfDayTerms(variables, problem.Policy.TimeOfDayPreference, preferenceWeights[SchedulingPolicyDimension.TimeOfDay]))
            .Concat(BuildTeacherStudentConsecutiveTerms(model, problem, variables, problem.Policy.TeacherStudentConsecutivePreference, preferenceWeights[SchedulingPolicyDimension.TeacherStudentConsecutive]))
            .Concat(regularTeacherShortfallTerms)
            .Concat(BuildHandoffTerms(model, problem, variables));
        model.Maximize(LinearExpr.Sum(objectiveTerms));

        var searchWorkers = options.NumSearchWorkers > 0 ? options.NumSearchWorkers : ResolvedAutoSearchWorkers;
        var parameters = $"max_time_in_seconds:{options.MaximumDuration.TotalSeconds.ToString(CultureInfo.InvariantCulture)} random_seed:{options.RandomSeed} num_search_workers:{searchWorkers}";
        if (options.SearchBranching is not null) parameters += $" search_branching:{options.SearchBranching}";
        // ユーザー報告「品質レベル3で実行したとき...部分修復探索（連続）(6/6)まで進んでいるにも関わらず、
        // 途中で強制終了されてしまう。他の品質レベルでも見られる」の調査で発見した不具合。
        // Google.OrTools.Sat.CpSolverはIDisposable（ネイティブ側のリソースを保持する）だが、
        // このSolve()は毎回新しいCpSolverを生成するだけで一度も破棄していなかった。grinding戦略
        // （近傍再探索の連続試行、延長フェーズ）は同じ持ち時間の間に何十〜何百回も新規solveを繰り返す
        // 設計のため、この未破棄のCpSolverがそのたびに積み重なり、長く走らせるほどネイティブメモリが
        // 蓄積し続け、最終的にプロセスごと不可解にクラッシュする（.NET側の例外を経由しない、外から見ると
        // 「強制終了」にしか見えない落ち方になる）実質的なネイティブメモリリークだったと考えられる。
        using var solver = new CpSolver { StringParameters = parameters };
        using var registration = cancellationToken.Register(solver.StopSearch);
        var status = solver.Solve(model);
        // 重大な不具合の修正（checkpoint98）: ユーザー報告「ハード制約を外しても優先度を下げても
        // 実行が完了しない」の実データ再調査で発覚。この試行の持ち時間ちょうどで探索が打ち切られた
        // 場合、cancellationToken（呼び出し元が持ち時間経過で発火させるCancellationTokenSource）と
        // CP-SAT自身のmax_time_in_secondsは同じ長さだが計測の起点がずれている（.NET側はモデル構築
        // 開始前から、CP-SAT側は実際の探索開始から計測する）ため、.NET側のトークンがCP-SATより先に
        // 発火し、StopSearch()経由でCP-SATを早期終了させることがしばしば起こる。このとき既に
        // Feasible/Optimalな解が得られていても、直後にThrowIfCancellationRequested()を無条件で
        // 呼んでいた旧実装は、その解をまるごと捨てて例外にしてしまっていた。実際に、ユーザーの
        // 実プロジェクトファイル（生徒75名・必要回数計458件）で標準品質を実行したところ、個々の
        // 試行のほぼ全てがFeasible/Optimalを返しているにも関わらず、最終的な結果が「すべての戦略で
        // 解が得られませんでした」という空の例外になる現象を直接確認した（試行の持ち時間を長くする
        // ほど、この競合の対象になる試行の割合が増えるため、checkpoint97でgrinding試行の最短時間を
        // 10秒→30秒へ伸ばしたことが、むしろこの不具合の影響を悪化させていた可能性が高い）。
        // Feasible/Optimalが得られなかった場合に限りキャンセルを確認する（本当のキャンセル要求なら
        // OperationCanceledExceptionとして伝播し、そうでなければ純粋な探索失敗としてInvalidOperation
        // Exceptionを投げる）よう、キャンセル確認を「結果が無かった場合」の分岐の中へ移した。
        if (status is not CpSolverStatus.Optimal and not CpSolverStatus.Feasible)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"時間割を作成できませんでした: {status}");
        }

        var placements = variables
            .Where(item => solver.BooleanValue(item.variable))
            .Select(item => new SchedulePlacement(
                item.candidate.RequestId,
                item.candidate.StudentId,
                item.candidate.TeacherId,
                item.candidate.OpenDateId,
                item.candidate.TimeSlotId))
            .ToArray();
        var unassigned = problem.Demands.Sum(demand => Math.Max(
            0,
            demand.RequiredSessions - demand.AlreadyFixedSessions - placements.Count(item => item.RequestId == demand.RequestId)));
        var selectedCandidates = variables.Where(item => solver.BooleanValue(item.variable)).Select(item => item.candidate).ToArray();
        var objective = (unassigned * 1_000_000L) + selectedCandidates.Sum(item => (item.PreferencePenalty * 100L) - item.AvailabilityPreference);
        var solution = new ScheduleSolution(placements, unassigned, objective, watch.Elapsed);
        ScheduleSolutionValidator.Validate(problem, solution);
        return solution;
    }

    private static void ApplyHintAndNeighborhoodFreeze(
        CpModel model,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables,
        CpSatSolveOptions options)
    {
        if (options.Hint is null) return;
        var hintedKeys = options.Hint.Placements
            .Select(p => (p.RequestId, p.TeacherId, p.OpenDateId, p.TimeSlotId))
            .ToHashSet();
        foreach (var (candidate, variable) in variables)
        {
            var isHinted = hintedKeys.Contains((candidate.RequestId, candidate.TeacherId, candidate.OpenDateId, candidate.TimeSlotId));
            if (options.FreeRequestIds is not null && !options.FreeRequestIds.Contains(candidate.RequestId))
                model.Add(variable == (isHinted ? 1 : 0));
            else
                model.AddHint(variable, isHinted);
        }
    }

    /// <summary>
    /// ユーザー要望（checkpoint123）「自動作成のオプション機能（探索方針）について、この優先度を
    /// 変えられるようにしたい。校舎によっては、一日に入るコマ数＞遅めの時間に入れることを優先の
    /// 場合があり、その逆も同様である」への対応。以前は<see cref="SchedulingPolicyDimension"/>7つ
    /// それぞれに固定の重み定数（DayDispersionWeight=10,000・PairingSizeWeight=3,000・
    /// TeacherStudentConsecutiveWeight=2,000・TeacherCountPerDayWeight=1,500・
    /// TeacherLoadBalanceWeight=1,000・TimeOfDayWeight=200、StudentAttendanceDaysと
    /// TeacherAttendanceDaysは同率で10,000）を割り当てていたが、この並び自体をユーザーが
    /// <see cref="SchedulingPolicy.PreferenceOrder"/>で並び替えられるようにしたため、重みは
    /// 固定定数ではなくこの並び順（上から何番目か）から動的に決める。並び順の配列が7段階の重み
    /// テーブルの何番目を使うかを決め、同じ段階の重みの大小関係自体は従来のまま維持した
    /// （<see cref="SchedulingPolicy.DefaultPreferenceOrder"/>は旧来の固定順と完全に一致するため、
    /// 並び替えを一度も行っていないプロジェクトの挙動は変わらない）。EvenSpacing/SubjectSpacing/
    /// TeacherGap/RegularTeacherShortfallはトグル不可能な常時ONの項のため、この並び替え・重み
    /// テーブルの対象には含まれない（固定定数のまま）。
    ///
    /// ユーザー報告（checkpoint140）「講師の出勤日をできるだけ減らすの優先度が高く、時間帯を遅めに
    /// することの優先度が低いのに、自動作成するとZ（最も早いコマ）にほとんど配置されない。Zへ
    /// 配置した方が出勤日を減らせるはずなので不具合ではないか」の調査で発見した設計上の不具合。
    /// <see cref="BuildTimeOfDayTerms"/>と<see cref="BuildTeacherLoadBalanceTerms"/>は候補1つ
    /// （＝配置1件）ごとに重みを加算する「配置数に比例して合計が増え続ける」項なのに対し、他の
    /// 段階（<see cref="BuildTeacherDayDispersionTerms"/>等）は（講師,日付）等の組ごとに高々1回しか
    /// 加算されない「件数に関わらずほぼ一定の上限を持つ」項だった。そのため、同じ固定の重み定数
    /// 同士を比較しても、「配置数に比例する」側は配置件数が多い実プロジェクト（数百件規模）では
    /// 合計がもう一方を大きく上回ってしまい、本来下位であるはずの探索方針が上位の探索方針を
    /// 数の力で押しのけてしまっていた（小規模なテストデータでは配置件数が少なく顕在化しないため、
    /// 既存のテストでは発見できていなかった）。「配置数に比例して増え続ける」2項目だけ、その重みを
    /// 配置予定件数（<paramref name="totalPlacementsToSchedule"/>）で割って縮小し、合計が他の段階
    /// （件数に関わらずほぼ一定）と同程度の規模に収まるようにした。他の段階の重みは一切変更しない
    /// （1,000,000-per-placementの床より常に十分小さいという既存の前提を崩さないため）。
    /// </summary>
    private static readonly long[] PreferenceRankWeights = [10_000L, 6_000L, 3_000L, 2_000L, 1_500L, 1_000L, 200L];

    private static bool IsPlacementCountScaledDimension(SchedulingPolicyDimension dimension) =>
        dimension is SchedulingPolicyDimension.TimeOfDay or SchedulingPolicyDimension.TeacherLoadBalance;

    private static Dictionary<SchedulingPolicyDimension, long> BuildPreferenceWeights(
        IReadOnlyList<SchedulingPolicyDimension> preferenceOrder,
        int totalPlacementsToSchedule)
    {
        var sessionDivisor = Math.Max(1L, totalPlacementsToSchedule);
        var weights = new Dictionary<SchedulingPolicyDimension, long>();
        for (var rank = 0; rank < preferenceOrder.Count; rank++)
        {
            var dimension = preferenceOrder[rank];
            weights[dimension] = IsPlacementCountScaledDimension(dimension)
                ? Math.Max(1L, PreferenceRankWeights[rank] / sessionDivisor)
                : PreferenceRankWeights[rank];
        }
        return weights;
    }

    /// <summary>
    /// ③ユーザー要望「生徒の授業日をできるだけ減らす（同じ日にまとめる）／分散する／考慮しない」への
    /// 対応。checkpoint93までは常時ON（Spread相当、Python v1.9.5 objectives.py tier 3の
    /// "同一日への過度な集中を抑制"）だった機能をトグル化した。Spread: 使用日数が多いほど加点（元の
    /// 挙動そのまま）。Concentrate: 符号を反転し、使用日数が多いほど減点（できるだけ同じ日へ集約）。
    /// None（既定）: このstudent×dayごとの項自体を一切生成しない。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildDayDispersionTerms(
        CpModel model,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables,
        StudentAttendanceDaysPreference preference,
        long weight)
    {
        if (preference == StudentAttendanceDaysPreference.None) yield break;
        var sign = preference == StudentAttendanceDaysPreference.Concentrate ? -1L : 1L;
        var index = 0;
        foreach (var group in variables.GroupBy(item => (item.candidate.StudentId, item.candidate.OpenDateId)))
        {
            var dayVariables = group.Select(item => item.variable).ToArray();
            if (dayVariables.Length <= 1)
            {
                yield return LinearExpr.Term(dayVariables[0], sign * weight);
                continue;
            }
            var dayUsed = model.NewBoolVar($"day_used_{index++}");
            model.AddMaxEquality(dayUsed, dayVariables);
            yield return LinearExpr.Term(dayUsed, sign * weight);
        }
    }

    /// <summary>
    /// ユーザー要望（checkpoint104）「講師の出勤日について、考慮しない・できるだけ減らす・分散する、
    /// を追加してほしい」への対応。<see cref="BuildDayDispersionTerms"/>（生徒版）の講師版。
    /// <see cref="TeacherCountPerDayPreference"/>（1日あたりに登場する講師の"人数"、日ごとの視点）
    /// とは異なる軸で、こちらは講師1人あたりが何日出勤することになるか（講師ごとの視点）を扱う。
    /// Concentrate: 講師の出勤日数が多いほど減点（できるだけ少ない日数へ集約）。Spread: 出勤日数が
    /// 多いほど加点（分散する）。None（既定）: このteacher×dayごとの項自体を一切生成しない。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildTeacherDayDispersionTerms(
        CpModel model,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables,
        TeacherAttendanceDaysPreference preference,
        long weight)
    {
        if (preference == TeacherAttendanceDaysPreference.None) yield break;
        var sign = preference == TeacherAttendanceDaysPreference.Concentrate ? -1L : 1L;
        var index = 0;
        foreach (var group in variables.GroupBy(item => (item.candidate.TeacherId, item.candidate.OpenDateId)))
        {
            var dayVariables = group.Select(item => item.variable).ToArray();
            if (dayVariables.Length <= 1)
            {
                yield return LinearExpr.Term(dayVariables[0], sign * weight);
                continue;
            }
            var dayUsed = model.NewBoolVar($"teacher_day_used_{index++}");
            model.AddMaxEquality(dayUsed, dayVariables);
            yield return LinearExpr.Term(dayUsed, sign * weight);
        }
    }

    private const long EvenSpacingWeight = 4_000L;
    private const long SubjectSpacingWeight = 2_000L;

    /// <summary>
    /// 引継ぎ1件（受講希望＝生徒×科目に、通常担当以外の講師が1人新たに入ること）あたりの減点。
    /// 探索方針の最上位の重み（<see cref="PreferenceRankWeights"/>[0]=10,000、生徒の授業日や講師の
    /// 出勤日1日分に相当）より少し大きくし、「どれか1つの探索方針が1日分悪くなる程度なら引継ぎを
    /// 避ける」「2日分以上悪くなるなら引継ぎを許す」程度の強さにした。通常担当講師の最低回数不足
    /// （100,000）や配置1件の床（1,000,000）よりは十分小さいため、引継ぎを避けるために未配置が
    /// 増えたり、通常担当の最低回数を割ったりすることはない（ADR 0017）。
    /// </summary>
    private const long HandoffWeight = 15_000L;

    /// <summary>
    /// ユーザー要望（v1.18.0）「通常授業で担当していない生徒の人数を減らす、というのをスコアに入れて
    /// ほしい（探索方針に加えるわけではない）」への対応。並び替え・ON/OFFの対象ではない常時ONの項。
    /// 受講希望ごと・講師ごとに「この講師がこの受講希望を1回でも担当するか」を表すBoolVarを作り、
    /// <see cref="Evaluation.ScheduleEvaluationCalculator.CountHandoffs"/>と同じ定義の引継ぎ件数を
    /// 減点する。固定済み・手動配置（ExistingPlacements）で既に担当している講師は、追加の引継ぎが
    /// 発生しないため対象外（定数扱い）。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildHandoffTerms(
        CpModel model,
        ScheduleProblem problem,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables)
    {
        var fixedTeachersByRequest = problem.ExistingPlacements
            .GroupBy(placement => placement.RequestId)
            .ToDictionary(group => group.Key, group => group.Select(placement => placement.TeacherId).ToHashSet());
        var demandsById = problem.Demands.ToDictionary(demand => demand.RequestId);
        var index = 0;
        foreach (var requestGroup in variables.GroupBy(item => item.candidate.RequestId))
        {
            if (!demandsById.TryGetValue(requestGroup.Key, out var demand)) continue;
            var fixedTeachers = fixedTeachersByRequest.GetValueOrDefault(requestGroup.Key);
            var newTeacherGroups = requestGroup
                .GroupBy(item => item.candidate.TeacherId)
                .Where(group => fixedTeachers is null || !fixedTeachers.Contains(group.Key))
                .Where(group => demand.RegularTeacherId is not long regular || group.Key != regular)
                .ToArray();
            // 通常担当がいない受講希望で、まだ誰も担当していない場合は「最初の1人」は引継ぎにならない。
            // 候補講師が1人しかいなければ引継ぎは起こりえない。
            var firstTeacherIsFree = demand.RegularTeacherId is null && (fixedTeachers is null || fixedTeachers.Count == 0);
            if (newTeacherGroups.Length == 0 || (firstTeacherIsFree && newTeacherGroups.Length == 1)) continue;

            var usedVariables = new List<BoolVar>(newTeacherGroups.Length);
            foreach (var teacherGroup in newTeacherGroups)
            {
                var candidateVariables = teacherGroup.Select(item => item.variable).ToArray();
                if (candidateVariables.Length == 1)
                {
                    usedVariables.Add(candidateVariables[0]);
                    continue;
                }
                var used = model.NewBoolVar($"handoff_teacher_used_{index++}");
                model.AddMaxEquality(used, candidateVariables);
                usedVariables.Add(used);
            }

            foreach (var used in usedVariables) yield return LinearExpr.Term(used, -HandoffWeight);
            if (firstTeacherIsFree)
            {
                var anyUsed = model.NewBoolVar($"handoff_any_used_{index++}");
                model.AddMaxEquality(anyUsed, usedVariables);
                yield return LinearExpr.Term(anyUsed, HandoffWeight);
            }
        }
    }

    /// <summary>
    /// ユーザー要望「授業と授業の間隔が（休みの日を除いて）常に同じ程度であると良い。授業日が25回
    /// あったら大体3日空けくらいに」への対応。開講日数を生徒の合計授業回数で割った「理想的な間隔
    /// （日数）」をwindow幅とし、そのwindow幅でスライドさせた各区間内の「利用日数」が1からどれだけ
    /// 乖離しているか（2以上＝密集、0＝間隔が開きすぎ）を目的関数で減点する。真の分散最小化ではなく、
    /// AddStudentConsecutiveAndGapConstraintsと同じ「window幅でスライドさせた合計」という手法を
    /// ハード制約ではなくソフトな目的関数へ応用した近似（CP-SATは選ばれる日付の集合を事前に知らない
    /// ため、正確な「隣接する利用日同士の間隔」を線形モデルで直接表現できない）。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildEvenSpacingTerms(
        CpModel model,
        ScheduleProblem problem,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables)
    {
        var dayOrder = BuildOpenDayOrder(problem);
        if (dayOrder.Count < 2) yield break;

        var totalSessionsByStudent = problem.Demands
            .GroupBy(demand => demand.StudentId)
            .ToDictionary(group => group.Key, group => group.Sum(demand => demand.RequiredSessions));
        var dayUsedByStudentDay = BuildDayUsedVariables(model, variables, item => item.candidate.StudentId, "even_spacing_day");
        var fixedDaysByStudent = problem.ExistingPlacements
            .GroupBy(item => item.StudentId)
            .ToDictionary(group => group.Key, group => group.Select(item => item.OpenDateId).ToHashSet());

        foreach (var term in BuildSpacingTerms(model, dayOrder, totalSessionsByStudent, dayUsedByStudentDay, fixedDaysByStudent, EvenSpacingWeight, "even_spacing"))
            yield return term;
    }

    /// <summary>
    /// ユーザー要望「同じ科目が固まらないようにしてほしい（数数数数英英英英ではなく数英数英…に近い
    /// 方が良い）」への対応。受講希望（＝生徒1名につき科目1つと1:1対応）単位で、その科目自身の
    /// セッションだけを対象に上と同じ間隔均等化を適用する。各科目が個別に間隔を空けて配置されれば、
    /// 結果として同じ科目が連続しにくくなる（完全な交互配置を保証するものではないが、同一科目の
    /// 密集は強く抑制される）。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildSubjectSpacingTerms(
        CpModel model,
        ScheduleProblem problem,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables)
    {
        var dayOrder = BuildOpenDayOrder(problem);
        if (dayOrder.Count < 2) yield break;

        var totalSessionsByRequest = problem.Demands
            .Where(demand => demand.RequiredSessions >= 2)
            .ToDictionary(demand => demand.RequestId, demand => demand.RequiredSessions);
        if (totalSessionsByRequest.Count == 0) yield break;

        var dayUsedByRequestDay = BuildDayUsedVariables(model, variables, item => item.candidate.RequestId, "subject_spacing_day");
        var fixedDaysByRequest = problem.ExistingPlacements
            .GroupBy(item => item.RequestId)
            .ToDictionary(group => group.Key, group => group.Select(item => item.OpenDateId).ToHashSet());

        foreach (var term in BuildSpacingTerms(model, dayOrder, totalSessionsByRequest, dayUsedByRequestDay, fixedDaysByRequest, SubjectSpacingWeight, "subject_spacing"))
            yield return term;
    }

    /// <summary>
    /// ④ユーザー要望「1コマあたりの生徒の対応人数をできるだけ多くする／少なくする／考慮しない」への
    /// 対応。checkpoint93までは常時ON・容量2固定（「1対1が多いように見える。絶対ダメではないが
    /// 1対2の方がいい」というユーザー要望への対応、checkpoint87）だった機能を、容量
    /// problem.Policy.MaxStudentsPerTeacherに応じて一般化し、トグル化した。
    ///
    /// 各（講師・日付・コマ）の組について、実際に埋まっている人数がしきい値k（2〜maxCapacity）以上
    /// なら加点/減点するbool変数を、しきい値ごとに1つずつ用意する（`k*atLeastK <= 実際に埋まっている
    /// 人数`という片方向の緩和 - atLeastKを0にすることは常に許されるが、1にできるのは人数がk以上の
    /// 場合だけ。目的関数の最大化/最小化の性質上、ソルバーは条件を満たす限りatLeastK=1を選ぶ）。
    /// しきい値を積み上げることで、実質的に「1名を超えて何名埋まっているか」に比例する加点/減点になる
    /// （maxCapacity=2なら旧実装のpairedと完全に同じ、しきい値はk=2の1個だけ）。Maximize:
    /// 正の重み（多く埋めるほど加点）。Minimize: 負の重み（1対1に近いほど有利、詰め込むほど減点）。
    /// None（既定）: このグループの項自体を一切生成しない。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildPairingSizeTerms(
        CpModel model,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables,
        PairingSizePreference preference,
        int maxStudentsPerTeacher,
        long weight)
    {
        if (preference == PairingSizePreference.None || maxStudentsPerTeacher < 2) yield break;
        var sign = preference == PairingSizePreference.Minimize ? -1L : 1L;
        var index = 0;
        foreach (var group in variables.GroupBy(item => (item.candidate.TeacherId, item.candidate.OpenDateId, item.candidate.TimeSlotId)))
        {
            var pairable = group.Where(item => !item.candidate.OneToOneRequired).Select(item => item.variable).ToArray();
            if (pairable.Length < 2) continue;
            var filled = LinearExpr.Sum(pairable);
            var cap = Math.Min(maxStudentsPerTeacher, pairable.Length);
            for (var threshold = 2; threshold <= cap; threshold++)
            {
                var atLeast = model.NewBoolVar($"pairing_at_least_{threshold}_{index++}");
                model.Add(LinearExpr.Term(atLeast, threshold) <= filled);
                yield return LinearExpr.Term(atLeast, sign * weight);
            }
        }
    }

    private const long TeacherGapWeight = 2_500L;

    /// <summary>
    /// ユーザー要望「講師の空きコマも基本作らないでください」への対応。生徒側の
    /// AddStudentConsecutiveAndGapConstraints（AllowGap=falseなら常にハード制約）と同じ「前後のコマは
    /// 埋まっているのに真ん中だけ空いている」判定を講師側にも適用するが、講師の出勤不可
    /// （TeacherUnavailability）等によって穴が構造的に避けられない場合にInfeasibleへ追い込むと
    /// 元も子もないため、ハードではなくソフトなペナルティとする（「基本」という言葉通り、絶対の
    /// 禁止ではなく強い推奨として扱う）。1講師が同時に生徒2名まで担当できる（容量2）ため、
    /// 前後のコマの占有人数が最大2になり得る点を考慮し、スラック変数の上限は0〜3とする。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildTeacherGapAvoidanceTerms(
        CpModel model,
        ScheduleProblem problem,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables)
    {
        var teacherDays = variables.Select(item => (item.candidate.TeacherId, item.candidate.OpenDateId))
            .Concat(problem.ExistingPlacements.Select(item => (item.TeacherId, item.OpenDateId)))
            .Distinct();
        var index = 0;
        foreach (var (teacherId, openDateId) in teacherDays)
        {
            var teacherDay = variables.Where(item => item.candidate.TeacherId == teacherId && item.candidate.OpenDateId == openDateId).ToArray();
            var fixedForDay = problem.ExistingPlacements.Where(item => item.TeacherId == teacherId && item.OpenDateId == openDateId).ToArray();
            var slotOrders = problem.AvailableSlots.Where(slot => slot.OpenDateId == openDateId).Select(slot => slot.SlotOrder).Distinct().Order().ToArray();
            var occupancy = slotOrders.Select(slotOrder => new
            {
                Variables = teacherDay.Where(item => item.candidate.SlotOrder == slotOrder).Select(item => item.variable).ToArray(),
                Fixed = fixedForDay.Count(item => item.SlotOrder == slotOrder),
            }).ToArray();

            for (var first = 0; first < occupancy.Length; first++)
            for (var last = first + 2; last < occupancy.Length; last++)
            for (var middle = first + 1; middle < last; middle++)
            {
                var firstExpr = LinearExpr.Sum(occupancy[first].Variables) + occupancy[first].Fixed;
                var middleExpr = LinearExpr.Sum(occupancy[middle].Variables) + occupancy[middle].Fixed;
                var lastExpr = LinearExpr.Sum(occupancy[last].Variables) + occupancy[last].Fixed;
                var slack = model.NewIntVar(0, 3, $"teacher_gap_slack_{index++}");
                model.Add(firstExpr + lastExpr - middleExpr <= 1 + slack);
                yield return LinearExpr.Term(slack, -TeacherGapWeight);
            }
        }
    }

    /// <summary>
    /// ユーザー要望（checkpoint107）「同一講師が同一生徒を連続コマで担当するのを避ける/優遇するに
    /// ついて、避ける意味はあまりないと思うので、『考慮しない』と『できるだけ連続にする』にして、
    /// 新たな探索方針としてください」への対応。同じ（生徒・講師・日付）の組について、隣り合う
    /// コマ（間に他のコマを挟まない、その日実際に開いている枠同士）の両方に候補が選ばれた場合へ
    /// 加点する。<see cref="BuildTeacherGapAvoidanceTerms"/>と同じ「その日の開講コマ順に並べて
    /// 配列添字で隣接判定する」手法を流用し、既に確定済みの配置（<see cref="ScheduleProblem.ExistingPlacements"/>、
    /// 同じ生徒・講師の組のものに限る）も「隣にある実際の在籍」として扱う（片方が確定済みでも
    /// もう片方の新規配置が隣接すれば加点される）。None（既定）は項自体を生成しない。「避ける」は
    /// 意図的に設けていない（2択）。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildTeacherStudentConsecutiveTerms(
        CpModel model,
        ScheduleProblem problem,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables,
        TeacherStudentConsecutivePreference preference,
        long weight)
    {
        if (preference == TeacherStudentConsecutivePreference.None) yield break;

        var groups = variables.Select(item => (item.candidate.StudentId, item.candidate.TeacherId, item.candidate.OpenDateId))
            .Concat(problem.ExistingPlacements.Select(item => (item.StudentId, item.TeacherId, item.OpenDateId)))
            .Distinct();
        var index = 0;
        foreach (var (studentId, teacherId, openDateId) in groups)
        {
            var pairDay = variables.Where(item => item.candidate.StudentId == studentId && item.candidate.TeacherId == teacherId && item.candidate.OpenDateId == openDateId).ToArray();
            var fixedForDay = problem.ExistingPlacements.Where(item => item.StudentId == studentId && item.TeacherId == teacherId && item.OpenDateId == openDateId).ToArray();
            var slotOrders = problem.AvailableSlots.Where(slot => slot.OpenDateId == openDateId).Select(slot => slot.SlotOrder).Distinct().Order().ToArray();
            var occupancy = slotOrders.Select(slotOrder => new
            {
                Variables = pairDay.Where(item => item.candidate.SlotOrder == slotOrder).Select(item => item.variable).ToArray(),
                Fixed = fixedForDay.Count(item => item.SlotOrder == slotOrder),
            }).ToArray();

            for (var i = 0; i + 1 < occupancy.Length; i++)
            {
                if (occupancy[i].Variables.Length == 0 && occupancy[i].Fixed == 0) continue;
                if (occupancy[i + 1].Variables.Length == 0 && occupancy[i + 1].Fixed == 0) continue;
                var current = LinearExpr.Sum(occupancy[i].Variables) + occupancy[i].Fixed;
                var next = LinearExpr.Sum(occupancy[i + 1].Variables) + occupancy[i + 1].Fixed;
                var both = model.NewBoolVar($"teacher_student_consecutive_{index++}");
                model.Add(both <= current);
                model.Add(both <= next);
                yield return LinearExpr.Term(both, weight);
            }
        }
    }

    /// <summary>
    /// ①ユーザー要望「一日当たりの講師人数をできるだけ少なくする／多くする／考慮しない」への対応。
    /// checkpoint93までは常時ON・Minimize固定（「1日当たりのコマ数も多い方がいい。Aタイムのためだけに
    /// 出勤させるのは申し訳ない」というユーザー要望への対応、checkpoint87の
    /// TeacherDayConcentrationTerms）だった機能をトグル化した。(講師,日付)の組ごとに「その講師がその日
    /// 出勤するか」を表すboolを1つ用意し、全組について合計すると「日ごとの延べ講師人数」の合計に一致
    /// する（＝この合計を最小化/最大化することは、各日の講師人数を平均的に少なく/多くすることと同義）。
    /// Minimize: 減点（出勤する講師×日の組み合わせが少ないほど有利＝同じ講師へ集約）。Maximize: 加点
    /// （多くの講師に分散するほど有利）。None（既定）: このteacher×dayごとの項自体を一切生成しない。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildTeacherCountPerDayTerms(
        CpModel model,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables,
        TeacherCountPerDayPreference preference,
        long weight)
    {
        if (preference == TeacherCountPerDayPreference.None) yield break;
        var sign = preference == TeacherCountPerDayPreference.Minimize ? -1L : 1L;
        var index = 0;
        foreach (var group in variables.GroupBy(item => (item.candidate.TeacherId, item.candidate.OpenDateId)))
        {
            var dayVariables = group.Select(item => item.variable).ToArray();
            if (dayVariables.Length == 1)
            {
                yield return LinearExpr.Term(dayVariables[0], sign * weight);
                continue;
            }
            var dayUsed = model.NewBoolVar($"teacher_day_used_{index++}");
            model.AddMaxEquality(dayUsed, dayVariables);
            yield return LinearExpr.Term(dayUsed, sign * weight);
        }
    }

    /// <summary>
    /// ②ユーザー要望「講師ごとのコマ数の偏りを均等にする／考慮しない」への対応（新規）。真の分散最小化
    /// はCP-SATの線形モデルで直接表現できないため、「講師の総コマ数の最大値をできるだけ小さくする」
    /// という標準的なmin-max近似を使う（全講師の総コマ数がこの上限以下になるよう毎回押し下げられる
    /// ため、結果的に最も負荷が高い講師を減らす方向＝平準化する方向へ働く）。None（既定）:
    /// 項を一切生成しない。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildTeacherLoadBalanceTerms(
        CpModel model,
        ScheduleProblem problem,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables,
        TeacherLoadBalancePreference preference,
        long weight)
    {
        if (preference == TeacherLoadBalancePreference.None) yield break;
        var teacherIds = variables.Select(item => item.candidate.TeacherId).Distinct().ToArray();
        if (teacherIds.Length < 2) yield break;

        var maxLoad = model.NewIntVar(0, variables.Count, "teacher_load_max");
        foreach (var teacherId in teacherIds)
        {
            var teacherVariables = variables.Where(item => item.candidate.TeacherId == teacherId).Select(item => item.variable).ToArray();
            var fixedLoad = problem.ExistingPlacements.Count(item => item.TeacherId == teacherId);
            model.Add(maxLoad >= LinearExpr.Sum(teacherVariables) + fixedLoad);
        }
        yield return LinearExpr.Term(maxLoad, -weight);
    }

    /// <summary>
    /// ⑤ユーザー要望「時間帯をできるだけ遅くする／早くする／考慮しない」への対応（新規）。
    /// PlacementCandidate.SlotOrder（1日の中での時限順）に比例した加点/減点を各候補へ直接付与する
    /// （補助変数不要）。Late: SlotOrderが大きいほど加点。Early: 小さいほど有利（＝SlotOrderが大きい
    /// ほど減点）。None（既定）: 項を一切生成しない。
    /// </summary>
    private static IEnumerable<LinearExpr> BuildTimeOfDayTerms(
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables,
        TimeOfDayPreference preference,
        long weight)
    {
        if (preference == TimeOfDayPreference.None) yield break;
        var sign = preference == TimeOfDayPreference.Early ? -1L : 1L;
        foreach (var (candidate, variable) in variables)
            yield return LinearExpr.Term(variable, sign * weight * candidate.SlotOrder);
    }

    /// <summary>Open (school) dates only, in calendar order - closed days never appear here, so every
    /// gap computed from these ranks is automatically "excluding holidays" per the user's request.
    /// Internal (not private) so ScheduleEvaluationCalculator can compute the same day-index space
    /// when scoring a completed solution's spacing quality.</summary>
    internal static IReadOnlyList<long> BuildOpenDayOrder(ScheduleProblem problem) =>
        problem.AvailableSlots
            .Select(slot => (slot.OpenDateId, slot.DayOrdinal))
            .Distinct()
            .OrderBy(item => item.DayOrdinal)
            .Select(item => item.OpenDateId)
            .ToArray();

    private static Dictionary<(long EntityId, long OpenDateId), BoolVar> BuildDayUsedVariables(
        CpModel model,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables,
        Func<(PlacementCandidate candidate, BoolVar variable), long> entitySelector,
        string namePrefix)
    {
        var result = new Dictionary<(long, long), BoolVar>();
        var index = 0;
        foreach (var group in variables.GroupBy(item => (EntityId: entitySelector(item), item.candidate.OpenDateId)))
        {
            var dayVariables = group.Select(item => item.variable).ToArray();
            if (dayVariables.Length == 1)
            {
                result[group.Key] = dayVariables[0];
                continue;
            }
            var dayUsed = model.NewBoolVar($"{namePrefix}_{index++}");
            model.AddMaxEquality(dayUsed, dayVariables);
            result[group.Key] = dayUsed;
        }
        return result;
    }

    /// <summary>Shared window-deviation penalty builder used by both BuildEvenSpacingTerms (per
    /// student, across all subjects) and BuildSubjectSpacingTerms (per lesson request, i.e. per
    /// student+subject). For every entity with >=2 total sessions, slides a window sized to that
    /// entity's own "ideal gap" (openDays / sessions) across the whole open-day range and penalizes
    /// any window containing 2+ used days (clustering) or 0 used days (an overly large gap) - windows
    /// with nothing to optimize (no free variable inside them) are skipped entirely.</summary>
    private static IEnumerable<LinearExpr> BuildSpacingTerms(
        CpModel model,
        IReadOnlyList<long> dayOrder,
        IReadOnlyDictionary<long, int> totalSessionsByEntity,
        IReadOnlyDictionary<(long EntityId, long OpenDateId), BoolVar> dayUsedByEntityDay,
        IReadOnlyDictionary<long, HashSet<long>> fixedDaysByEntity,
        long weight,
        string namePrefix)
    {
        var totalOpenDays = dayOrder.Count;
        var index = 0;
        foreach (var (entityId, totalSessions) in totalSessionsByEntity)
        {
            if (totalSessions < 2) continue;
            var window = (int)Math.Round((double)totalOpenDays / totalSessions);
            if (window < 2) continue;

            var fixedDays = fixedDaysByEntity.GetValueOrDefault(entityId);
            for (var start = 0; start + window <= totalOpenDays; start++)
            {
                var termsInWindow = new List<BoolVar>();
                var fixedCountInWindow = 0;
                for (var offset = 0; offset < window; offset++)
                {
                    var openDateId = dayOrder[start + offset];
                    if (dayUsedByEntityDay.TryGetValue((entityId, openDateId), out var v)) termsInWindow.Add(v);
                    if (fixedDays is not null && fixedDays.Contains(openDateId)) fixedCountInWindow++;
                }
                if (termsInWindow.Count == 0) continue;
                var countExpr = LinearExpr.Sum(termsInWindow) + fixedCountInWindow;
                var maxPossible = termsInWindow.Count + fixedCountInWindow;

                if (maxPossible >= 2)
                {
                    var over = model.NewIntVar(0, maxPossible - 1, $"{namePrefix}_over_{index}");
                    model.Add(countExpr - 1 <= over);
                    yield return LinearExpr.Term(over, -weight);
                }
                if (fixedCountInWindow == 0)
                {
                    var under = model.NewIntVar(0, 1, $"{namePrefix}_under_{index}");
                    model.Add(1 - countExpr <= under);
                    yield return LinearExpr.Term(under, -weight);
                }
                index++;
            }
        }
    }

    private const long RegularTeacherShortfallWeight = 100_000L;

    /// <summary>
    /// A student's several regular-teacher requirements (one per subject) each independently look
    /// satisfiable from their own candidate pool, but the pools are not independent: two subjects
    /// sharing the same student compete for the same limited (date, slot) capacity, and a fixed
    /// regular teacher's own availability is shared across every student assigned to them. Forcing
    /// every demand's minimum as a hard lower bound (as a naive per-demand cap-at-candidate-count
    /// guard alone would do) can therefore still make the whole model Infeasible once two demands'
    /// forced slots collide - confirmed against a real 57-student/16-teacher import where every
    /// student had a regular teacher recorded and about a quarter had two. So each shortfall below
    /// the achievable minimum is tracked with a slack variable and only penalized in the objective,
    /// never forced, keeping a schedule findable even when not every regular-teacher target fits.
    /// </summary>
    private static IEnumerable<LinearExpr> AddRegularTeacherMinimums(
        CpModel model,
        ScheduleProblem problem,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables)
    {
        foreach (var demand in problem.Demands.Where(item => item.RegularTeacherId is not null && item.RegularTeacherPriority >= 2))
        {
            var requiredMinimum = MinimumRegularTeacherSessions(demand.RequiredSessions, demand.RegularTeacherPriority);
            var remainingMinimum = Math.Max(0, requiredMinimum - demand.FixedRegularTeacherSessions);
            if (remainingMinimum == 0) continue;
            var regular = variables
                .Where(item => item.candidate.RequestId == demand.RequestId && item.candidate.TeacherId == demand.RegularTeacherId)
                .Select(item => item.variable)
                .ToArray();
            var achievable = Math.Min(remainingMinimum, regular.Length);
            if (achievable == 0) continue;
            var shortfall = model.NewIntVar(0, achievable, $"regular_shortfall_{demand.RequestId}");
            model.Add(LinearExpr.Sum(regular) + shortfall >= achievable);
            yield return LinearExpr.Term(shortfall, -RegularTeacherShortfallWeight);
        }
    }

    /// <summary>
    /// ユーザー要望「講師の一日最低コマ数を設定できるようにしましょう。デフォルトは1で、2にすると、
    /// 一日に2コマは確定で入れなければならない」への対応。ある講師がその日1コマでも配置されるなら、
    /// その日はこの数以上を確定で配置しなければならないハード制約（その講師がその日まったく配置
    /// されないこと自体は常に許される）。problem.Policy.MinDailyLessonsPerTeacherが1以下（既定）
    /// なら、この条件は常に自明に満たされるため項自体を生成しない。
    ///
    /// 既に確定済みの配置（problem.ExistingPlacements）が1件でもある（講師,日付）の組は、その講師が
    /// その日「働く」こと自体が既に確定しているため、残り必要数（最低数-確定済み数）をソルバーが
    /// 自由に選べる変数だけで無条件に満たさせる（下回ると即Infeasible）。確定済みが0件の組だけ、
    /// AddMaxEqualityで作る「その日働くかどうか」の変数dayUsedを使い、`sum(free) >= Min * dayUsed`
    /// という片方向の関係式にする。dayUsed=0のときは0>=0で常に成立し（AddMaxEqualityの定義上dayUsed=0
    /// ならfreeは全部0なので整合）、dayUsed=1（＝free側で1件でも配置される）になった瞬間だけ
    /// Min以上を要求する。どちらの経路でも「その講師がその日まったく配置されない」という選択肢は
    /// 常に残るため、この制約単体が原因でInfeasibleになることはない
    /// （AddRegularTeacherMinimumsのコメント参照、同じ理由で「最低数」をソフトな減点ではなくハードに
    /// しても、確定済みの配置が極端に少ない日に限ってInfeasibleの余地が残る）。
    /// </summary>
    private static void AddMinimumDailyLessonsPerTeacherConstraint(
        CpModel model,
        ScheduleProblem problem,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables)
    {
        var minDaily = problem.Policy.MinDailyLessonsPerTeacher;
        if (minDaily <= 1) return;

        var teacherDays = variables.Select(item => (item.candidate.TeacherId, item.candidate.OpenDateId))
            .Concat(problem.ExistingPlacements.Select(item => (item.TeacherId, item.OpenDateId)))
            .Distinct();
        var index = 0;
        foreach (var (teacherId, openDateId) in teacherDays)
        {
            var freeVariables = variables
                .Where(item => item.candidate.TeacherId == teacherId && item.candidate.OpenDateId == openDateId)
                .Select(item => item.variable)
                .ToArray();
            var fixedCount = problem.ExistingPlacements.Count(item => item.TeacherId == teacherId && item.OpenDateId == openDateId);

            if (fixedCount > 0)
            {
                if (freeVariables.Length == 0) continue; // 確定済みだけで既にMin以上なら必要なし、不足していても補う手段が無ければ何もできない。
                model.Add(LinearExpr.Sum(freeVariables) >= minDaily - fixedCount);
                continue;
            }

            if (freeVariables.Length == 0) continue;
            var dayUsed = model.NewBoolVar($"min_daily_day_used_{index++}");
            model.AddMaxEquality(dayUsed, freeVariables);
            model.Add(LinearExpr.Sum(freeVariables) >= LinearExpr.Term(dayUsed, minDaily));
        }
    }

    private static void AddStudentConsecutiveAndGapConstraints(
        CpModel model,
        ScheduleProblem problem,
        IReadOnlyList<(PlacementCandidate candidate, BoolVar variable)> variables)
    {
        var demandByRequest = problem.Demands.ToDictionary(item => item.RequestId);
        var studentDays = variables.Select(item => (item.candidate.StudentId, item.candidate.OpenDateId))
            .Concat(problem.ExistingPlacements.Select(item => (item.StudentId, item.OpenDateId)))
            .Distinct();
        foreach (var studentDayKey in studentDays)
        {
            var studentDay = variables.Where(item => item.candidate.StudentId == studentDayKey.StudentId && item.candidate.OpenDateId == studentDayKey.OpenDateId).ToArray();
            var fixedForDay = problem.ExistingPlacements.Where(item => item.StudentId == studentDayKey.StudentId && item.OpenDateId == studentDayKey.OpenDateId).ToArray();
            var involvedRequests = studentDay.Select(item => item.candidate.RequestId).Concat(fixedForDay.Select(item => item.RequestId)).Distinct();
            var maximum = involvedRequests.Select(requestId => demandByRequest[requestId].MaxConsecutiveSlots).DefaultIfEmpty(2).Min();
            var allowGap = involvedRequests.All(requestId => demandByRequest[requestId].AllowGap);
            var slotOrders = problem.AvailableSlots.Where(slot => slot.OpenDateId == studentDayKey.OpenDateId).Select(slot => slot.SlotOrder).Distinct().Order().ToArray();
            var occupancy = slotOrders.Select(slotOrder => new
            {
                Variables = studentDay.Where(item => item.candidate.SlotOrder == slotOrder).Select(item => item.variable).ToArray(),
                Fixed = fixedForDay.Any(item => item.SlotOrder == slotOrder) ? 1 : 0,
            }).ToArray();
            for (var start = 0; start + maximum < occupancy.Length; start++)
            {
                var window = occupancy.Skip(start).Take(maximum + 1).ToArray();
                model.Add(LinearExpr.Sum(window.SelectMany(item => item.Variables)) <= maximum - window.Sum(item => item.Fixed));
            }

            if (allowGap) continue;
            for (var first = 0; first < occupancy.Length; first++)
            for (var last = first + 2; last < occupancy.Length; last++)
            for (var middle = first + 1; middle < last; middle++)
            {
                var firstExpression = LinearExpr.Sum(occupancy[first].Variables) + occupancy[first].Fixed;
                var middleExpression = LinearExpr.Sum(occupancy[middle].Variables) + occupancy[middle].Fixed;
                var lastExpression = LinearExpr.Sum(occupancy[last].Variables) + occupancy[last].Fixed;
                model.Add(firstExpression + lastExpression - middleExpression <= 1);
            }
        }
    }

    // ユーザー指定の目安: 優先度が1下がるごとに、通常担当講師が入る割合の最低保証値が30ポイントずつ
    // 下がる（5→100%・4→70%・3→40%・2→10%・1→保証なし）。優先度5については、この最低割合の
    // 目標に加えて、BuildProblemAsync（SqliteScheduleRunService）側で「通常担当講師の出勤可能コマ数が
    // 必要回数以上ある場合に限り、候補を通常担当・第1〜第3希望講師だけへ絞り込む」というハード制約も
    // 別途課している。この関数はその制約が使えない場合（出勤可能コマ数が不足）や優先度2〜4のための、
    // ソフトな最低保証（達成できないと目的関数が減点されるだけで、Infeasibleにはしない）を計算する。
    internal static int MinimumRegularTeacherSessions(int requiredSessions, int priority)
    {
        if (requiredSessions < 0) throw new ArgumentOutOfRangeException(nameof(requiredSessions));
        if (priority is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(priority));
        var targetPercentage = Math.Max(0, 100 - (5 - priority) * 30);
        return (requiredSessions * targetPercentage + 99) / 100;
    }
}
