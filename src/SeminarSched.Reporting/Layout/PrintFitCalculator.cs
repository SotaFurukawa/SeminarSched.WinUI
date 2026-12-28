namespace SeminarSched.Reporting.Layout;

/// <summary>高さを伸縮できる1行分の指定（pt）。Base＝伸縮の比率の基準、Min/Max＝伸縮の限界。
/// 高さを固定したい行はBase=Min=Maxにする。</summary>
public readonly record struct FlexibleRowHeight(double Base, double Min, double Max)
{
    public static FlexibleRowHeight Fixed(double height) => new(height, height, height);
}

/// <summary>
/// ユーザー要望（v1.18.0）「授業日が3週間ある場合と5週間ある場合では、印刷するときに高さが異なる
/// 問題がある。授業のマス目や空白行などの高さを調節することで、ちょうど収まるように調節する機能が
/// 欲しい」への対応。生徒配布ページ（週ブロックを縦に積み上げる構成）の各行の高さを、全体の合計が
/// 用紙の印刷可能な高さにちょうど収まるよう、共通の倍率で伸縮させる。各行はMin～Maxの範囲に
/// 制限するため、週数が少なすぎて最大まで伸ばしても余る場合は下に余白が残り、週数が多すぎて最小まで
/// 縮めても収まらない場合は、呼び出し側が設定する「1ページに収める」印刷設定（Excelの縮小印刷）が
/// 最後の安全網になる。
/// </summary>
public static class PrintFitCalculator
{
    public const double A4PortraitWidthMm = 210, A4PortraitHeightMm = 297;

    /// <summary>Excelの行高さは画面上1px（96dpiで0.75pt）単位に丸められるため、その倍数へ切り捨てて
    /// 合計が用紙の高さを超えないようにする。</summary>
    private const double RowHeightStepPoints = 0.75;

    public static double MillimetersToPoints(double millimeters) => millimeters * 72.0 / 25.4;

    /// <summary>A4縦・上下余白<paramref name="marginMm"/>のときの印刷可能な高さ（pt）。プリンターや
    /// Excelの丸め誤差で最後の1行が次のページへこぼれないよう、わずかに（1.5%）余裕を残す。</summary>
    public static double A4PortraitPrintableHeightPoints(double marginMm) =>
        MillimetersToPoints(Math.Max(0, A4PortraitHeightMm - (marginMm * 2))) * 0.985;

    public static double[] Fit(IReadOnlyList<FlexibleRowHeight> rows, double availableHeight)
    {
        if (rows.Count == 0) return [];
        double Total(double scale) => rows.Sum(row => Height(row, scale));

        double low = 0, high = 1;
        while (Total(high) < availableHeight && high < 1024) high *= 2;
        if (Total(0) >= availableHeight) high = 0;
        else if (Total(high) > availableHeight)
        {
            for (var i = 0; i < 60; i++)
            {
                var middle = (low + high) / 2;
                if (Total(middle) > availableHeight) high = middle; else low = middle;
            }
            high = low;
        }

        var heights = rows.Select(row => SnapDown(Height(row, high), row.Min)).ToArray();

        // 0.75pt単位への切り捨てで生じた端数（行数×最大0.75pt）を、まだ伸ばせる行へ0.75ptずつ配り直し、
        // 下端の余りをできるだけ無くす（伸縮の比率が大きい行＝授業のマス目から順に配る）。
        var leftover = availableHeight - heights.Sum();
        var growable = Enumerable.Range(0, rows.Count)
            .Where(i => rows[i].Max > rows[i].Min)
            .OrderByDescending(i => rows[i].Base)
            .ToArray();
        var progressed = true;
        while (leftover >= RowHeightStepPoints && progressed)
        {
            progressed = false;
            foreach (var i in growable)
            {
                if (leftover < RowHeightStepPoints) break;
                if (heights[i] + RowHeightStepPoints > rows[i].Max) continue;
                heights[i] = Math.Round(heights[i] + RowHeightStepPoints, 2);
                leftover -= RowHeightStepPoints;
                progressed = true;
            }
        }
        return heights;
    }

    private static double Height(FlexibleRowHeight row, double scale) =>
        Math.Clamp(row.Base * scale, Math.Min(row.Min, row.Max), Math.Max(row.Min, row.Max));

    private static double SnapDown(double height, double minimum)
    {
        var snapped = Math.Floor(height / RowHeightStepPoints) * RowHeightStepPoints;
        return Math.Round(Math.Max(snapped, Math.Min(minimum, height)), 2);
    }
}
