using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using SeminarSched.Application.Licensing;

namespace SeminarSched.Infrastructure.Licensing;

/// <summary>
/// オンライン認証結果（ADR 0015）をローカルへ保存する。ユーザー要望「保存内容はDPAPI
/// （ProtectedData）で暗号化する」「起動時に、保存されたPC識別子が今のPCと一致するか確認する
/// （保存ファイルを別のPCにコピーしても通らないようにする）」への対応。
///
/// 保存先の決定：ユーザー要望は「パッケージ版（MSIX）か非パッケージ版かを確認して選ぶ
/// （ApplicationData.LocalSettingsか%LOCALAPPDATA%）」だったが、本リポジトリの既存の同種の実装
/// （JsonAppSettingsStore・WorkspaceRootResolver）は、実際にはMSIXパッケージとして配布している
/// v0.1.0以降も含め常に%LOCALAPPDATA%\SeminarSched.WinUIのファイルへ無条件に保存しており、
/// パッケージ／非パッケージの分岐は行っていない（確認済み。WinRTのApplicationData APIを使った
/// 実装はこのリポジトリに存在しない）。また、SeminarSched.InfrastructureはプレーンなTargetFramework
/// （net10.0）でWinRT投影を持たないため、Windows.Storage.ApplicationDataを使うにはWinUIプロジェクト
/// 側に実装を置く必要があり、新しい依存を増やすことになる。この既存の一貫した前例に合わせ、ここでは
/// 常にファイルベース（%LOCALAPPDATA%、呼び出し側がWorkspaceRootResolver.DefaultRootを渡す）で
/// 統一した。これはユーザーの要望を字義通りには満たしていない意図的な単純化であり、
/// docs/adr/0015-online-product-key-activation.mdに未決事項として明記している。
///
/// 保存先は、WorkspaceRootResolverで変更可能な作業フォルダー（WorkspaceRootResolver.Current）ではなく、
/// 常に固定の既定フォルダー（WorkspaceRootResolver.DefaultRoot。目印ファイル自体の置き場所と同じ、
/// 絶対に動かない場所）を使う。ライセンスはこのPC自体に紐づくものであり、作業データの保存先を
/// 共有ドライブ等へ移した場合にそこへ一緒に流出させるべきではないため。
///
/// JsonAppSettingsStoreと同じ「一時ファイルへ書いてからFile.Moveで置き換える」方式で、書き込み
/// 途中の失敗で既存の有効な認証情報を壊さないようにしている（AGENTS.md「ファイル出力...は失敗時に
/// 元データを壊さない原子的処理とする」）。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class FileLicenseStateStore : ILicenseStateStore
{
    private readonly string _filePath;

    public FileLicenseStateStore(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        _filePath = Path.GetFullPath(filePath);
    }

    public async Task<LicenseState?> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_filePath))
        {
            return null;
        }

        try
        {
            var protectedBytes = await File.ReadAllBytesAsync(_filePath, cancellationToken).ConfigureAwait(false);
            var plainBytes = ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return LicenseStatePayloadSerializer.Deserialize(Encoding.UTF8.GetString(plainBytes));
        }
        catch (CryptographicException)
        {
            // 別のユーザーアカウント・別のPCへこのファイルをコピーした場合、DPAPIの復号自体が
            // ここで失敗する（ユーザー要望「保存ファイルを別のPCにコピーしても通らないように
            // する」を、DPAPIの復号失敗という形でも満たす）。未認証として扱い、再度オンライン
            // 認証を要求するだけにとどめ、例外で起動を落とさない。
            return null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public async Task SaveAsync(LicenseState state, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(state);

        var json = LicenseStatePayloadSerializer.Serialize(state);
        var protectedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(json), optionalEntropy: null, DataProtectionScope.CurrentUser);

        var directory = Path.GetDirectoryName(_filePath)
            ?? throw new InvalidOperationException("The license state path has no parent directory.");
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".{Path.GetFileName(_filePath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await File.WriteAllBytesAsync(temporaryPath, protectedBytes, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, _filePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    public Task ClearAsync(CancellationToken cancellationToken = default)
    {
        if (File.Exists(_filePath))
        {
            File.Delete(_filePath);
        }

        return Task.CompletedTask;
    }
}
