using System.Security.Cryptography;
using System.Text;

namespace SeminarSched.Domain.Licensing;

/// <summary>
/// オンラインプロダクトキー認証（ADR 0015）のPC識別子計算。ユーザー要望「レジストリのMachineGuid
/// （HKLM\SOFTWARE\Microsoft\Cryptography）にアプリ固有の文字列を加え、SHA-256でハッシュ化した
/// ものを送る（生のIDは送らない）」のうち、ハッシュ化そのものだけをレジストリ読み取りから分離した
/// 純粋関数として切り出している。レジストリ読み取り自体は
/// SeminarSched.Infrastructure.Licensing.RegistryMachineIdentifierProviderが担い、ユニットテストは
/// 実際のレジストリに触れずこの関数だけを固定入力で検証する。
/// </summary>
public static class MachineIdentifierHasher
{
    // ユーザーとの共有秘密ではなく、「同じMachineGuidでも他のアプリ・他の用途と同じハッシュ値に
    // ならないようにする」ためだけの固定文字列（ADR 0006のSecretと同様、推測耐性自体は目的としない
    // 前提での軽い塩）。
    private const string AppSpecificSalt = "SeminarSched.WinUI-MachineId-v1";

    public static string ComputeHash(string machineGuid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(machineGuid);

        var bytes = Encoding.UTF8.GetBytes(machineGuid.Trim() + AppSpecificSalt);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexString(hash); // 大文字16進64桁
    }
}
