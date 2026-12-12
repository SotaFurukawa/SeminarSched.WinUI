using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using SeminarSched.Application;
using SeminarSched.Application.Licensing;
using SeminarSched.Application.Settings;
using SeminarSched.Application.Updates;
using SeminarSched.Domain.Licensing;
using SeminarSched_WinUI.Controls;
using SeminarSched_WinUI.Pages;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace SeminarSched_WinUI;

public sealed partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon("Assets/AppIcon.ico");

        // ⑤時間割自動作成は別画面(OptimizationPage)に切り替えても裏で継続するため、どの画面を
        // 見ていても進行状況が分かるようナビゲーションペイン下部（既定のSettings項目のすぐ上）に
        // 常設インジケーターを表示する。
        OptimizationRunState.Changed += OnOptimizationRunStateChanged;
        Closed += (_, _) => OptimizationRunState.Changed -= OnOptimizationRunStateChanged;
        NavView.DisplayModeChanged += (_, _) => RefreshOptimizationStatus();
        RefreshOptimizationStatus();

        // 3.1/3.2は、開いている（または作成時に）「集団授業の日程を考慮する」を有効にしたプロジェクトの
        // ときだけ表示する。プロジェクト未選択・当該オプション無効のプロジェクトでは常時非表示にする。
        App.ProjectService.Changed += OnProjectServiceChanged;
        Closed += (_, _) => App.ProjectService.Changed -= OnProjectServiceChanged;
        UpdateGroupLessonNavVisibility();

        // ユーザー要望（checkpoint122）「左側のタブにもこれらを選択できるようにしておきたい。
        // 設定を開いている間は...設定が開かれていないときはこれを表示しない」への対応。
        SetupPageNavState.Changed += OnSetupPageNavStateChanged;
        Closed += (_, _) => SetupPageNavState.Changed -= OnSetupPageNavStateChanged;
        RefreshSetupNavState();

        // ユーザー要望「保存などの成功通知を、iPhoneの通知のように上部からスライドインさせたい」
        // への対応。各ページはToastNotificationState.ShowSuccess()を呼ぶだけで、実際の表示は
        // ここ（ウィンドウに1つだけ存在するオーバーレイ）が担う。
        ToastNotificationState.Requested += OnToastRequested;
        Closed += (_, _) => ToastNotificationState.Requested -= OnToastRequested;
    }

    private bool _productKeyCheckStarted;

    // ユーザー要望（checkpoint124）「プロダクトキーを実装したい。アプリの初回立ち上げ時に
    // プロダクトキーを要求するようにする。2/1以降にアプリが立ち上げられた時も再度要求する」への
    // 対応。ContentDialogにはXamlRootが必要だが、コンストラクタ直後やActivate直後の時点では
    // まだ存在しない（実機確認: 無言で例外が握りつぶされ、ダイアログが一切表示されなかった）ため、
    // ルートGridのLoaded（実際にvisual treeへ接続された後）まで遅延させる
    // （詳細はdocs/adr/0006-product-key-licensing.md）。
    private void RootGrid_Loaded(object sender, RoutedEventArgs e)
    {
        if (_productKeyCheckStarted)
        {
            return;
        }

        _productKeyCheckStarted = true;
        _ = InitializeStartupChecksAsync();
    }

    private async Task InitializeStartupChecksAsync()
    {
        if (!await EnsureLicenseAuthorizedAsync())
        {
            return;
        }

        await CheckForUpdateIfDueAsync();
    }

    // オンラインプロダクトキー認証（ADR 0015）。ADR 0006のオフライン専用スキーム（直後の
    // EnsureProductKeyAuthorizedAsync以下）は、GASサーバーサイド検証・キーごとの失効・再発行という
    // ADR 0006のDeferred項目を実装するこちらに置き換えた。ユーザー指示「未認証の状態で起動したら、
    // 時間割の画面より先に認証画面を出す」に合わせ、起動ゲートとして呼ぶのはこちらだけにし、古い
    // EnsureProductKeyAuthorizedAsync以下のメソッド群はコードを削除せずそのまま残している
    // （ADR 0015「未決事項」：両スキームを並行稼働させるか、旧スキームを完全に撤去するかは
    // ユーザー確認待ち）。
    private async Task<bool> EnsureLicenseAuthorizedAsync()
    {
        var machineIdHash = App.MachineIdentifier.GetMachineIdHash();
        var stored = await App.LicenseStateStore.LoadAsync();
        if (stored is not null && stored.MachineIdHash == machineIdHash)
        {
            // ユーザー要望「次回からはネットにつながなくても起動できるようにする」「起動時に、
            // 保存されたPC識別子が今のPCと一致するか確認する」への対応。一致していれば今回は
            // GASへ問い合わせない。
            return true;
        }

        var accepted = false;
        // ユーザー要望（checkpoint201）「プロダクトキーの入力は前回のような枠にしてほしい。
        // ハイフンなどは入力させない」への対応。ADR 0006の旧オフラインキー入力
        // （直後のEnsureProductKeyAuthorizedAsync）と同じProductKeyEntryControlを、英数字5桁×
        // 4グループ（OnlineLicenseKey.GroupLength/GroupCount）向けに再利用する。
        var keyEntry = new ProductKeyEntryControl(
            groupSize: OnlineLicenseKey.GroupLength,
            groupCount: OnlineLicenseKey.GroupCount,
            isAllowedChar: char.IsAsciiLetterOrDigit);
        var progressRing = new ProgressRing { Width = 20, Height = 20, IsActive = false, Visibility = Visibility.Collapsed };
        var statusBar = new InfoBar { IsOpen = false, IsClosable = false };

        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "プロダクトキーの認証",
            PrimaryButtonText = "認証",
            SecondaryButtonText = "設定を開く",
            CloseButtonText = "終了",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "ShikiWariを利用するにはプロダクトキーを認証してください。プロダクトキーを所持していない、または不明な場合は契約事業者にお問い合わせください。",
                        TextWrapping = TextWrapping.Wrap,
                        MaxWidth = 360,
                    },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 8,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Children = { keyEntry, progressRing },
                    },
                    statusBar,
                },
            },
        };
        // ユーザー報告バグ: 既定のContentDialogは幅548px相当に固定されており、5桁×4グループ
        // （ハイフン込みで約20枠）のkeyEntryがそれより広いため、中央寄せのまま両端が切れて
        // 「4-5-5-4桁しか見えないし、入力もできない」状態になっていた。GoogleFormsGuide.csと
        // 同じ既知の回避策（ContentDialogMaxWidthの上書き）で、枠全体が収まる幅まで広げる。
        dialog.Resources["ContentDialogMaxWidth"] = 700d;

        dialog.Opened += (_, _) => keyEntry.FocusFirst();
        // ユーザー報告「入力できないから設定画面に飛んでアップデートもできない」への対応。
        // プロダクトキーを認証できない間は常にこのダイアログが起動をブロックし、「終了」以外に
        // 逃げ場が無かった（＝不具合で入力自体ができない版に当たると、修正版へのアップデート
        // 手段である設定画面にも永久に到達できない詰み状態になっていた）。このダイアログは
        // 閉じず（Cancel=true、未認証のままappを使われることを防ぐ）、設定ページだけを別ウィンドウ
        // で開けるようにし、そこから「アップデートを確認」「アップデートを行う」に到達できるようにする。
        dialog.SecondaryButtonClick += (_, args) =>
        {
            args.Cancel = true;
            OpenSettingsWithoutAuthorization();
        };
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            // ユーザー要望「通信中はProgressRingを出し、ボタンを無効にする」への対応。常にCancel=true
            // とし、Deferralで非同期の認証処理が終わるまでダイアログの自動クローズを止める
            // （ADR 0006のEnsureProductKeyAuthorizedAsyncと同じDeferralパターン）。
            args.Cancel = true;
            var deferral = args.GetDeferral();
            try
            {
                var normalizedKey = OnlineLicenseKey.Normalize(keyEntry.Value);
                if (!OnlineLicenseKey.HasPlausibleLength(normalizedKey))
                {
                    statusBar.Severity = InfoBarSeverity.Error;
                    statusBar.Message = "プロダクトキーが正しくありません。";
                    statusBar.IsOpen = true;
                    keyEntry.ResetAndFocus();
                    return;
                }

                dialog.IsPrimaryButtonEnabled = false;
                keyEntry.IsEnabled = false;
                statusBar.IsOpen = false;
                progressRing.Visibility = Visibility.Visible;
                progressRing.IsActive = true;

                var appVersion = ApplicationVersion.FromAssembly(typeof(App).Assembly).DisplayVersion;
                var result = await App.LicenseActivation.ActivateAsync(normalizedKey, machineIdHash, appVersion);

                if (result.Status == LicenseActivationStatus.Ok)
                {
                    accepted = true;
                    await App.LicenseStateStore.SaveAsync(new LicenseState(normalizedKey, machineIdHash, DateTimeOffset.UtcNow));

                    statusBar.Severity = InfoBarSeverity.Success;
                    statusBar.Message = "認証が完了しました。";
                    statusBar.IsOpen = true;
                    await Task.Delay(TimeSpan.FromMilliseconds(800));
                    dialog.Hide();
                    return;
                }

                statusBar.Severity = InfoBarSeverity.Error;
                statusBar.Message = result.Status switch
                {
                    LicenseActivationStatus.Used => "このプロダクトキーは使用済みです。",
                    LicenseActivationStatus.Invalid => "プロダクトキーが正しくありません。",
                    LicenseActivationStatus.Revoked => "このプロダクトキーは無効になっています。",
                    _ => "サーバーに接続できませんでした。インターネット接続を確認して、もう一度お試しください。",
                };
                statusBar.IsOpen = true;
                keyEntry.ResetAndFocus();
            }
            finally
            {
                dialog.IsPrimaryButtonEnabled = true;
                keyEntry.IsEnabled = true;
                progressRing.IsActive = false;
                progressRing.Visibility = Visibility.Collapsed;
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
        if (!accepted)
        {
            Application.Current.Exit();
            return false;
        }

        return true;
    }

    // 認証ダイアログの「設定を開く」から呼ばれる。認証をバイパスするのではなく、認証ダイアログが
    // ブロックしているメインウィンドウとは別の、独立したWindow（GoogleFormsGuide.csの別ウィンドウ
    // 表示と同じ手法）にSettingsPageだけを単独で開く。これにより、本体機能（プロジェクトを開く・
    // 編集する等）は引き続き未認証のままでは使えないが、アップデートの確認・適用だけは認証状態に
    // 関わらずいつでも行える。
    private static void OpenSettingsWithoutAuthorization()
    {
        var frame = new Frame();
        var window = new Window
        {
            Title = "ShikiWari - 設定（未認証）",
            Content = frame,
        };
        frame.Navigate(typeof(SettingsPage));
        window.AppWindow.SetIcon("Assets/AppIcon.ico");
        window.AppWindow.Resize(new SizeInt32(640, 640));
        window.Activate();
    }

    // ADR 0006のオフライン専用プロダクトキー検証（起動ゲートからは外した。ADR 0015参照）。
    // ユーザー確認が取れるまでコードは削除せず残している。
    private async Task<bool> EnsureProductKeyAuthorizedAsync()
    {
        var settings = await App.SettingsStore.LoadAsync();
        if (IsLicensed(settings))
        {
            ApplyLicenseLabel(settings);
            return true;
        }

        ProductKeyValidationResult? accepted = null;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "プロダクトキーの入力",
            PrimaryButtonText = "認証",
            CloseButtonText = "終了",
            DefaultButton = ContentDialogButton.Primary,
        };

        var keyEntry = new ProductKeyEntryControl();
        var errorText = new TextBlock
        {
            Text = "プロダクトキーが正しくないか、期限が切れています。",
            Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorCriticalBrush"],
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
        };
        dialog.Content = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                new TextBlock
                {
                    Text = "ShikiWariを利用するにはプロダクトキーを入力してください。プロダクトキーを所持していない、または不明な場合は契約事業者にお問い合わせください。",
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 420,
                },
                keyEntry,
                errorText,
            },
        };
        var successPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 16, 0, 16),
            Children =
            {
                new TextBlock { Text = "Success", FontSize = 24, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center },
                new FontIcon { Glyph = "", FontSize = 28, Foreground = (Microsoft.UI.Xaml.Media.Brush)Application.Current.Resources["SystemFillColorSuccessBrush"], VerticalAlignment = VerticalAlignment.Center },
            },
        };

        dialog.Opened += (_, _) => keyEntry.FocusFirst();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var result = ProductKeyService.Validate(keyEntry.Value, DateTimeOffset.Now);
            if (!result.IsValid)
            {
                args.Cancel = true;
                errorText.Visibility = Visibility.Visible;
                keyEntry.ResetAndFocus();
                return;
            }

            accepted = result;

            // ユーザー要望「正しいプロダクトキーが入力された場合には、成功画面を出してほしい」への
            // 対応。args.Cancel=trueでダイアログの自動クローズを止め、入力フォームを「Success」＋
            // 緑色のチェックマークへ短時間差し替えてからHide()で閉じる。Deferralを使い、この
            // 非同期処理（表示の差し替え・待機）が終わるまでPrimaryButtonClickの処理完了を遅らせる。
            args.Cancel = true;
            var deferral = args.GetDeferral();
            try
            {
                dialog.Content = successPanel;
                dialog.PrimaryButtonText = string.Empty;
                dialog.CloseButtonText = string.Empty;
                await Task.Delay(TimeSpan.FromMilliseconds(1000));
                dialog.Hide();
            }
            finally
            {
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
        if (accepted is not { } validated)
        {
            Application.Current.Exit();
            return false;
        }

        settings = settings with
        {
            ProductKeyIsMaster = validated.IsMaster,
            ProductKeyYear = validated.IsMaster ? null : validated.Year,
        };
        await App.SettingsStore.SaveAsync(settings);
        ApplyLicenseLabel(settings);
        return true;
    }

    private static bool IsLicensed(AppSettings settings) =>
        settings.ProductKeyIsMaster || settings.ProductKeyYear == ProductKeyService.CurrentPeriodYear(DateTimeOffset.Now);

    private void ApplyLicenseLabel(AppSettings settings)
    {
        var title = settings.ProductKeyLicenseLabel is { } suffix ? $"ShikiWari {suffix}" : "ShikiWari";
        Title = title;
        AppTitleBar.Title = title;
    }

    // ユーザー要望（checkpoint125）「週に1度、アップデートがないかのチェックを行い、もしあるなら
    // アップデートをするかの警告を出すようにする」への対応。GitHub Releases APIへの問い合わせに
    // 成功した場合のみLastUpdateCheckUtcを更新する（失敗時は次回起動時に再試行させるため）。
    private static readonly TimeSpan UpdateCheckInterval = TimeSpan.FromDays(7);

    private async Task CheckForUpdateIfDueAsync()
    {
        var settings = await App.SettingsStore.LoadAsync();
        var now = DateTimeOffset.UtcNow;
        if (settings.LastUpdateCheckUtc is { } lastChecked && now - lastChecked < UpdateCheckInterval)
        {
            return;
        }

        var currentVersion = ApplicationVersion.FromAssembly(typeof(App).Assembly);
        var result = await App.UpdateCheck.CheckForUpdateAsync(currentVersion);
        if (!result.Succeeded)
        {
            return;
        }

        await App.SettingsStore.SaveAsync(settings with { LastUpdateCheckUtc = now });

        if (result.IsUpdateAvailable && result.LatestVersion is not null)
        {
            await ShowUpdateAvailableDialogAsync(currentVersion, result);
        }
    }

    // ユーザー指示（「ダウンロードページを開くボタンを作るのではなく、アップデートを行うボタンを
    // 作る感じで、それが押されたら自動的にアップデート」）への対応。インストーラーをアプリ内で
    // ダウンロード・起動するところまでをこのダイアログの中で行う（Deferralでダイアログを開いた
    // ままにし、進捗に応じて本文を差し替える。パターンはCheckLicenseAsyncの成功画面差し替えと同じ）。
    private async Task ShowUpdateAvailableDialogAsync(ApplicationVersion currentVersion, UpdateCheckResult result)
    {
        var bodyText = new TextBlock
        {
            Text = $"現在のバージョン: {currentVersion.DisplayVersion}\n最新バージョン: {result.LatestVersion!.DisplayVersion}\n\nアップデートを行いますか？",
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 420,
        };
        var canAutoInstall = result.InstallerDownloadUrl is not null;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "新しいバージョンがあります",
            Content = bodyText,
            PrimaryButtonText = canAutoInstall ? "アップデートを行う" : "リリースページを開く",
            CloseButtonText = "後で",
            DefaultButton = ContentDialogButton.Primary,
        };

        dialog.PrimaryButtonClick += async (_, args) =>
        {
            if (!canAutoInstall)
            {
                if (result.ReleaseUrl is not null)
                {
                    await Windows.System.Launcher.LaunchUriAsync(new Uri(result.ReleaseUrl));
                }
                return;
            }

            args.Cancel = true;
            var deferral = args.GetDeferral();
            try
            {
                dialog.PrimaryButtonText = string.Empty;
                dialog.CloseButtonText = string.Empty;
                var progress = new Progress<double>(ratio => bodyText.Text = $"ダウンロード中…（{ratio:P0}）");
                var installerPath = await App.UpdateInstaller.DownloadAsync(result.InstallerDownloadUrl!, progress);
                bodyText.Text = "インストーラーを起動しています…";
                var started = App.UpdateInstaller.Launch(installerPath);
                bodyText.Text = started
                    ? "インストーラーを起動しました。表示される画面の案内に従って更新を進めてください（このアプリは更新の途中で自動的に終了します）。"
                    : "インストーラーを起動できませんでした。";
                dialog.CloseButtonText = "閉じる";
            }
            catch (Exception exception) when (exception is IOException or HttpRequestException or TaskCanceledException or System.ComponentModel.Win32Exception)
            {
                bodyText.Text = $"アップデートに失敗しました: {exception.Message}";
                dialog.CloseButtonText = "閉じる";
            }
            finally
            {
                deferral.Complete();
            }
        };

        await dialog.ShowAsync();
    }

    private bool _syncingSetupNav;

    private void OnSetupPageNavStateChanged() => DispatcherQueue.TryEnqueue(RefreshSetupNavState);

    private void RefreshSetupNavState()
    {
        SetupNavItem.IsExpanded = SetupPageNavState.IsActive && !SetupPageNavState.IsBasicInfoMode;
        BasicInfoNavItem.IsExpanded = SetupPageNavState.IsActive && SetupPageNavState.IsBasicInfoMode;
        if (!SetupPageNavState.IsActive) return;
        var parent = SetupPageNavState.IsBasicInfoMode ? BasicInfoNavItem : SetupNavItem;
        var tagPrefix = SetupPageNavState.IsBasicInfoMode ? "basicInfoTab:" : "setupTab:";
        var tag = $"{tagPrefix}{SetupPageNavState.SelectedTabIndex}";
        foreach (var child in parent.MenuItems.OfType<NavigationViewItem>())
        {
            if (child.Tag as string != tag) continue;
            _syncingSetupNav = true;
            NavView.SelectedItem = child;
            _syncingSetupNav = false;
            break;
        }
    }

    private void OnProjectServiceChanged(object? sender, EventArgs e) => DispatcherQueue.TryEnqueue(UpdateGroupLessonNavVisibility);

    private void UpdateGroupLessonNavVisibility()
    {
        var visibility = App.ProjectService.Current?.ConsiderGroupLessons == true ? Visibility.Visible : Visibility.Collapsed;
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            if (item.Tag is "groupLessonClass" or "groupLessonEnrollment") item.Visibility = visibility;
        }
    }

    private void OnOptimizationRunStateChanged() => DispatcherQueue.TryEnqueue(RefreshOptimizationStatus);

    private void RefreshOptimizationStatus()
    {
        var running = OptimizationRunState.IsRunning;
        var isPaneCompact = NavView.DisplayMode != NavigationViewDisplayMode.Expanded;
        var showCompact = running && isPaneCompact;
        var showExpanded = running && !isPaneCompact;
        OptimizationStatusPanelCompact.Visibility = showCompact ? Visibility.Visible : Visibility.Collapsed;
        OptimizationStatusPanelExpanded.Visibility = showExpanded ? Visibility.Visible : Visibility.Collapsed;
        OptimizationStatusRing.IsActive = showCompact;
        if (!running) return;
        var (percent, _, remaining) = OptimizationRunState.Estimate();
        OptimizationStatusRing.Value = percent;
        OptimizationStatusRingText.Text = $"{percent:F0}%";
        OptimizationStatusBar.Value = percent;
        var remainingText = remaining is { } remainingValue ? FormatDuration(remainingValue) : "計算中…";
        OptimizationStatusText.Text = $"{percent:F0}%　残り目安 {remainingText}";
    }

    private static string FormatDuration(TimeSpan span) => span.TotalMinutes >= 1 ? $"{(int)span.TotalMinutes}分{span.Seconds}秒" : $"{span.TotalSeconds:F0}秒";

    private void OptimizationStatusPanel_Tapped(object sender, TappedRoutedEventArgs e)
    {
        NavFrame.Navigate(typeof(OptimizationPage));
        foreach (var item in NavView.MenuItems.OfType<NavigationViewItem>())
        {
            if ((string)item.Tag == "optimization") { NavView.SelectedItem = item; break; }
        }
    }

    private void TitleBar_PaneToggleRequested(TitleBar sender, object args)
    {
        NavView.IsPaneOpen = !NavView.IsPaneOpen;
    }

    private void TitleBar_BackRequested(TitleBar sender, object args)
    {
        NavFrame.GoBack();
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_syncingSetupNav) return;
        if (args.IsSettingsSelected)
        {
            NavFrame.Navigate(typeof(SettingsPage));
        }
        else if (args.SelectedItem is NavigationViewItem item)
        {
            // ユーザー要望（「0 基本情報設定」の新設）への対応。SetupPageは「0 基本情報設定」
            // （共通正本DB対象）と「1 プロジェクト設定」（プロジェクトDB対象）の2モードを1つの
            // インスタンスで共有するため、親項目（setup/basicInfo）・子項目（setupTab:N/
            // basicInfoTab:N）のどちらも同じ経路で処理する。既にSetupPageが開かれている場合は
            // Frame.Navigateを経由せずActivateMode()を直接呼ぶ（同じPage型へのFrame.Navigateは
            // 何も起きないため、RequestedTabIndex経由のPage_Loaded消費では届かない）。
            if (item.Tag is string setupTag && (setupTag is "setup" or "basicInfo" || setupTag.StartsWith("setupTab:", StringComparison.Ordinal) || setupTag.StartsWith("basicInfoTab:", StringComparison.Ordinal)))
            {
                var isBasicInfo = setupTag is "basicInfo" || setupTag.StartsWith("basicInfoTab:", StringComparison.Ordinal);
                int? tabIndex = setupTag.StartsWith("setupTab:", StringComparison.Ordinal) ? int.Parse(setupTag.AsSpan("setupTab:".Length))
                    : setupTag.StartsWith("basicInfoTab:", StringComparison.Ordinal) ? int.Parse(setupTag.AsSpan("basicInfoTab:".Length))
                    : null;
                if (NavFrame.Content is SetupPage setupPage)
                {
                    setupPage.ActivateMode(isBasicInfo, tabIndex);
                }
                else
                {
                    SetupPageNavState.RequestedBasicInfoMode = isBasicInfo;
                    SetupPageNavState.RequestedTabIndex = tabIndex;
                    NavFrame.Navigate(typeof(SetupPage));
                }
                return;
            }
            switch (item.Tag)
            {
                case "home":
                    NavFrame.Navigate(typeof(HomePage));
                    break;
                case "about":
                    NavFrame.Navigate(typeof(AboutPage));
                    break;
                case "optimization":
                    NavFrame.Navigate(typeof(OptimizationPage));
                    break;
                case "questionnaire":
                    NavFrame.Navigate(typeof(QuestionnairePage));
                    break;
                case "import":
                    NavFrame.Navigate(typeof(ImportPage));
                    break;
                case "groupLessonClass":
                    NavFrame.Navigate(typeof(GroupLessonClassPage));
                    break;
                case "groupLessonEnrollment":
                    NavFrame.Navigate(typeof(GroupLessonEnrollmentPage));
                    break;
                case "scheduleEditor":
                    NavFrame.Navigate(typeof(ScheduleEditorPage));
                    break;
                case "output":
                    NavFrame.Navigate(typeof(OutputPage));
                    break;
                default:
                    throw new InvalidOperationException($"Unknown navigation item tag: {item.Tag}");
            }
        }
    }

    // ユーザー要望「保存などの成功通知について、iPhoneの通知のように上部からスライドインして
    // くる形にしたい。2個目の通知が来た場合には、元々存在していた通知はスライドアウトさせ、
    // その後2個目の通知がスライドインしてくるように」への対応。TranslateTransform.Yをアニメー
    // ションさせてスライドイン・アウトを行う。InfoBar自体の開閉アニメーションには頼らず
    // （Visibility=Visibleのままにして）、自前で「表示中に次の通知が来たら先にスライドアウトを
    // 完了させてから次をスライドインする」という逐次処理を制御する。
    private const double ToastOffScreenY = -160;
    private bool _toastVisible;
    private string? _pendingToastMessage;
    private DispatcherTimer? _toastDismissTimer;

    private void OnToastRequested(string message) => DispatcherQueue.TryEnqueue(() => ShowToast(message));

    private void ShowToast(string message)
    {
        _toastDismissTimer?.Stop();

        if (_toastVisible)
        {
            _pendingToastMessage = message;
            AnimateToast(toOffScreen: true, onCompleted: () =>
            {
                ToastText.Text = _pendingToastMessage;
                _pendingToastMessage = null;
                AnimateToast(toOffScreen: false, onCompleted: StartToastAutoDismissTimer);
            });
            return;
        }

        ToastText.Text = message;
        ToastBorder.Visibility = Visibility.Visible;
        AnimateToast(toOffScreen: false, onCompleted: StartToastAutoDismissTimer);
    }

    private void StartToastAutoDismissTimer()
    {
        _toastDismissTimer?.Stop();
        _toastDismissTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _toastDismissTimer.Tick += (_, _) =>
        {
            _toastDismissTimer!.Stop();
            HideToast();
        };
        _toastDismissTimer.Start();
    }

    private void HideToast() => AnimateToast(toOffScreen: true, onCompleted: () => ToastBorder.Visibility = Visibility.Collapsed);

    private void AnimateToast(bool toOffScreen, Action? onCompleted)
    {
        _toastVisible = !toOffScreen;
        var animation = new Microsoft.UI.Xaml.Media.Animation.DoubleAnimation
        {
            To = toOffScreen ? ToastOffScreenY : 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(220)),
            EasingFunction = new Microsoft.UI.Xaml.Media.Animation.CubicEase
            {
                EasingMode = toOffScreen ? Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseIn : Microsoft.UI.Xaml.Media.Animation.EasingMode.EaseOut,
            },
        };
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTarget(animation, ToastTransform);
        Microsoft.UI.Xaml.Media.Animation.Storyboard.SetTargetProperty(animation, "Y");
        var storyboard = new Microsoft.UI.Xaml.Media.Animation.Storyboard();
        storyboard.Children.Add(animation);
        if (onCompleted is not null)
        {
            storyboard.Completed += (_, _) => onCompleted();
        }
        storyboard.Begin();
    }

    private void ToastClose_Click(object sender, RoutedEventArgs e)
    {
        _toastDismissTimer?.Stop();
        HideToast();
    }
}
