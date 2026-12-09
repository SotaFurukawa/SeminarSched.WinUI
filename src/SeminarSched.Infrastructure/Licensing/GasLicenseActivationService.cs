using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using SeminarSched.Application.Licensing;

namespace SeminarSched.Infrastructure.Licensing;

/// <summary>
/// Google Apps Script（GAS）のウェブアプリへキーを照合させる（ADR 0015）。GASのウェブアプリURLは
/// doPostの戻り値を直接返さず、まず302リダイレクトでcontent.googleusercontent.com側へ転送し、
/// 転送先が実際のJSON本体を返す仕様（tools/LicenseServer/README.md参照）。HttpClientの既定動作
/// （POSTからの3xxリダイレクトはGETへ切り替えて追従する。AllowAutoRedirectは既定でtrue）に
/// そのまま乗る形で受け取っており、この挙動を変えるコードは書いていない。GAS側はHTTPステータスを
/// 自由に返せないため、成功判定は常に最終応答のJSON中のstatusフィールドで行う
/// （LicenseActivationResponseParser.Parse）。
///
/// GitHubUpdateCheckService（アップデート確認、同じくInfrastructureからの外部HTTP呼び出し）と
/// 同じ境界の切り方（HTTP通信そのものと、レスポンスJSONの解釈を分離する）に揃えている。
/// </summary>
public sealed class GasLicenseActivationService : ILicenseActivationService, IDisposable
{
    // ユーザーが手作業でGASをデプロイした後、実際のウェブアプリURLへ差し替える前提のプレース
    // ホルダー（tools/LicenseServer/README.mdの手順参照）。差し替え漏れのまま呼び出すと
    // script.google.com自体が404を返し、Error（通信失敗と同じ文言）として扱われるだけで、
    // 誤った認証が通ることはない。
    public const string ActivationUrlPlaceholder = "https://script.google.com/macros/s/AKfycbzc6ZjtBCQhnhFNEA1FvUUVQH6JZSxSooqX-iTtEEfr71-0Es2YemSltDgsBl8pOW4N/exec";

    private readonly HttpClient _httpClient;
    private readonly string _activationUrl;

    public GasLicenseActivationService(string? activationUrl = null)
    {
        _activationUrl = string.IsNullOrWhiteSpace(activationUrl) ? ActivationUrlPlaceholder : activationUrl;

        // ユーザー要望「キーの入力は多くても年50回程度。応答速度は気にしない（数秒かかってよい）」
        // 「タイムアウトは長め（30秒程度）にする」への対応。GASのコールドスタートや
        // LockServiceでの排他待ちで数秒〜十数秒かかることを想定している。
        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("SeminarSched.WinUI", "1"));
    }

    public async Task<LicenseActivationResult> ActivateAsync(
        string normalizedKey,
        string machineIdHash,
        string appVersion,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                key = normalizedKey,
                machineId = machineIdHash,
                appVersion,
            });
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await _httpClient.PostAsync(_activationUrl, content, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return LicenseActivationResult.Error($"サーバーがエラーを返しました（HTTP {(int)response.StatusCode}）。");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return LicenseActivationResponseParser.Parse(json);
        }
        catch (TaskCanceledException)
        {
            return LicenseActivationResult.Error("通信がタイムアウトしました。");
        }
        catch (HttpRequestException ex)
        {
            return LicenseActivationResult.Error($"ネットワークエラーが発生しました: {ex.Message}");
        }
    }

    public void Dispose() => _httpClient.Dispose();
}
