using SeminarSched.Application.Settings;

namespace SeminarSched_WinUI;

// Fixed, centralized folders for output/forms generation, mirroring the Python reference app's
// AppData-based workspace instead of always starting a folder picker at a generic folder. Project
// files and backups have their own equivalents on ProjectService (DefaultProjectsDirectory /
// DefaultBackupDirectory) since those are Application-layer concerns shared with non-UI callers.
internal static class WorkspacePaths
{
    public static string Output { get; } = EnsureDirectory("Output");
    public static string Forms { get; } = EnsureDirectory("Forms");
    // ユーザー要望「出力（Excel/PDF生成）の実行前に確認」。プレビューは毎回同じ場所へ上書きする
    // （Outputのようにタイムスタンプ付きの新規フォルダーを都度作らない、使い捨ての見本専用フォルダー）。
    public static string Preview { get; } = EnsureDirectory("Preview");

    private static string EnsureDirectory(string name)
    {
        var path = Path.Combine(WorkspaceRootResolver.Current, "Workspace", name);
        Directory.CreateDirectory(path);
        return path;
    }
}
