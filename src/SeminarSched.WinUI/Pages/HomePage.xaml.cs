using Microsoft.Data.Sqlite;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using SeminarSched.Application.MasterData;
using SeminarSched.Application.Projects;
using SeminarSched.Application.Settings;
using SeminarSched.Domain.Projects;
using SeminarSched.Domain.Scheduling;
using Windows.Storage;
using Windows.System;
using WinRT.Interop;

namespace SeminarSched_WinUI.Pages;

public sealed partial class HomePage : Page
{
    public HomePage()
    {
        InitializeComponent();
    }

    private bool _initialized;

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        // 旧実装はNumberBox.Valueが未設定時double.NaNであることを見落とし、"==0"で初回判定していた
        // ため既定値設定・イベント購読が一度も走らないバグがあった（年度の初期値が今の年度にならない）。
        // 年度は一時DatePicker（年のみのドラムロール）へ置き換えていたが、DayVisible/MonthVisible=Falseでも
        // 非表示にした日・月の列幅が回収されず右寄りの空白ができる不具合があったためNumberBoxへ戻した。
        // NaN判定バグを再発させないよう、ここでは明示的なbool flagで「このPageインスタンスでは初回だけ」
        // 実行し、AcademicYearBox.Valueもこの中で明示的に既定値（今の年）を設定する。
        if (!_initialized)
        {
            _initialized = true;
            AcademicYearBox.Value = DateTime.Now.Year;
            StartDatePicker.Date = DateTimeOffset.Now.Date;
            EndDatePicker.Date = DateTimeOffset.Now.Date.AddDays(30);
            AcademicYearBox.ValueChanged += ProjectDefinition_Changed;
            SeasonBox.SelectionChanged += ProjectDefinition_Changed;
        }

