using System.Text.Json;
using SeminarSched.Application.Licensing;

namespace SeminarSched.Infrastructure.Licensing;

/// <summary>
/// GAS doPostが返すJSON（{ "status": "ok"|"used"|"invalid"|"revoked"|"error", "message": "..." }）の
/// 解釈だけを行う純粋関数。GitHubReleaseParser.Parse（アップデート確認機能）と同じく、実際の
/// HTTP通信（GasLicenseActivationService）とは分離し、固定のJSON文字列だけでユニットテストできる
/// ようにしている（詳細はdocs/adr/0015-online-product-key-activation.md）。
/// </summary>
public static class LicenseActivationResponseParser
{
    public static LicenseActivationResult Parse(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var status = root.TryGetProperty("status", out var statusElement) ? statusElement.GetString() : null;
            var message = root.TryGetProperty("message", out var messageElement) ? messageElement.GetString() : null;

            return status?.Trim().ToLowerInvariant() switch
            {
                "ok" => new LicenseActivationResult(LicenseActivationStatus.Ok, message),
                "used" => new LicenseActivationResult(LicenseActivationStatus.Used, message),
                "invalid" => new LicenseActivationResult(LicenseActivationStatus.Invalid, message),
                "revoked" => new LicenseActivationResult(LicenseActivationStatus.Revoked, message),
                // "error"（GAS側の予期しない例外）、statusフィールド自体が無い・不明な値、のいずれも
                // ここに落ちる。どちらもアプリ側では同じ「サーバーに接続できませんでした」文言に
                // まとめて表示するため、区別する必要が無い（ILicenseActivationService参照）。
                _ => LicenseActivationResult.Error(message),
            };
        }
        catch (JsonException)
        {
            return LicenseActivationResult.Error("サーバーの応答を解釈できませんでした。");
        }
    }
}
