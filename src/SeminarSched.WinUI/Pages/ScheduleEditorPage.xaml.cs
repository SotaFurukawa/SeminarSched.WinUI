using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SeminarSched.Application.Scheduling;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI;

namespace SeminarSched_WinUI.Pages;

public sealed partial class ScheduleEditorPage : WorkflowPageBase
{
    private readonly HashSet<long> _extraTeacherIds = [];
    private ScheduleBoard? _currentBoard;
    private long? _selectedDateId;
    private long? _loadedDataVersion;
    private readonly TranslateTransform _columnHeaderTransform = new();
    private readonly TranslateTransform _rowHeaderTransform = new();
    private readonly TranslateTransform _cornerTransform = new();
    private sealed record CellTag(long TimeSlotId, long TeacherId, bool Blocked);

    // ユーザー要望（checkpoint151）「未配置に残っているものを移そうとしてドラッグしているときに、
    // 生徒が出席不可にしているコマに禁止マークをつけるようにしておく」への対応。ドラッグ開始時に
    // その受講希望の生徒が選択中の日付で出席不可にしているコマIdをここへ保持し、RenderBoard()の
    // CreateCellで（既にグレー表示の出勤不可セルを除いて）禁止マークを重ねて表示する。
    private HashSet<long>? _draggedStudentUnavailableSlotIds;

    // 性能対策: 氏名検索欄は1文字ごとにgrid全体（講師列数×コマ数のBorder/StackPanel/Button一式）を
    // Children.Clear()から作り直すため、無変更でRenderBoard()を都度呼ぶと低速なPCで入力ごとに
    // 目に見えるカクつきが生じる。入力が一瞬止まってからまとめて1回だけ再描画する。
    private readonly DispatcherTimer _boardSearchDebounce = new() { Interval = TimeSpan.FromMilliseconds(250) };

    public ScheduleEditorPage()
    {
        InitializeComponent();
        _boardSearchDebounce.Tick += (_, _) => { _boardSearchDebounce.Stop(); RenderBoard(); };
    }

