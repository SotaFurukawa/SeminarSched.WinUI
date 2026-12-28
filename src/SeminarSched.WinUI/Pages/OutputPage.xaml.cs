using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.System;
namespace SeminarSched_WinUI.Pages;
public sealed partial class OutputPage : WorkflowPageBase
{
    private string? _outputDirectory;
    public OutputPage()=>InitializeComponent();
    private async void Page_Loaded(object sender,RoutedEventArgs e)
    {
        GenerateButton.IsEnabled=EnsureProject(ProjectRequired);
        if(GenerateButton.IsEnabled) await LoadLatestScoresAsync();
    }

    // ユーザー要望「様々なスコアもあるはずなので、それを表示できるようにしてみたい」への対応。
    // 直近に完了した自動作成の評価スコア（ScheduleEvaluationCalculatorが既に戦略同士の比較に
    // 使っている内訳）を読み出して表示する。自動作成を一度も実行していないプロジェクトでは
    // nullが返るため、パネルごと非表示のままにする。
    private async Task LoadLatestScoresAsync()
    {
        var evaluation = await App.ScheduleRun.GetLatestRunEvaluationAsync(App.ProjectService.Current!.Path);
        if(evaluation is null){ScorePanel.Visibility=Visibility.Collapsed;return;}
        ScoreUnassigned.Text=evaluation.UnassignedLessons.ToString();
        ScoreImportantPreferenceViolations.Text=evaluation.ImportantPreferenceViolations.ToString();
        // v1.17.x以前に保存された評価にはこの項目が無い（null）。0と表示すると誤解を招くため区別する。
        ScoreHandoffCount.Text=evaluation.HandoffCount is int handoffs?handoffs.ToString():"—（次回の自動作成から表示）";
        ScoreMajorPenalty.Text=evaluation.MajorPenalty.ToString();
        ScoreDistributionPenalty.Text=evaluation.DistributionPenalty.ToString();
        ScoreSpacingPenalty.Text=evaluation.SpacingPenalty.ToString();
        ScoreOtherSoftPenalty.Text=evaluation.OtherSoftPenalty.ToString();
        ScoreObjectiveValue.Text=evaluation.ObjectiveValue.ToString();
        ScorePanel.Visibility=Visibility.Visible;
    }
    // ユーザー要望「出力（Excel/PDF生成）の実行前に確認」への対応。「プレビューは例でOK」の方針
    // どおり、実データ（配置が無い＝自動作成前でも構わない）ではなくサンプルデータを使い、現在の
    // 出力設定（用紙・向き・余白・塗り色・レイアウトサイズ等）を反映した見本xlsx/pdfを既定の
    // ビューアーで開く（この画面専用の描画サーフェスを新設せず、既存の「選択したファイルを開く」等と
    // 同じWindows.System.Launcherパターンを再利用する）。
    private async void Preview_Click(object sender,RoutedEventArgs e)
    {
        if(!EnsureProject(ProjectRequired))return;
        try
        {
            IsEnabled=false;PreviewProgress.IsActive=true;
            var result=await App.OutputPreview.GeneratePreviewAsync(App.ProjectService.Current!.Path,WorkspacePaths.Preview);
            var excelOpened=await Launcher.LaunchFileAsync(await StorageFile.GetFileFromPathAsync(result.ExcelPath));
            var pdfOpened=await Launcher.LaunchFileAsync(await StorageFile.GetFileFromPathAsync(result.PdfPath));
            if(excelOpened||pdfOpened)ToastNotificationState.ShowSuccess("プレビューを開きました（サンプルデータです）");
            else{Status.Severity=InfoBarSeverity.Warning;Status.Title="プレビューを開けませんでした";Status.Message="既定のアプリで開けませんでした。";Status.IsOpen=true;}
        }
        catch(Exception ex){Status.Severity=InfoBarSeverity.Error;Status.Title="プレビューを生成できませんでした";Status.Message=$"{ex.GetType().Name}: {ex.Message}";Status.IsOpen=true;App.Logger.Error("Output preview generation failed",ex);}
        finally{PreviewProgress.IsActive=false;IsEnabled=true;}
    }

