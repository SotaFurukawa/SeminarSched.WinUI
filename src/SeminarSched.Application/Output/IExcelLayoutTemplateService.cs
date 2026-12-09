using SeminarSched.Domain.Output;

namespace SeminarSched.Application.Output;

/// <summary>
/// ユーザー要望「デフォルトレイアウトをダウンロード→編集→再取込み方式」（中身を変えると出力の
/// たびにレイアウトが元に戻ってしまう問題への対応として、ユーザーが確定した方式）。
/// Excel上で列幅・行高さだけを編集できるサンプルxlsxを書き出し、編集後のファイルから列幅・行高さ
/// だけを読み戻す。配置・内容・色は対象外（<see cref="ExcelLayoutSizes"/>のコメント参照）。
/// このサービス自体はプロジェクトのOutputSettingsを更新しない（読み戻した値をどう保存するかは
/// 呼び出し側がIOutputSettingsRepository経由で行う）。
/// </summary>
public interface IExcelLayoutTemplateService
{
    /// <summary>projectPathの現在のOutputSettings.LayoutSizes（未カスタマイズなら決め打ちの既定値）を
    /// 反映したサンプルxlsxをtargetPathへ書き出す。</summary>
    Task ExportLayoutTemplateAsync(string projectPath, string targetPath, CancellationToken cancellationToken = default);

    /// <summary>sourcePathのxlsx（ExportLayoutTemplateAsyncが書き出した、またはそれを列幅・行高さだけ
    /// 編集したもの）から列幅・行高さを読み戻す。シートが無い・壊れている等の場合は例外にせず、
    /// 読み取れた項目だけを反映したExcelLayoutSizesを返す（読み取れない項目はnull＝既定値のまま）。</summary>
    Task<ExcelLayoutSizes> ImportLayoutTemplateAsync(string sourcePath, CancellationToken cancellationToken = default);
}