        RefreshGeneratedTitle();
        RefreshCurrentProject();
        SharedRosterPathText.Text = $"保存先: {App.SharedRosterStore.WorkbookPath}";
        SharedRosterLastModifiedText.Text = BuildLastModifiedText(App.SharedRosterStore.WorkbookPath);
        await RefreshRecentProjectsAsync();
    }

    // ユーザー要望「一人の講師が同時に担当できる生徒数は、集団授業の日程を考慮するにチェックが
    // 入っていない限り変更できないようにする。チェックが外れたら2（既定）に戻す」への対応。
    // 個別指導の既定運用（1対2）から外れた人数（集団授業相当）は、集団授業を行うプロジェクトでのみ
    // 意味を持つため、このチェックボックスと連動させる。
    private async void EditSharedRoster_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SetBusy(true);
            var path = await App.SharedRosterStore.EnsureWorkbookAsync();
            SharedRosterPathText.Text = $"保存先: {path}";
            SharedRosterLastModifiedText.Text = BuildLastModifiedText(path);
            var opened = await Launcher.LaunchFileAsync(await StorageFile.GetFileFromPathAsync(path));
            ShowStatus(opened ? InfoBarSeverity.Success : InfoBarSeverity.Warning, opened ? "共通名簿Excelを開きました" : "既定のアプリで開けませんでした", path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException or FileNotFoundException)
        {
            ShowStatus(InfoBarSeverity.Error, "共通名簿Excelを開けませんでした", exception.Message);
        }
        finally { SetBusy(false); }
    }

    // ユーザー要望「基本情報の保存先excelなど、保存先を開けてもいいものがいくつかある。
    // そういった箇所にフォルダを開くのボタンをさらに増やしてほしい」への対応。
    private async void OpenSharedRosterFolder_Click(object sender, RoutedEventArgs e)
    {
        var directory = Path.GetDirectoryName(App.SharedRosterStore.WorkbookPath);
        if (directory is not null) await OpenFolderAsync(directory);
    }

    private async void NewSharedRosterTemplate_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileSavePicker(GetWindowId()) { SuggestedFolder = ProjectService.DefaultProjectsDirectory, SuggestedFileName = "生徒・講師_基本情報" };
            picker.FileTypeChoices.Add("Excelブック", [".xlsx"]);
            var file = await picker.PickSaveFileAsync();
            if (file is null) return;
            SetBusy(true);
            await App.SharedRosterStore.ExportBlankTemplateAsync(file.Path);
            var opened = await Launcher.LaunchFileAsync(await StorageFile.GetFileFromPathAsync(file.Path));
            ShowStatus(opened ? InfoBarSeverity.Success : InfoBarSeverity.Warning, opened ? "新しい基本情報テンプレートを保存しました" : "既定のアプリで開けませんでした", file.Path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or FileNotFoundException)
        {
            ShowStatus(InfoBarSeverity.Error, "テンプレートを保存できませんでした", exception.Message);
        }
        finally { SetBusy(false); }
    }

    private async void ImportSharedRoster_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker(GetWindowId()) { SuggestedFolder = ProjectService.DefaultProjectsDirectory };
        picker.FileTypeFilter.Add(".xlsx");
        var file = await picker.PickSingleFileAsync();
        if (file is null) return;
        await ReflectSharedRosterSourceAsync(file.Path);
    }

    // ユーザー報告「基本情報.xlsxを変更しましたが、①設定で生徒の項目を見ると反映されていないのです」
    // への対応。原因を調査したところ、「Excelで基本情報を編集」は共通正本のExcelファイルを直接開いて
    // 編集させるだけで、そこへの直接編集はどこにも読み戻されない（共通正本の実体は`roster.db`という
    // 別のSQLiteで、Excelファイルはそこから書き出された一方向のスナップショットに過ぎない）ことが
    // 判明した。既存の「作成した基本情報を反映」は、ファイル選択ダイアログで別のExcelファイルを
    // 選び直す（＝「新規で基本情報を作成」した別ファイルを取り込む）ための機能で、「直接編集した
    // 同じファイルを反映する」という用途には向いていなかった（ファイルを選び直す必要があり、
    // 見つけにくい）。「Excelで基本情報を編集」のすぐ隣に、ファイル選択なしで共通正本のExcelファイル
    // （このボタンで開いたのと同じファイル）をそのまま取り込むボタンを追加した。
    private async void ReflectSharedRosterEdits_Click(object sender, RoutedEventArgs e)
    {
        if (!File.Exists(App.SharedRosterStore.WorkbookPath))
        {
            ShowStatus(InfoBarSeverity.Warning, "反映できませんでした", "先に「Excelで基本情報を編集」でファイルを開いて保存してください。");
            return;
        }
        await ReflectSharedRosterSourceAsync(App.SharedRosterStore.WorkbookPath);
    }

    private async Task ReflectSharedRosterSourceAsync(string sourcePath)
    {
        try
        {
            SetBusy(true);
            var preview = await App.SharedRosterStore.PreviewImportAsync(sourcePath);
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = preview.HasErrors ? "取込エラーがあります" : "共通名簿へ反映しますか？",
                Content = new ScrollViewer { MaxHeight = 480, Content = new TextBlock { Text = BuildSharedRosterPreviewSummary(preview), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true } },
                CloseButtonText = preview.HasErrors ? "閉じる" : "キャンセル",
                PrimaryButtonText = preview.HasErrors ? null : "反映する",
                DefaultButton = preview.HasErrors ? ContentDialogButton.Close : ContentDialogButton.Primary,
            };
            SetBusy(false);
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;

            SetBusy(true);
            var result = await App.SharedRosterStore.ApplyImportAsync(preview);
            var message = $"{result.ImportedRows}行（警告{result.WarningCount}件）";
            if (App.ProjectService.Current is { } current)
            {
                var projectResult = await App.SharedRosterStore.CopyIntoProjectAsync(current.Path);
                if (projectResult is not null) message += "。現在開いているプロジェクトへも反映しました";
            }
            SharedRosterLastModifiedText.Text = BuildLastModifiedText(App.SharedRosterStore.WorkbookPath);
            ShowStatus(InfoBarSeverity.Success, "共通名簿を反映しました", message);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or SqliteException)
        {
            ShowStatus(InfoBarSeverity.Error, "反映できませんでした", exception.Message);
        }
        finally { SetBusy(false); }
    }

    // 新しい季節講習を迎える際に、共通名簿（年度をまたぐ正本）の生徒学年をまとめて繰り上げる。
    // 現在開いているプロジェクトへは自動反映しない（進行中のprojectを意図せず書き換えないため。
    // 反映したい場合は既存の「作成した基本情報を反映」を別途使う）。
    private async void AdvanceGrades_Click(object sender, RoutedEventArgs e)
    {
        var confirm = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "学年を一括で繰り上げますか？",
            Content = "共通名簿に登録されている在籍中の生徒全員の学年を1つ繰り上げます。高3の生徒は既卒として在籍を停止します（一覧ではグレー表示・チェックなしになります）。この操作は元に戻せません。",
            PrimaryButtonText = "繰り上げる",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Close,
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary) return;

        try
        {
            SetBusy(true);
            var result = await App.SharedRosterStore.AdvanceStudentGradesAsync();
            SharedRosterLastModifiedText.Text = BuildLastModifiedText(App.SharedRosterStore.WorkbookPath);
            ShowStatus(InfoBarSeverity.Success, "学年を繰り上げました", $"繰り上げ{result.AdvancedCount}名（うち既卒{result.GraduatedCount}名）");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SqliteException)
        {
            ShowStatus(InfoBarSeverity.Error, "学年を繰り上げられませんでした", exception.Message);
        }
        finally { SetBusy(false); }
    }

    private static string BuildSharedRosterPreviewSummary(SharedRosterPreview preview)
    {
        var lines = new List<string> { "シート                         件数" };
        foreach (var (name, count) in new (string, int)[] { ("生徒", preview.StudentCount), ("講師", preview.TeacherCount), ("科目", preview.SubjectCount), ("講師対応科目", preview.QualificationCount), ("通常授業", preview.RegularLessonCount), ("NGリスト", preview.ExclusionCount) })
            lines.Add($"{name,-14} {count,4}");
        if (preview.Issues.Count != 0)
        {
            lines.Add(""); lines.Add($"検証結果（エラー{preview.Issues.Count(issue => issue.Severity == SharedRosterIssueSeverity.Error)}件・警告{preview.Issues.Count(issue => issue.Severity == SharedRosterIssueSeverity.Warning)}件）");
            lines.AddRange(preview.Issues.Take(100).Select(issue => $"{issue.SheetName} {(issue.RowNumber is null ? "" : $"{issue.RowNumber}行 ")}{issue.ColumnName}: {issue.Message}"));
            if (preview.Issues.Count > 100) lines.Add($"ほか{preview.Issues.Count - 100}件");
        }
        return string.Join(Environment.NewLine, lines);
    }

    private void MaxStudentsPerTeacherEnableCheck_Changed(object sender, RoutedEventArgs e)
    {
        var enabled = MaxStudentsPerTeacherEnableCheck.IsChecked == true;
        MaxStudentsPerTeacherBox.IsEnabled = enabled;
        if (!enabled) MaxStudentsPerTeacherBox.Value = 2;
    }

    private async void CreateProject_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var definition = BuildDefinition();
            var picker = new FolderPicker(GetWindowId()) { SuggestedFolder = ProjectService.DefaultProjectsDirectory };
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null)
            {
                return;
            }

            var (path, renamed) = ResolveUniqueProjectPath(folder.Path, definition.Title);
            SetBusy(true);
            var summary = await App.ProjectService.CreateAsync(path, definition);
            // ユーザー要望「担当する生徒の人数（1対2）をデフォルト値とし、新しいプロジェクトの部分で
            // 選択できるようにしたい」への対応。既定2以外が選ばれた場合はもちろん、2のままでも
            // 明示的に保存しておく（SchedulingPolicyテーブルへ行が無ければDefaultへfallbackするだけ
            // なので省略しても動作は変わらないが、後から「①設定」を開いたときに実際に保存されている
            // 値と表示が一致するようにするため）。
            var maxStudentsPerTeacher = (int)Math.Clamp(double.IsNaN(MaxStudentsPerTeacherBox.Value) ? 2 : MaxStudentsPerTeacherBox.Value, 1, 10);
            // v1.18.0: 探索方針はプロジェクトの既定（コマ数の偏り＝均等・出勤日＝減らす・授業日＝減らす・
            // 1コマの対応人数＝多くする）で保存する。以前の`new SchedulingPolicy(n)`は全方針「考慮しない」だった。
            await App.SchedulingPolicy.SaveAsync(summary.Path, SchedulingPolicy.CreateDefault(maxStudentsPerTeacher));
            var sharedRosterResult = await App.SharedRosterStore.CopyIntoProjectAsync(summary.Path);
            await App.RecentProjects.TouchAsync(summary.Path, summary.Title);
            RefreshCurrentProject();
            await RefreshRecentProjectsAsync();
            var detail = sharedRosterResult is null ? summary.Title : $"{summary.Title}（共通名簿から{sharedRosterResult.ImportedRows}行を反映）";
            if (renamed)
            {
                ShowStatus(InfoBarSeverity.Warning, "同名のプロジェクトファイルが既に存在したため名前を変更しました", $"「{Path.GetFileNameWithoutExtension(path)}」として保存しました。{detail}");
            }
            else
            {
                ShowStatus(InfoBarSeverity.Success, "プロジェクトを作成しました", detail);
            }
            App.Logger.Info("Project created");
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException or SqliteException or InvalidDataException or InvalidOperationException)
        {
            ShowStatus(InfoBarSeverity.Error, "プロジェクトを作成できませんでした", exception.Message);
            App.Logger.Error("Project creation failed", exception);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OpenProject_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker(GetWindowId()) { SuggestedFolder = ProjectService.DefaultProjectsDirectory };
            picker.FileTypeFilter.Add(ProjectService.ProjectExtension);
            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            SetBusy(true);
            var summary = await App.ProjectService.OpenAsync(file.Path);
            await App.RecentProjects.TouchAsync(summary.Path, summary.Title);
            RefreshCurrentProject();
            await RefreshRecentProjectsAsync();
            ShowStatus(InfoBarSeverity.Success, "プロジェクトを開きました", summary.Title);
            App.Logger.Info("Project opened");
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or SqliteException)
        {
            ShowStatus(InfoBarSeverity.Error, "プロジェクトを開けませんでした", exception.Message);
            App.Logger.Error("Project open failed", exception);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void CloseProject_Click(object sender, RoutedEventArgs e)
    {
        App.ProjectService.Close();
        RefreshCurrentProject();
        ShowStatus(InfoBarSeverity.Informational, "プロジェクトを閉じました", string.Empty);
        App.Logger.Info("Project closed");
    }

    private async void OpenCurrentProjectFolder_Click(object sender, RoutedEventArgs e)
    {
        var current = App.ProjectService.Current;
        if (current is null) { ShowStatus(InfoBarSeverity.Warning, "フォルダーを開けません", "先にプロジェクトを開いてください。"); return; }
        var directory = Path.GetDirectoryName(current.Path);
        if (directory is not null) await OpenFolderAsync(directory);
    }

    private async void RecentProject_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not RecentProjectRow row) return;
        await OpenRecentProjectAsync(row.Entry.Path);
    }

    private async void OpenRecentProjectButton_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;
        await OpenRecentProjectAsync(path);
    }

    private async Task OpenRecentProjectAsync(string path)
    {
        try
        {
            SetBusy(true);
            var summary = await App.ProjectService.OpenAsync(path);
            await App.RecentProjects.TouchAsync(summary.Path, summary.Title);
            RefreshCurrentProject();
            await RefreshRecentProjectsAsync();
            ShowStatus(InfoBarSeverity.Success, "プロジェクトを開きました", summary.Title);
        }
        catch (FileNotFoundException)
        {
            await App.RecentProjects.RemoveAsync(path);
            await RefreshRecentProjectsAsync();
            ShowStatus(InfoBarSeverity.Warning, "プロジェクトが見つかりません", "履歴から削除しました。");
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or SqliteException)
        {
            ShowStatus(InfoBarSeverity.Error, "プロジェクトを開けませんでした", exception.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void HideRecentProject_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;
        try
        {
            await App.RecentProjects.RemoveAsync(path);
            await RefreshRecentProjectsAsync();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus(InfoBarSeverity.Warning, "履歴を更新できませんでした", exception.Message);
        }
    }

    private async void OpenRecentProjectFolder_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string path }) return;
        var directory = Path.GetDirectoryName(path);
        if (directory is null) return;
        await OpenFolderAsync(directory);
    }

    // ユーザー報告「2 アンケート作成で保存先を開こうとしてもエクスプローラーが起動しない
    // （クライアント環境、Windows 11）」への対応。Process.Start(UseShellExecute: true)は
    // Win32のShellExecuteEx経由で、MSIXパッケージ化されたアプリのAppContainerから呼び出した
    // ときの挙動が実行環境によって不安定になりうる。OutputPage.OpenOutputFolder_Clickが既に
    // 使っているWindows.System.Launcher（パッケージ化アプリ向けのWinRT API）へ統一し、全ての
    // 「フォルダーを開く」ボタンで共有する。
    private async Task OpenFolderAsync(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
            {
                ShowStatus(InfoBarSeverity.Error, "フォルダーを開けませんでした", $"フォルダーが見つかりません: {directory}");
                return;
            }
            var folder = await StorageFolder.GetFolderFromPathAsync(directory);
            var opened = await Launcher.LaunchFolderAsync(folder);
            if (!opened) ShowStatus(InfoBarSeverity.Error, "フォルダーを開けませんでした", $"エクスプローラーを起動できませんでした。手動で次のフォルダーを開いてください: {directory}");
        }
        catch (Exception exception) when (exception is FileNotFoundException or UnauthorizedAccessException)
        {
            ShowStatus(InfoBarSeverity.Error, "フォルダーを開けませんでした", exception.Message);
        }
    }

    // 「最終更新日」はRecentProjectEntry.LastOpenedUtc（このアプリで最後に開いた日時）ではなく、
    // ファイル自体の実際の更新日時をその場で読み直して表示する（バックアップ復元等アプリの
    // 「開く」操作を経ない変更でも正しい値になるようにするため）。
    private sealed record RecentProjectRow(RecentProjectEntry Entry, string LastModifiedText)
    {
        public string Title => Entry.Title;
        public string Path => Entry.Path;
    }

    private static string BuildLastModifiedText(string path)
    {
        try
        {
            return File.Exists(path)
                ? $"最終更新日: {File.GetLastWriteTime(path):yyyy-MM-dd HH:mm}"
                : "最終更新日: 不明（ファイルが見つかりません）";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return "最終更新日: 不明";
        }
    }

    private async Task RefreshRecentProjectsAsync()
    {
        try
        {
            var entries = await App.RecentProjects.GetAsync();
            RecentProjectsList.ItemsSource = entries.Select(entry => new RecentProjectRow(entry, BuildLastModifiedText(entry.Path))).ToArray();
            NoRecentProjectsText.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ShowStatus(InfoBarSeverity.Warning, "最近使ったプロジェクトを読み込めませんでした", exception.Message);
        }
    }

    private async void CreateBackup_Click(object sender, RoutedEventArgs e)
    {
        var current = App.ProjectService.Current;
        if (current is null)
        {
            ShowStatus(InfoBarSeverity.Warning, "バックアップを作成できません", "先にプロジェクトを開いてください。");
            return;
        }

        try
        {
            var backupName = $"{current.Title}_backup_{DateTime.Now:yyyyMMdd_HHmmss}{ProjectService.ProjectExtension}";
            SetBusy(true);
            var path = await App.ProjectService.CreateBackupAsync(Path.Combine(ProjectService.DefaultBackupDirectory, backupName));
            ShowStatus(InfoBarSeverity.Success, "バックアップを作成しました", path);
            App.Logger.Info("Backup created");
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or SqliteException)
        {
            ShowStatus(InfoBarSeverity.Error, "バックアップを作成できませんでした", exception.Message);
            App.Logger.Error("Backup creation failed", exception);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OpenBackupFolder_Click(object sender, RoutedEventArgs e) => await OpenFolderAsync(ProjectService.DefaultBackupDirectory);

    private async void RestoreBackup_Click(object sender, RoutedEventArgs e)
    {
        if (App.ProjectService.Current is null)
        {
            ShowStatus(InfoBarSeverity.Warning, "復元できません", "復元先のプロジェクトを先に開いてください。");
            return;
        }

        try
        {
            var picker = new FileOpenPicker(GetWindowId()) { SuggestedFolder = ProjectService.DefaultBackupDirectory };
            picker.FileTypeFilter.Add(ProjectService.ProjectExtension);
            var file = await picker.PickSingleFileAsync();
            if (file is null)
            {
                return;
            }

            var confirmation = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "バックアップから復元しますか？",
                Content = "現在のプロジェクトを選択したバックアップの内容で置き換えます。",
                PrimaryButtonText = "復元する",
                CloseButtonText = "キャンセル",
                DefaultButton = ContentDialogButton.Close,
            };
            if (await confirmation.ShowAsync() != ContentDialogResult.Primary)
            {
                return;
            }

            SetBusy(true);
            var restored = await App.ProjectService.RestoreBackupAsync(file.Path);
            RefreshCurrentProject();
            ShowStatus(InfoBarSeverity.Success, "プロジェクトを復元しました", restored.Title);
            App.Logger.Info("Project restored from backup");
        }
        catch (Exception exception) when (exception is InvalidDataException or IOException or UnauthorizedAccessException or SqliteException)
        {
            ShowStatus(InfoBarSeverity.Error, "プロジェクトを復元できませんでした", exception.Message);
            App.Logger.Error("Project restore failed", exception);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void SaveAs_Click(object sender,RoutedEventArgs e)
    {
        var current=App.ProjectService.Current;if(current is null){ShowStatus(InfoBarSeverity.Warning,"複製できません","先にプロジェクトを開いてください。");return;}
        try{var picker=new FolderPicker(GetWindowId()){SuggestedFolder=ProjectService.DefaultProjectsDirectory};var folder=await picker.PickSingleFolderAsync();if(folder is null)return;var name=$"{current.Title}_copy_{DateTime.Now:yyyyMMdd_HHmmss}{ProjectService.ProjectExtension}";SetBusy(true);var copy=await App.ProjectService.SaveAsAsync(Path.Combine(folder.Path,name));await App.RecentProjects.TouchAsync(copy.Path,copy.Title);RefreshCurrentProject();await RefreshRecentProjectsAsync();ShowStatus(InfoBarSeverity.Success,"複製へ切り替えました",copy.Path);}catch(Exception ex)when(ex is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException){ShowStatus(InfoBarSeverity.Error,"複製できませんでした",ex.Message);}finally{SetBusy(false);}
    }

    // 同名のプロジェクトファイルが既に存在する場合、エラーで止めるのではなくExplorerのファイル
    // 複製時と同じ流儀で「(2)」「(3)」…を付けた空いている名前を探す。project本体のTitle列は
    // 変更しない（あくまでディスク上のファイル名だけの衝突回避）。
    private static (string Path, bool Renamed) ResolveUniqueProjectPath(string folderPath, string baseTitle)
    {
        var candidate = Path.Combine(folderPath, baseTitle + ProjectService.ProjectExtension);
        if (!File.Exists(candidate))
        {
            return (candidate, false);
        }
        for (var suffix = 2; ; suffix++)
        {
            var alternative = Path.Combine(folderPath, $"{baseTitle}({suffix}){ProjectService.ProjectExtension}");
            if (!File.Exists(alternative))
            {
                return (alternative, true);
            }
        }
    }

    private void ProjectDefinition_Changed(object? sender, object e)
    {
        UpdateOtherSeasonNameVisibility();
        RefreshGeneratedTitle();
    }

    private void UpdateOtherSeasonNameVisibility()
    {
        var isOther = (SeasonBox.SelectedItem as ComboBoxItem)?.Tag as string == "4";
        OtherSeasonNameBox.Visibility = isOther ? Visibility.Visible : Visibility.Collapsed;
    }

    private CourseProjectDefinition BuildDefinition()
    {
        var seasonItem = SeasonBox.SelectedItem as ComboBoxItem
            ?? throw new ArgumentException("講習区分を選択してください。");
        if (!int.TryParse(Convert.ToString(seasonItem.Tag), out var seasonValue))
        {
            throw new ArgumentException("講習区分が正しくありません。");
        }

        var start = StartDatePicker.Date
            ?? throw new ArgumentException("開始日を選択してください。");
        var end = EndDatePicker.Date
            ?? throw new ArgumentException("終了日を選択してください。");
        return CourseProjectDefinition.Create(
            (int)AcademicYearBox.Value,
            (CourseSeason)seasonValue,
            DateOnly.FromDateTime(start.DateTime),
            DateOnly.FromDateTime(end.DateTime),
            ConsiderGroupLessonsCheck.IsChecked==true,
            OtherSeasonNameBox.Text);
    }

    private void RefreshGeneratedTitle()
    {
        try
        {
            GeneratedTitleBox.Text = BuildDefinition().Title;
        }
        catch (ArgumentException)
        {
            GeneratedTitleBox.Text = string.Empty;
        }
    }

    private void RefreshCurrentProject()
    {
        ScheduleUndoState.Clear();
        var current = App.ProjectService.Current;
        CurrentProjectTitle.Text = current?.Title ?? "プロジェクトは開かれていません";
        // ユーザー指摘（checkpoint122）「プロジェクトを開いていないときの謎の隙間が気になる」
        // への対応。空文字のTextBlockも1行分の高さを確保してしまうため、プロジェクト未選択時は
        // Visibility自体をCollapsedにして隙間ができないようにする。
        var hasCurrent = current is not null;
        CurrentProjectPeriod.Visibility = hasCurrent ? Visibility.Visible : Visibility.Collapsed;
        CurrentProjectPath.Visibility = hasCurrent ? Visibility.Visible : Visibility.Collapsed;
        CurrentProjectPeriod.Text = current is null
            ? string.Empty
            : $"{current.StartDate:yyyy年M月d日} ～ {current.EndDate:yyyy年M月d日}";
        CurrentProjectPath.Text = current?.Path ?? string.Empty;
    }

    private static WindowId GetWindowId()
    {
        var window = App.MainWindow ?? throw new InvalidOperationException("The main window is not available.");
        return Win32Interop.GetWindowIdFromWindow(WindowNative.GetWindowHandle(window));
    }

    private void SetBusy(bool isBusy) => IsEnabled = !isBusy;

    // ユーザー要望「保存などの成功通知を、固定位置のページ内表示ではなくスライドイン式の
    // 通知にしたい」への対応。Successはトーストへ、Warning/Errorは従来どおりページ内へ表示する。
    private void ShowStatus(InfoBarSeverity severity, string title, string message)
    {
        if (severity == InfoBarSeverity.Success) { ToastNotificationState.ShowSuccess(title); return; }
        StatusInfoBar.Severity = severity;
        StatusInfoBar.Title = title;
        StatusInfoBar.Message = message;
        StatusInfoBar.IsOpen = true;
    }
}
