using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Navigation;
using SeminarSched.Application.Projects;
using SeminarSched.Application.Settings;
using SeminarSched.Infrastructure.Projects;
using SeminarSched.Application.MasterData;
using SeminarSched.Infrastructure.MasterData;
using SeminarSched.Application.CourseSettings;
using SeminarSched.Infrastructure.CourseSettings;
using SeminarSched.Application.Questionnaires;
using SeminarSched.Application.Importing;
using SeminarSched.Infrastructure.Importing;
using SeminarSched.Application.Scheduling;
using SeminarSched.Infrastructure.Scheduling;
using SeminarSched.Application.Output;
using SeminarSched.Infrastructure.Output;
using SeminarSched.Application.GroupLessons;
using SeminarSched.Infrastructure.GroupLessons;
using SeminarSched.Infrastructure.Settings;
using SeminarSched.Application.Logging;
using SeminarSched.Infrastructure.Logging;
using SeminarSched.Application.Updates;
using SeminarSched.Infrastructure.Updates;
using SeminarSched.Application.Licensing;
using SeminarSched.Infrastructure.Licensing;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace SeminarSched_WinUI;

/// <summary>
/// Provides application-specific behavior to supplement the default Application class.
/// </summary>
public partial class App : Application
{
    private Window? _window;

    public static Window? MainWindow { get; private set; }

    public static IAppSettingsStore SettingsStore { get; } = new JsonAppSettingsStore(
        Path.Combine(WorkspaceRootResolver.Current, "settings.json"));

    public static IAppLogger Logger { get; } = new FileAppLogger(
        Path.Combine(WorkspaceRootResolver.Current, "logs"));

    public static ProjectService ProjectService { get; } = new(new SqliteProjectRepository());

    public static RecentProjectService RecentProjects { get; } = new(SettingsStore);

    public static IMasterDataRepository MasterData { get; } = new SqliteMasterDataRepository();

    public static ISharedRosterImportService SharedRosterImport { get; } = new SharedRosterImportService();

    public static ISharedRosterStore SharedRosterStore { get; } = new SharedRosterStore(SharedRosterImport, MasterData);

    public static ICourseSettingsRepository CourseSettings { get; } = new SqliteCourseSettingsRepository();

    public static QuestionnaireKitService QuestionnaireKit { get; } = new(CourseSettings, MasterData);

    public static ICourseSurveyImportService CourseSurveyImport { get; } = new CourseSurveyImportService();

    public static IAvailabilityMatrixService AvailabilityMatrix { get; } = new SqliteAvailabilityMatrixService();

    public static IFixedLessonService FixedLessons { get; } = new SqliteFixedLessonService();

    public static IScheduleRunService ScheduleRun { get; } = new SqliteScheduleRunService();

    public static IScheduleEditorService ScheduleEditor { get; } = new SqliteScheduleEditorService();

    public static ISchedulingPolicyRepository SchedulingPolicy { get; } = new SqliteSchedulingPolicyRepository();

    public static IOutputSettingsRepository OutputSettings { get; } = new SqliteOutputSettingsRepository();

    public static IOutputPackageService OutputPackage { get; } = new SqliteOutputPackageService();

    public static IExcelLayoutTemplateService ExcelLayoutTemplate { get; } = new ExcelLayoutTemplateService();

    public static IOutputPreviewService OutputPreview { get; } = new OutputPreviewService();

    public static IGroupLessonService GroupLessons { get; } = new SqliteGroupLessonService();

    public static IUpdateCheckService UpdateCheck { get; } = new GitHubUpdateCheckService();

    public static IUpdateInstaller UpdateInstaller { get; } = new GitHubUpdateInstaller();

    public static IAppUninstaller AppUninstaller { get; } = new WindowsAppUninstaller();

    // オンラインプロダクトキー認証（ADR 0015）。ADR 0006のオフライン専用スキーム
    // （ProductKeyService/ProductKeyEntryControl）はコードを残したまま起動ゲートから外し、
    // 代わりにこちらがMainWindow.RootGrid_Loadedの起動チェックを担う。
    public static ILicenseActivationService LicenseActivation { get; } = new GasLicenseActivationService();

    public static IMachineIdentifierProvider MachineIdentifier { get; } = new RegistryMachineIdentifierProvider();

    // ユーザー要望「保存先は、アプリがパッケージ版（MSIX）か非パッケージ版かを確認して選ぶ」
    // については、既存のJsonAppSettingsStore/WorkspaceRootResolverと同じ前例（確認済み：本リポジトリ
    // には実際にはこの分岐は存在せず、常に%LOCALAPPDATA%のファイルへ保存している）に合わせ、ここでも
    // 常にファイルベースのFileLicenseStateStoreを使う（詳細はFileLicenseStateStoreのコメント・
    // docs/adr/0015-online-product-key-activation.mdの未決事項を参照）。ライセンスは作業データの
    // 保存先（WorkspaceRootResolver.Current、変更可能）ではなく、常に動かない既定フォルダー
    // （WorkspaceRootResolver.DefaultRoot）に置く。
    public static ILicenseStateStore LicenseStateStore { get; } = new FileLicenseStateStore(
        Path.Combine(WorkspaceRootResolver.DefaultRoot, "license.dat"));

    /// <summary>
    /// Initializes the singleton application object.  This is the first line of authored code
    /// executed, and as such is the logical equivalent of main() or WinMain().
    /// </summary>
    public App()
    {
        // アプリ内の文言はすべて日本語決め打ちだが、パッケージの既定言語をOSの表示言語に委ねている
        // ため、OSが英語環境（またはビルド機の既定言語がen-US）だとDatePicker/CalendarViewなど
        // WinUI組み込みコントロールの内蔵リソース（曜日名・月名等）が英語で表示されていた。
        // XAML読み込み前に明示的にja-JPへ固定する。
        Windows.Globalization.ApplicationLanguages.PrimaryLanguageOverride = "ja-JP";
        InitializeComponent();
    }

    /// <summary>
    /// Invoked when the application is launched.
    /// </summary>
    /// <param name="args">Details about the launch request and process.</param>
    protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
    {
        Logger.Info("App launched");
        UnhandledException += (_, e) => Logger.Error("Unhandled UI exception", e.Exception);
        _window = new MainWindow();
        MainWindow = _window;
        _window.Activate();
    }
}
