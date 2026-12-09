namespace SeminarSched.Application.Licensing;

/// <summary>GAS doPostが返すstatusフィールドに対応する判定結果（ADR 0015）。</summary>
public enum LicenseActivationStatus
{
    /// <summary>台帳で有効と判定され（新規使用、または同一PCへの再インストール）、認証完了。</summary>
    Ok,

    /// <summary>既に別のPCで使用済みのキー。</summary>
    Used,

    /// <summary>台帳に存在しないキー。</summary>
    Invalid,

    /// <summary>台帳で無効化（状態「無効」）されたキー。</summary>
    Revoked,

    /// <summary>サーバーとの通信失敗、応答の解釈失敗、またはGAS側の予期しない例外。</summary>
    Error,
}

/// <summary>
/// ActivateAsyncの結果。ServerMessageはログ記録のためだけに保持し、画面表示文言はstatusごとに
/// アプリ側（ユーザー要望で指定された固定の日本語文言）を使う。GAS側のmessageをそのまま画面へ
/// 出すと、サーバー側の実装詳細が利用者にそのまま見えてしまうため。
/// </summary>
public sealed record LicenseActivationResult(LicenseActivationStatus Status, string? ServerMessage)
{
    public static LicenseActivationResult Error(string? serverMessage = null) =>
        new(LicenseActivationStatus.Error, serverMessage);
}

/// <summary>
/// プロダクトキーをGoogle Apps Script（GAS）のウェブアプリへ送って照合させる（ADR 0015）。
/// 実装はSeminarSched.Infrastructure.Licensing.GasLicenseActivationService。
/// </summary>
public interface ILicenseActivationService
{
    Task<LicenseActivationResult> ActivateAsync(
        string normalizedKey,
        string machineIdHash,
        string appVersion,
        CancellationToken cancellationToken = default);
}