    private async void Page_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateUndoRedoButtons();
        var ready = EnsureProject(ProjectRequired);
        ContentPanel.IsEnabled = ready;
        if (ready) await ReloadEditorAsync();
    }

    private void UpdateUndoRedoButtons()
    {
        UndoButton.IsEnabled = ScheduleUndoState.UndoStack.Count > 0;
        RedoButton.IsEnabled = ScheduleUndoState.RedoStack.Count > 0;
    }

    private async void Undo_Click(object sender, RoutedEventArgs e)
    {
        if (ScheduleUndoState.UndoStack.Count == 0 || App.ProjectService.Current?.Path is not { } path) return;
        try
        {
            IsEnabled = false;
            if (!await EnsureFreshDataAsync(path)) return;
            var current = await App.ScheduleEditor.CaptureSnapshotAsync(path);
            var previous = ScheduleUndoState.UndoStack.Pop();
            ScheduleUndoState.RedoStack.Push(current);
            await App.ScheduleEditor.RestoreSnapshotAsync(path, previous);
            await ReloadEditorAsync();
            UpdateUndoRedoButtons();
            ToastNotificationState.ShowSuccess("元に戻しました");
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        { ShowEditorError(exception.Message); }
        finally { IsEnabled = true; }
    }

    private async void Redo_Click(object sender, RoutedEventArgs e)
    {
        if (ScheduleUndoState.RedoStack.Count == 0 || App.ProjectService.Current?.Path is not { } path) return;
        try
        {
            IsEnabled = false;
            if (!await EnsureFreshDataAsync(path)) return;
            var current = await App.ScheduleEditor.CaptureSnapshotAsync(path);
            var next = ScheduleUndoState.RedoStack.Pop();
            ScheduleUndoState.UndoStack.Push(current);
            await App.ScheduleEditor.RestoreSnapshotAsync(path, next);
            await ReloadEditorAsync();
            UpdateUndoRedoButtons();
            ToastNotificationState.ShowSuccess("やり直しました");
        }
        catch (Exception exception) when (exception is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        { ShowEditorError(exception.Message); }
        finally { IsEnabled = true; }
    }

    private void GoToOptimization_Click(object sender, RoutedEventArgs e) => Frame.Navigate(typeof(OptimizationPage));

    private async Task ReloadEditorAsync()
    {
        var path=App.ProjectService.Current?.Path;if(path is null)return;
        _loadedDataVersion=await App.ScheduleEditor.GetDataVersionAsync(path);
        HistoryList.ItemsSource=await App.ScheduleEditor.GetAuditHistoryAsync(path);
        await ReloadDiffAsync(path);
        await ReloadBoardDatesAsync(path);
        await ReloadBoardAsync();
    }

    private async Task ReloadDiffAsync(string path)
    {
        if (ScheduleUndoState.ReoptimizationBaseline is not { } baseline) { DiffCard.Visibility = Visibility.Collapsed; return; }
        var current = await App.ScheduleEditor.CaptureSnapshotAsync(path);
        var labels = await App.ScheduleEditor.GetLabelSetAsync(path);
        var (newlyPlaced, dateChanged, teacherChanged, unassigned, details) = ComputeDiff(baseline, current, labels);
        DiffCard.Visibility = Visibility.Visible;
        if (newlyPlaced == 0 && dateChanged == 0 && teacherChanged == 0 && unassigned == 0)
        {
            DiffSummary.Text = "比較対象との差分はありません。";
            DiffDetailList.ItemsSource = null;
            return;
        }
        DiffSummary.Text = $"新規配置: {newlyPlaced}件　日時変更: {dateChanged}件　講師変更: {teacherChanged}件　未配置化: {unassigned}件";
        DiffDetailList.ItemsSource = details;
    }

    // Python版の差分タブはカード単位の詳細（誰が・どう変わったか）を表示するため、集計件数に加えて
    // 受講希望（生徒/科目）ごとの変化内容も一覧化する。
    private sealed record DiffDetail(string Kind, string CardLabel, string Detail)
    {
        public override string ToString() => $"[{Kind}] {CardLabel}　{Detail}";
    }

    private static (int NewlyPlaced, int DateChanged, int TeacherChanged, int Unassigned, IReadOnlyList<DiffDetail> Details) ComputeDiff(ScheduleSnapshot before, ScheduleSnapshot after, ScheduleLabelSet labels)
    {
        var beforeByKey = before.Assignments.ToDictionary(a => (a.LessonRequestId, a.SessionIndex));
        var afterByKey = after.Assignments.ToDictionary(a => (a.LessonRequestId, a.SessionIndex));
        var newlyPlaced = 0; var dateChanged = 0; var teacherChanged = 0; var unassigned = 0;
        var details = new List<DiffDetail>();
        foreach (var (key, afterRow) in afterByKey)
        {
            var cardLabel = labels.Request(key.LessonRequestId);
            if (!beforeByKey.TryGetValue(key, out var beforeRow))
            {
                newlyPlaced++;
                details.Add(new DiffDetail("新規配置", cardLabel, $"{labels.DateSlot(afterRow.OpenDateId, afterRow.TimeSlotId)}（{labels.Teacher(afterRow.TeacherId)}）"));
                continue;
            }
            if (beforeRow.OpenDateId != afterRow.OpenDateId || beforeRow.TimeSlotId != afterRow.TimeSlotId)
            {
                dateChanged++;
                details.Add(new DiffDetail("日時変更", cardLabel, $"{labels.DateSlot(beforeRow.OpenDateId, beforeRow.TimeSlotId)} → {labels.DateSlot(afterRow.OpenDateId, afterRow.TimeSlotId)}"));
            }
            if (beforeRow.TeacherId != afterRow.TeacherId)
            {
                teacherChanged++;
                details.Add(new DiffDetail("講師変更", cardLabel, $"{labels.Teacher(beforeRow.TeacherId)} → {labels.Teacher(afterRow.TeacherId)}"));
            }
        }
        foreach (var key in beforeByKey.Keys)
        {
            if (afterByKey.ContainsKey(key)) continue;
            unassigned++;
            var beforeRow = beforeByKey[key];
            details.Add(new DiffDetail("未配置化", labels.Request(key.LessonRequestId), labels.DateSlot(beforeRow.OpenDateId, beforeRow.TimeSlotId)));
        }
        return (newlyPlaced, dateChanged, teacherChanged, unassigned, details);
    }

    private async Task ReloadBoardDatesAsync(string path)
    {
        var previous = (BoardDate.SelectedItem as OpenDateOption)?.Id;
        var dates = await App.ScheduleEditor.GetOpenDatesAsync(path);
        BoardDate.ItemsSource = dates;
        BoardDate.SelectedItem = dates.Count == 0 ? null : dates.FirstOrDefault(d => d.Id == previous) ?? dates[0];
    }

    private async void BoardDate_SelectionChanged(object sender, SelectionChangedEventArgs e) => await ReloadBoardAsync();

    // ユーザー要望（checkpoint151）「日付の横に、前や次の日付（授業日）を選択するように、日付の
    // 左右に矢印を追加してほしい」への対応。BoardDateのSelectedIndexを±1するだけで、
    // BoardDate_SelectionChangedが通常の手動選択時と同じ経路でボードを再読み込みする。
    private void PreviousDate_Click(object sender, RoutedEventArgs e) { if (BoardDate.SelectedIndex > 0) BoardDate.SelectedIndex--; }
    private void NextDate_Click(object sender, RoutedEventArgs e) { if (BoardDate.SelectedIndex < BoardDate.Items.Count - 1) BoardDate.SelectedIndex++; }

    private async Task ReloadBoardAsync()
    {
        var path = App.ProjectService.Current?.Path;
        if (path is null || BoardDate.SelectedItem is not OpenDateOption date)
        {
            _currentBoard = null; _selectedDateId = null; UnplacedList.ItemsSource = null; RenderBoard();
            return;
        }
        _selectedDateId = date.Id;
        _currentBoard = await App.ScheduleEditor.GetBoardAsync(path, date.Id, _extraTeacherIds);
        UnplacedList.ItemsSource = await App.ScheduleEditor.GetUnplacedSessionsAsync(path, date.Id);
        RenderBoard();
    }

    private void BoardSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        _boardSearchDebounce.Stop();
        _boardSearchDebounce.Start();
    }

    private void Page_Unloaded(object sender, RoutedEventArgs e) => _boardSearchDebounce.Stop();

    private void RenderBoard()
    {
        BoardGrid.Children.Clear();
        BoardGrid.RowDefinitions.Clear();
        BoardGrid.ColumnDefinitions.Clear();
        if (_currentBoard is not { } board || board.Slots.Count == 0)
        {
            BoardGrid.Children.Add(new TextBlock { Text = "この日は開講コマがありません。", Margin = new Thickness(8) });
            return;
        }
        var search = BoardSearch.Text?.Trim() ?? "";

        BoardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        foreach (var _ in board.Slots) BoardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        BoardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var _ in board.Teachers) BoardGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });

        void Place(FrameworkElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            BoardGrid.Children.Add(element);
        }

        var headerBackground = ResourceBrush("CardBackgroundFillColorDefaultBrush", Color.FromArgb(255, 250, 250, 250));
        Border HeaderCell(FrameworkElement content, TranslateTransform transform) => new()
        {
            Background = headerBackground,
            Padding = new Thickness(4),
            RenderTransform = transform,
            Child = content,
        };

        var corner = HeaderCell(new TextBlock(), _cornerTransform);
        Canvas.SetZIndex(corner, 2);
        Place(corner, 0, 0);
        for (var c = 0; c < board.Teachers.Count; c++)
        {
            var header = HeaderCell(new TextBlock { Text = board.Teachers[c].Label, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center }, _columnHeaderTransform);
            Canvas.SetZIndex(header, 1);
            Place(header, 0, c + 1);
        }

        for (var r = 0; r < board.Slots.Count; r++)
        {
            var slot = board.Slots[r];
            var header = HeaderCell(new TextBlock { Text = slot.Label, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center }, _rowHeaderTransform);
            Canvas.SetZIndex(header, 1);
            Place(header, r + 1, 0);
            for (var c = 0; c < board.Teachers.Count; c++)
            {
                var teacher = board.Teachers[c];
                Place(CreateCell(slot.TimeSlotId, teacher.TeacherId, board.Cell(slot.TimeSlotId, teacher.TeacherId), search), r + 1, c + 1);
            }
        }
        _columnHeaderTransform.Y = BoardScroll.VerticalOffset;
        _rowHeaderTransform.X = BoardScroll.HorizontalOffset;
        _cornerTransform.X = BoardScroll.HorizontalOffset; _cornerTransform.Y = BoardScroll.VerticalOffset;
    }

    private void BoardScroll_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        _columnHeaderTransform.Y = BoardScroll.VerticalOffset;
        _rowHeaderTransform.X = BoardScroll.HorizontalOffset;
        _cornerTransform.X = BoardScroll.HorizontalOffset; _cornerTransform.Y = BoardScroll.VerticalOffset;
    }

    private Border CreateCell(long timeSlotId, long teacherId, BoardCell? cell, string search)
    {
        var blocked = cell?.Blocked ?? false;
        var content = new StackPanel { Spacing = 2 };
        var toggle = new Button { Content = blocked ? "○" : "×", FontSize = 10, Padding = new Thickness(4, 0, 4, 0), HorizontalAlignment = HorizontalAlignment.Right, Tag = new CellTag(timeSlotId, teacherId, blocked) };
        toggle.Click += CellToggle_Click;
        content.Children.Add(toggle);
        foreach (var card in cell?.Cards ?? [])
            content.Children.Add(CreateCard(card, search));

        // ユーザー要望（checkpoint151）「未配置に残っているものを移そうとしてドラッグしているときに、
        // 生徒が出席不可にしているコマに禁止マークをつけるようにしておく。よくある丸に斜線のもの。
        // そこの上のレイヤーに(生徒出席不可)を書いておく。枠の中に書いておく。すでにグレー表示の
        // 四角には入れないようにする」への対応。出勤不可（blocked）のセルは既に別の視覚表現
        // （濃いグレー）があるため対象外にする。ドロップ自体は引き続き許可し（AllowDropは変えない）、
        // 実際に置こうとしたときの警告はBuildAddPreviewAsync/BuildMovePreviewAsyncの
        // 「生徒がアンケートで出席不可にしています。」メッセージ（Yellow判定・確認の上で配置可）に任せる。
        var studentUnavailable = !blocked && _draggedStudentUnavailableSlotIds?.Contains(timeSlotId) == true;
        FrameworkElement cellContent = content;
        if (studentUnavailable)
        {
            var overlay = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(200, 255, 235, 235)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 196, 43, 28)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(2),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
                IsHitTestVisible = false,
                Child = new StackPanel
                {
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Spacing = 2,
                    Children =
                    {
                        new TextBlock { Text = "🚫", FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center },
                        new TextBlock { Text = "(生徒出席不可)", FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromArgb(255, 150, 20, 10)), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center },
                    },
                },
            };
            cellContent = new Grid { Children = { content, overlay } };
        }

        var border = new Border
        {
            Padding = new Thickness(4),
            MinHeight = 112,
            // ユーザー指示「出勤不可コマは、もう少し黒目のグレーにしてください」への対応。テーマ資源
            // ControlFillColorDisabledBrush（既定では非常に薄いグレー）に頼らず、はっきり判別できる
            // 濃いめのグレーを明示的に指定する。
            Background = blocked ? new SolidColorBrush(Color.FromArgb(255, 176, 176, 176)) : ResourceBrush("CardBackgroundFillColorDefaultBrush", Color.FromArgb(255, 250, 250, 250)),
            BorderBrush = ResourceBrush("CardStrokeColorDefaultBrush", Color.FromArgb(255, 210, 210, 210)),
            BorderThickness = new Thickness(1),
            AllowDrop = !blocked,
            Tag = new CellTag(timeSlotId, teacherId, blocked),
            Child = cellContent,
        };
        border.DragOver += Cell_DragOver;
        border.Drop += Cell_Drop;
        return border;
    }

    private Border CreateCard(BoardCard card, string search)
    {
        var highlighted = !string.IsNullOrEmpty(search) && card.StudentLabel.Contains(search, StringComparison.CurrentCultureIgnoreCase);
        var content = new Grid();
        content.Children.Add(new TextBlock { Text = card.ToString(), FontSize = 11, TextWrapping = TextWrapping.Wrap });
        // ユーザー報告「手動配置したものの色がグレーになっている」への対応。手動配置の印は、以前は
        // BoardCard.ToString()が付ける✎の絵文字バッジだったが、環境によって絵文字グリフが無く
        // 代替のグレーのtofuボックスとして見えていたと考えられる。絵文字ではなく文字の「(手動)」を
        // カード右下に別途重ねて表示するよう変更した（ユーザー指示「色を変えるのではなくて、右下とかに
        // （手動）とかっておいてもいい」）。
        if (card.IsManual)
            content.Children.Add(new TextBlock { Text = "(手動)", FontSize = 9, Opacity = 0.7, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom });
        var border = new Border
        {
            Padding = new Thickness(6, 4, 6, 4),
            Margin = new Thickness(0, 2, 0, 0),
            CornerRadius = new CornerRadius(4),
            Background = ResourceBrush("CardBackgroundFillColorSecondaryBrush", Color.FromArgb(255, 235, 235, 235)),
            BorderThickness = new Thickness(highlighted ? 2 : 0),
            BorderBrush = highlighted ? new SolidColorBrush((Color)Application.Current.Resources["SystemAccentColor"]) : null,
            CanDrag = !card.IsLocked,
            Child = content,
        };
        border.DragStarting += (_, args) => { args.Data.SetText($"assignment:{card.AssignmentId}"); args.Data.RequestedOperation = DataPackageOperation.Move; };
        var flyout = new MenuFlyout();
        var lockItem = new MenuFlyoutItem { Text = card.IsLocked ? "ロックを解除" : "ロックする" };
        lockItem.Click += async (_, _) => await ExecuteEditorAsync(() => App.ScheduleEditor.SetLockedAsync(App.ProjectService.Current!.Path, card.AssignmentId, !card.IsLocked), card.IsLocked ? "ロックを解除しました" : "ロックしました");
        flyout.Items.Add(lockItem);
        if (card.IsManual && !card.IsLocked)
        {
            var removeItem = new MenuFlyoutItem { Text = "手動配置を削除" };
            removeItem.Click += async (_, _) => await ExecuteEditorAsync(() => App.ScheduleEditor.RemoveManualAsync(App.ProjectService.Current!.Path, card.AssignmentId), "手動配置を削除しました");
            flyout.Items.Add(removeItem);
        }
        border.ContextFlyout = flyout;
        return border;
    }

    private static Brush ResourceBrush(string key, Color fallback)
        => Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush ? brush : new SolidColorBrush(fallback);

    private async void CellToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CellTag cell } || App.ProjectService.Current?.Path is not { } path || _selectedDateId is not { } dateId) return;
        await ExecuteEditorAsync(() => App.ScheduleEditor.SetTeacherUnavailableAsync(path, cell.TeacherId, dateId, cell.TimeSlotId, !cell.Blocked), cell.Blocked ? "出勤可能にしました" : "出勤不可にしました", clearsHistory: true);
    }

    private void Cell_DragOver(object sender, DragEventArgs e)
        => e.AcceptedOperation = e.DataView.Contains(StandardDataFormats.Text) ? DataPackageOperation.Move : DataPackageOperation.None;

    private async void Cell_Drop(object sender, DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            if (sender is not FrameworkElement { Tag: CellTag cell } || cell.Blocked) return;
            if (!e.DataView.Contains(StandardDataFormats.Text)) return;
            if (App.ProjectService.Current?.Path is not { } path || _selectedDateId is not { } dateId) return;
            var text = await e.DataView.GetTextAsync();
            if (text.StartsWith("assignment:", StringComparison.Ordinal))
            {
                var id = long.Parse(text.AsSpan("assignment:".Length), CultureInfo.InvariantCulture);
                var (proceed, confirmSoftWarnings, reason) = await ResolveMovePreviewAsync(path, id, cell.TeacherId, dateId, cell.TimeSlotId);
                if (!proceed) return;
                await ExecuteEditorAsync(() => App.ScheduleEditor.MoveAsync(path, id, cell.TeacherId, dateId, cell.TimeSlotId, confirmSoftWarnings, reason), "配置を移動しました");
            }
            else if (text.StartsWith("request:", StringComparison.Ordinal))
            {
                var id = long.Parse(text.AsSpan("request:".Length), CultureInfo.InvariantCulture);
                var (proceed, confirmSoftWarnings, reason) = await ResolveAddPreviewAsync(path, id, cell.TeacherId, dateId, cell.TimeSlotId);
                if (!proceed) return;
                await ExecuteEditorAsync(() => App.ScheduleEditor.AddManualAsync(path, id, cell.TeacherId, dateId, cell.TimeSlotId, false, confirmSoftWarnings, reason), "手動配置を追加しました");
            }
        }
        finally { deferral.Complete(); }
    }

    private async void UnplacedList_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        if (e.Items.Count == 0 || e.Items[0] is not UnplacedSessionOption option) return;
        e.Data.SetText($"request:{option.LessonRequestId}");
        e.Data.RequestedOperation = DataPackageOperation.Move;

        if (App.ProjectService.Current?.Path is not { } path || _selectedDateId is not { } dateId) return;
        try
        {
            var slotIds = await App.ScheduleEditor.GetStudentUnavailableSlotIdsAsync(path, option.LessonRequestId, dateId);
            _draggedStudentUnavailableSlotIds = slotIds.Count == 0 ? null : slotIds.ToHashSet();
            if (_draggedStudentUnavailableSlotIds is not null) RenderBoard();
        }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            _draggedStudentUnavailableSlotIds = null;
        }
    }

    private void UnplacedList_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs e)
    {
        if (_draggedStudentUnavailableSlotIds is null) return;
        _draggedStudentUnavailableSlotIds = null;
        RenderBoard();
    }

    // ユーザー要望「時間割でカードを左側（未配置）にもどすことができるようにしてほしい」への対応。
    // 盤面のカード（CreateCardのCanDrag、"assignment:{id}"）をこの一覧へドロップすると、手動配置を
    // 削除する（右クリックの「手動配置を削除」と同じRemoveManualAsync経由）。自動配置・ロック済みの
    // カードをドロップした場合はRemoveManualAsync自身がInvalidOperationExceptionを投げ、
    // ExecuteEditorAsyncが既存の仕組みでエラー表示に変換する（クラッシュしない）。
    private void UnplacedList_DragOver(object sender, DragEventArgs e)
        => e.AcceptedOperation = e.DataView.Contains(StandardDataFormats.Text) ? DataPackageOperation.Move : DataPackageOperation.None;

    private async void UnplacedList_Drop(object sender, DragEventArgs e)
    {
        var deferral = e.GetDeferral();
        try
        {
            if (!e.DataView.Contains(StandardDataFormats.Text)) return;
            if (App.ProjectService.Current?.Path is not { } path) return;
            var text = await e.DataView.GetTextAsync();
            if (!text.StartsWith("assignment:", StringComparison.Ordinal)) return;
            var id = long.Parse(text.AsSpan("assignment:".Length), CultureInfo.InvariantCulture);
            await ExecuteEditorAsync(() => App.ScheduleEditor.RemoveManualAsync(path, id), "手動配置を削除しました");
        }
        finally { deferral.Complete(); }
    }

    private async void AddTeacher_Click(object sender, RoutedEventArgs e)
    {
        if (App.ProjectService.Current?.Path is not { } path) return;
        var all = await App.FixedLessons.GetTeachersAsync(path);
        var shown = (_currentBoard?.Teachers ?? Array.Empty<BoardTeacherColumn>()).Select(t => t.TeacherId).ToHashSet();
        var hidden = all.Where(t => !shown.Contains(t.Id)).ToList();
        if (hidden.Count == 0) { ShowEditorError("表示できる講師がありません。"); return; }
        var list = new ListView { ItemsSource = hidden, DisplayMemberPath = nameof(TeacherOption.Label), SelectionMode = ListViewSelectionMode.Single };
        var dialog = new ContentDialog { XamlRoot = XamlRoot, Title = "講師を表示", Content = list, PrimaryButtonText = "表示", CloseButtonText = "キャンセル", IsPrimaryButtonEnabled = false };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem is not null;
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && list.SelectedItem is TeacherOption picked)
        {
            _extraTeacherIds.Add(picked.Id);
            await ReloadBoardAsync();
        }
    }

    private async void ResetAll_Click(object sender,RoutedEventArgs e)
    {
        var dialog=new ContentDialog{XamlRoot=XamlRoot,Title="すべての配置をリセットしますか？",Content="ロック済み・手動配置を含む、この受講希望のすべての配置を削除します。元に戻す操作は使えません。",PrimaryButtonText="すべて削除",CloseButtonText="キャンセル",DefaultButton=ContentDialogButton.Close};
        if(await dialog.ShowAsync()!=ContentDialogResult.Primary)return;
        await ExecuteEditorAsync(async()=>await App.ScheduleEditor.ResetAllAsync(App.ProjectService.Current!.Path),"すべての配置をリセットしました",clearsHistory:true);
    }

    // ドラッグ移動の実行前にPython版と同じgreen/yellow/red判定を行う。redはエラー表示して中止、
    // yellowはソフト指標の悪化内容を確認ダイアログで提示し、ユーザーが理由を入力・確認した場合のみ
    // 実行を許可する（confirmSoftWarnings:trueで再度MoveAsyncを呼ぶ）。
    private async Task<(bool Proceed,bool ConfirmSoftWarnings,string? Reason)> ResolveMovePreviewAsync(string path,long assignmentId,long teacherId,long openDateId,long timeSlotId)
    {
        EditPreview preview;
        try
        {
            preview = await App.ScheduleEditor.PreviewMoveAsync(path, assignmentId, teacherId, openDateId, timeSlotId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            ShowEditorError(ex.Message);
            return (false, false, null);
        }
        if (preview.Decision == EditDecision.Red)
        {
            ShowEditorError(preview.Message);
            return (false, false, null);
        }
        if (preview.Decision == EditDecision.Green) return (true, false, null);

        var reasonBox = new TextBox { PlaceholderText = "変更理由（監査ログへ保存）" };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "△ " + preview.Message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new ListView { ItemsSource = preview.WorsenedDeltas.Select(d => d.Message).ToArray(), IsItemClickEnabled = false });
        panel.Children.Add(reasonBox);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "ソフト条件の悪化を確認",
            Content = panel,
            PrimaryButtonText = "変更する",
            CloseButtonText = "キャンセル",
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return (false, false, null);
        return (true, true, string.IsNullOrWhiteSpace(reasonBox.Text) ? null : reasonBox.Text);
    }

    // 手動配置（ドラッグ配置・フォーム配置・事前確定の3経路すべて）の実行前にgreen/yellow/red判定を行う。
    // ユーザー要望：条件を満たさない場合に即ブロックするのではなく、警告文を出してyes/noで選ばせたい。
    // redは物理的に成立しない配置（受講希望/コマが無効・必要回数を配置済み・生徒の二重配置）のみで、
    // 指導可能科目・出勤/出席可否・講師の同時担当上限はyellow（確認の上で配置可）へ倒す。
    private async Task<(bool Proceed,bool ConfirmSoftWarnings,string? Reason)> ResolveAddPreviewAsync(string path,long requestId,long teacherId,long openDateId,long timeSlotId)
    {
        EditPreview preview;
        try
        {
            preview = await App.ScheduleEditor.PreviewAddAsync(path, requestId, teacherId, openDateId, timeSlotId);
        }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            ShowEditorError(ex.Message);
            return (false, false, null);
        }
        if (preview.Decision == EditDecision.Red)
        {
            ShowEditorError(preview.Message);
            return (false, false, null);
        }
        if (preview.Decision == EditDecision.Green) return (true, false, null);

        var reasonBox = new TextBox { PlaceholderText = "配置理由（任意・監査ログへ保存）" };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = "△ " + preview.Message, TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(reasonBox);
        var dialog = new ContentDialog
        {
            XamlRoot = XamlRoot,
            Title = "条件を満たしていませんが配置しますか？",
            Content = panel,
            PrimaryButtonText = "はい（配置する）",
            CloseButtonText = "いいえ",
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return (false, false, null);
        return (true, true, string.IsNullOrWhiteSpace(reasonBox.Text) ? null : reasonBox.Text);
    }

    // 読み込み後に他経路（別途Excelで基本情報を編集して反映、別インスタンスでの編集等）でこの
    // プロジェクトのSQLiteファイルが変更されていないかを、編集操作の直前に確認する。PRAGMA data_version
    // は自分自身が最後に読み込んだ時点の値と比較するだけの軽量チェックで、Python版の
    // ScheduleEditService（コンテンツのfingerprintを保持し、書き込み前に不一致ならScheduleEditConflictError
    // を投げる）と同じ役割を果たす。不一致の場合は書き込みを行わず、最新の内容を読み込み直して知らせる。
    private async Task<bool> EnsureFreshDataAsync(string path)
    {
        if (_loadedDataVersion is not { } known) return true;
        var current = await App.ScheduleEditor.GetDataVersionAsync(path);
        if (current == known) return true;
        ScheduleUndoState.Clear();
        await ReloadEditorAsync();
        UpdateUndoRedoButtons();
        EditorStatus.Severity = InfoBarSeverity.Warning;
        EditorStatus.Title = "プロジェクトのデータが外部で変更されました";
        EditorStatus.Message = "読み込み後に他の操作（Excelでの基本情報の反映など）でデータが変更されたため、最新の内容に読み込み直しました。内容を確認し、必要であれば操作をやり直してください。";
        EditorStatus.IsOpen = true;
        return false;
    }

    private async Task ExecuteEditorAsync(Func<Task> action,string success,bool clearsHistory=false)
    {
        var path=App.ProjectService.Current?.Path;var snapshotPushed=false;
        try
        {
            IsEnabled=false;
            if(path is not null && !await EnsureFreshDataAsync(path))return;
            if(path is not null && !clearsHistory){ScheduleUndoState.Push(await App.ScheduleEditor.CaptureSnapshotAsync(path));snapshotPushed=true;}
            await action();
            if(clearsHistory)ScheduleUndoState.Clear();
            await ReloadEditorAsync();
            UpdateUndoRedoButtons();
            ToastNotificationState.ShowSuccess(success);
        }
        catch(Exception exception)when(exception is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            if(snapshotPushed){ScheduleUndoState.UndoStack.Pop();UpdateUndoRedoButtons();}
            ShowEditorError(exception.Message);
        }
        finally{IsEnabled=true;}
    }
    private void ShowEditorError(string message){EditorStatus.Severity=InfoBarSeverity.Error;EditorStatus.Title="時間割を編集できませんでした";EditorStatus.Message=message;EditorStatus.IsOpen=true;}
}
