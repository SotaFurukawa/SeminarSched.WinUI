namespace SeminarSched.Domain.Licensing;

/// <summary>
/// オンラインプロダクトキー認証（ADR 0015）のキー文字列を扱う、ネットワーク・ストレージに依存しない
/// 純粋なロジックだけを集めたクラス。実際の有効性判定（未使用／使用済み／無効の台帳照合）はGAS側の
/// Keysシートが行うため、ここでは入力文字列の正規化・表示整形だけを担う。
///
/// キー形式はXXXXX-XXXXX-XXXXX-XXXXX（5文字×4グループ、ハイフン込みで24文字）。GAS側のdoPostも
/// 「前後の空白を除き、大文字にそろえ、ハイフンの有無も吸収してから照合する」という同じ正規化を
/// 行う仕様のため、クライアント側でこの正規化を行わなくても最終的な判定結果は変わらない。ここで
/// 先に正規化しておくのは、(1) 明らかに短すぎる入力を送信前に弾く、(2) 画面表示用の整形を一箇所に
/// 集約する、という2点のためだけ。
/// </summary>
public static class OnlineLicenseKey
{
    public const int GroupCount = 4;
    public const int GroupLength = 5;
    public const int NormalizedLength = GroupCount * GroupLength; // 20

    /// <summary>前後の空白除去・大文字化・英数字以外（ハイフンや貼り付け時に混じる改行等）の除去。
    /// 送信（ILicenseActivationService.ActivateAsync）にはこの結果をそのまま使う。</summary>
    public static string Normalize(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return string.Empty;
        }

        return new string(rawInput.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
    }

    /// <summary>正規化後の長さが20文字かどうかだけを見る、送信前の最低限のチェック。文字種
    /// （0/O・1/I/L除外等）の厳密な判定はキー発行側（tools/LicenseServer）の責務であり、ここでは
    /// 行わない（判定自体はいずれにせよGAS側の台帳照合が最終的な正本のため）。</summary>
    public static bool HasPlausibleLength(string normalized) => normalized.Length == NormalizedLength;

    /// <summary>設定画面の「ライセンス：認証済み（キーの末尾5文字）」表示用。</summary>
    public static string TailForDisplay(string normalized) =>
        normalized.Length >= GroupLength ? normalized[^GroupLength..] : normalized;

    /// <summary>入力欄でのライブ表示整形（XXXXX-XXXXX-XXXXX-XXXXX）。入力途中の半端な長さの文字列
    /// にも対応し、5文字ごとにハイフンを挿むだけの見た目だけの処理（送信自体はNormalizeした
    /// ハイフン無しの値を使う）。</summary>
    public static string FormatWithHyphens(string normalized)
    {
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var groups = new List<string>(GroupCount);
        for (var i = 0; i < normalized.Length; i += GroupLength)
        {
            groups.Add(normalized.Substring(i, Math.Min(GroupLength, normalized.Length - i)));
        }

        return string.Join('-', groups);
    }
}