    private async void Generate_Click(object sender,RoutedEventArgs e)
    {
        try{IsEnabled=false;Progress.IsActive=true;ProgressText.Visibility=Visibility.Visible;var result=await App.OutputPackage.GenerateAsync(App.ProjectService.Current!.Path,WorkspacePaths.Output);ToastNotificationState.ShowSuccess($"出力しました（授業{result.AssignmentCount}件・未配置{result.UnassignedCount}件）");App.Logger.Info($"Output generated: assignments={result.AssignmentCount} unassigned={result.UnassignedCount}");
            _outputDirectory=result.DirectoryPath;
            var files=new List<OutputFileItem>{
                new(result.OverallExcelPath,Path.GetFileName(result.OverallExcelPath)),new(result.OverallPdfPath,Path.GetFileName(result.OverallPdfPath)),
                new(result.StudentHandoutsExcelPath,Path.GetFileName(result.StudentHandoutsExcelPath)),new(result.StudentHandoutsPdfPath,Path.GetFileName(result.StudentHandoutsPdfPath)),
                new(result.TeacherHandoutsExcelPath,Path.GetFileName(result.TeacherHandoutsExcelPath)),new(result.TeacherHandoutsPdfPath,Path.GetFileName(result.TeacherHandoutsPdfPath)),
                new(result.IssuesExcelPath,Path.GetFileName(result.IssuesExcelPath)),new(result.IssuesPdfPath,Path.GetFileName(result.IssuesPdfPath)),
                new(result.CombinedTeacherPacketExcelPath,Path.GetFileName(result.CombinedTeacherPacketExcelPath)),new(result.CombinedTeacherPacketPdfPath,Path.GetFileName(result.CombinedTeacherPacketPdfPath)),
            };
            if(Directory.Exists(result.TeacherPacketDirectory))
                files.AddRange(Directory.GetFiles(result.TeacherPacketDirectory).OrderBy(x=>x,StringComparer.Ordinal).Select(f=>new OutputFileItem(f,$"講師配布用講師別時間割/{Path.GetFileName(f)}")));
            GeneratedFiles.ItemsSource=files;OutputFilesPanel.Visibility=Visibility.Visible;
        // 出力は③帳票すべてをClosedXML/PDFレンダラー経由で生成する一連の大きな処理であり、他の画面の
        // 操作（入力検証等）のように想定される例外の種類を事前に絞り込める性質のものではない
        // （過去にも、report.Rowsのみから作ったteacherLabelsに出勤不可情報のみの講師のキーが無く
        // KeyNotFoundExceptionでアプリ全体がクラッシュした実績がある）。この画面だけは、原因不明の
        // 例外であっても握りつぶさずログへ全文記録した上で、アプリ全体をクラッシュさせる代わりに
        // エラーメッセージとして表示する（UnhandledExceptionはHandledを立てない限りここで止まらず
        // 最終的にアプリが強制終了するため、原因の手がかりがユーザー側にも開発側にも残らなかった）。
        }catch(Exception ex){Status.Severity=InfoBarSeverity.Error;Status.Title="出力できませんでした";Status.Message=$"{ex.GetType().Name}: {ex.Message}";Status.IsOpen=true;App.Logger.Error("Output generation failed",ex);}finally{Progress.IsActive=false;ProgressText.Visibility=Visibility.Collapsed;IsEnabled=true;}
    }

    private async void OpenSelectedFile_Click(object sender,RoutedEventArgs e)
    {
        if(GeneratedFiles.SelectedItem is not OutputFileItem item){Status.Severity=InfoBarSeverity.Warning;Status.Title="ファイルを選択してください";Status.Message="";Status.IsOpen=true;return;}
        try{var file=await StorageFile.GetFileFromPathAsync(item.Path);await Launcher.LaunchFileAsync(file);}
        catch(Exception ex)when(ex is FileNotFoundException or UnauthorizedAccessException){Status.Severity=InfoBarSeverity.Error;Status.Title="ファイルを開けませんでした";Status.Message=ex.Message;Status.IsOpen=true;}
    }

    private async void OpenOutputFolder_Click(object sender,RoutedEventArgs e)
    {
        if(_outputDirectory is null)return;
        try{var folder=await StorageFolder.GetFolderFromPathAsync(_outputDirectory);await Launcher.LaunchFolderAsync(folder);}
        catch(Exception ex)when(ex is FileNotFoundException or UnauthorizedAccessException){Status.Severity=InfoBarSeverity.Error;Status.Title="フォルダーを開けませんでした";Status.Message=ex.Message;Status.IsOpen=true;}
    }

    private sealed record OutputFileItem(string Path,string Display){public override string ToString()=>Display;}
}
