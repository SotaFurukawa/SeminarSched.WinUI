namespace SeminarSched.Application.Output;

/// <summary>ユーザー要望「出力（Excel/PDF生成）の実行前に確認」への対応。「プレビューは例でOK」の
/// 方針どおり、実プロジェクトのデータではなくサンプルデータで、現在のOutputSettings（用紙・向き・
/// 余白・塗り色・週ごとシート出力トグル・レイアウトサイズ）を反映した見本ファイルを作る。
/// 自動作成を一度も実行していない（配置が1件も無い）プロジェクトでも、レイアウトだけは必ず確認できる。</summary>
public sealed record OutputPreviewResult(string ExcelPath, string PdfPath);

public interface IOutputPreviewService
{
    Task<OutputPreviewResult> GeneratePreviewAsync(string projectPath, string targetDirectory, CancellationToken cancellationToken = default);
}
