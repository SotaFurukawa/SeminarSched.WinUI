using SeminarSched.Domain.Licensing;

namespace SeminarSched.Application.Licensing;

/// <summary>
/// オンライン認証（ADR 0015）に成功した結果をローカルへ保存しておく内容。ユーザー要望
/// 「次回からはネットにつながなくても起動できるようにする」「起動時に、保存されたPC識別子が今の
/// PCと一致するか確認する」への対応で、キー本体とそのとき計算したPC識別子ハッシュの両方を持つ
/// （再検証はMachineIdHashの一致だけを見るオフライン判定で行い、GASへは問い合わせない）。
/// </summary>
public sealed record LicenseState(string NormalizedKey, string MachineIdHash, DateTimeOffset ActivatedAtUtc)
{
    /// <summary>設定画面の「ライセンス：認証済み（キーの末尾5文字）」表示用。</summary>
    public string KeyTailForDisplay => OnlineLicenseKey.TailForDisplay(NormalizedKey);
}

/// <summary>
/// LicenseStateの永続化。ユーザー要望「保存内容はDPAPI（ProtectedData）で暗号化する」「保存ファイルを
/// 別のPCにコピーしても通らないようにする」への対応で、実装（SeminarSched.Infrastructure.Licensing.
/// FileLicenseStateStore）はDPAPI（CurrentUserスコープ）で暗号化してからディスクへ書く。
/// </summary>
public interface ILicenseStateStore
{
    Task<LicenseState?> LoadAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(LicenseState state, CancellationToken cancellationToken = default);

    Task ClearAsync(CancellationToken cancellationToken = default);
}
