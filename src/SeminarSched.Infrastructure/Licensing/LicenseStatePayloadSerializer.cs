using System.Text.Json;
using SeminarSched.Application.Licensing;

namespace SeminarSched.Infrastructure.Licensing;

/// <summary>
/// LicenseStateのJSONシリアライズ・デシリアライズだけを行う純粋な部分。DPAPI
/// （System.Security.Cryptography.ProtectedData）による暗号化・復号はこのクラスの外
/// （FileLicenseStateStoreのProtect/Unprotect呼び出し）で行い、ここは実際のDPAPIに触れず
/// JSON往復だけをユニットテストできるようにするために分離している。
/// </summary>
public static class LicenseStatePayloadSerializer
{
    public static string Serialize(LicenseState state) => JsonSerializer.Serialize(state);

    public static LicenseState? Deserialize(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<LicenseState>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
