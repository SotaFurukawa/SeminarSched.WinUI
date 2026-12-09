namespace SeminarSched.Domain.Output;

/// <summary>
/// ユーザー要望「中身を変えると出力をするときに、レイアウトが元に戻ってしまう。デフォルトの
/// レイアウトをダウンロードできるようにし、配置などは絶対変えてないで、長さなどを変更できるように
/// しておく、これをアプリに再反映することで、これからの出力では、それが適用される」（「デフォルト
/// レイアウトをダウンロード→編集→再取込み方式」として確定）への対応。
/// ExcelScheduleReportRendererが生徒配布ページ・集約済み全体時間割シートで使っている列幅・行高さ
/// （<see cref="SeminarSched.Reporting.Renderers.ExcelScheduleReportRenderer"/>内のPixelsToColumnWidth
/// 呼び出し・Row(...).Height代入をすべて列挙したもの）だけを対象とする。色・フォント・セル位置・
/// 結合・内容は対象外（それらはHandoutStyleSettings／OutputSettingsの塗り色3種が別途担当する）。
/// 各値はnull＝「取込み未実施、またはこの項目だけ無効な値だったため既定値を使う」を意味する。
/// </summary>
public sealed record ExcelLayoutSizes
{
    // 列幅(px)・行高さ(pt)それぞれの妥当な範囲。Excel上での手作業編集で起こりうる誤操作（0幅・
    // 負数・極端に巨大な値）を弾く。既存の既定値（45～96px、12～65pt）に対して十分な余裕を持たせる。
    private const double MinPixels = 1, MaxPixels = 2000;
    private const double MinPoints = 1, MaxPoints = 1000;

    public ExcelLayoutSizes(
        double? handoutColumnAWidthPx = null,
        double? handoutColumnBWidthPx = null,
        double? handoutDayColumnWidthPx = null,
        double? handoutTitleRowHeight = null,
        double? overviewLabelColumnWidthPx = null,
        double? overviewDataColumnWidthPx = null,
        double? overviewClosedColumnWidthPx = null,
        double? overviewStandardRowHeight = null,
        double? overviewNameRowHeight = null,
        double? overviewSpacerRowHeight = null)
    {
        ValidatePixels(handoutColumnAWidthPx, nameof(handoutColumnAWidthPx));
        ValidatePixels(handoutColumnBWidthPx, nameof(handoutColumnBWidthPx));
        ValidatePixels(handoutDayColumnWidthPx, nameof(handoutDayColumnWidthPx));
        ValidatePoints(handoutTitleRowHeight, nameof(handoutTitleRowHeight));
        ValidatePixels(overviewLabelColumnWidthPx, nameof(overviewLabelColumnWidthPx));
        ValidatePixels(overviewDataColumnWidthPx, nameof(overviewDataColumnWidthPx));
        ValidatePixels(overviewClosedColumnWidthPx, nameof(overviewClosedColumnWidthPx));
        ValidatePoints(overviewStandardRowHeight, nameof(overviewStandardRowHeight));
        ValidatePoints(overviewNameRowHeight, nameof(overviewNameRowHeight));
        ValidatePoints(overviewSpacerRowHeight, nameof(overviewSpacerRowHeight));

        HandoutColumnAWidthPx = handoutColumnAWidthPx; HandoutColumnBWidthPx = handoutColumnBWidthPx;
        HandoutDayColumnWidthPx = handoutDayColumnWidthPx; HandoutTitleRowHeight = handoutTitleRowHeight;
        OverviewLabelColumnWidthPx = overviewLabelColumnWidthPx; OverviewDataColumnWidthPx = overviewDataColumnWidthPx;
        OverviewClosedColumnWidthPx = overviewClosedColumnWidthPx; OverviewStandardRowHeight = overviewStandardRowHeight;
        OverviewNameRowHeight = overviewNameRowHeight; OverviewSpacerRowHeight = overviewSpacerRowHeight;
    }

    public double? HandoutColumnAWidthPx { get; }
    public double? HandoutColumnBWidthPx { get; }
    public double? HandoutDayColumnWidthPx { get; }
    public double? HandoutTitleRowHeight { get; }
    public double? OverviewLabelColumnWidthPx { get; }
    public double? OverviewDataColumnWidthPx { get; }
    public double? OverviewClosedColumnWidthPx { get; }
    public double? OverviewStandardRowHeight { get; }
    public double? OverviewNameRowHeight { get; }
    public double? OverviewSpacerRowHeight { get; }

    // 取込み未実施（＝カスタマイズなし、全項目が既存の決め打ち値のまま）を表す既定値。
    public static readonly ExcelLayoutSizes Empty = new();

    /// <summary>
    /// xlsxから読み戻した生の値を取り込む際に使う。範囲外の値は（取込み元のシートが壊れていた・
    /// 校舎側の操作ミス等でも）例外にせず、その項目だけ「未指定」へフォールバックする
    /// （ExcelScheduleReportRenderer.TryReadHandoutStyleSettingsと同じ壊れていても出力は止めない方針）。
    /// </summary>
    public static double? SanitizePixelsOrNull(double value) => value is >= MinPixels and <= MaxPixels ? Math.Round(value, 2) : null;
    public static double? SanitizePointsOrNull(double value) => value is >= MinPoints and <= MaxPoints ? Math.Round(value, 2) : null;

    private static void ValidatePixels(double? value, string paramName)
    {
        if (value is { } v && v is < MinPixels or > MaxPixels)
            throw new ArgumentOutOfRangeException(paramName, $"列幅は{MinPixels}～{MaxPixels}px の範囲で指定してください。");
    }

    private static void ValidatePoints(double? value, string paramName)
    {
        if (value is { } v && v is < MinPoints or > MaxPoints)
            throw new ArgumentOutOfRangeException(paramName, $"行高さは{MinPoints}～{MaxPoints}pt の範囲で指定してください。");
    }
}
