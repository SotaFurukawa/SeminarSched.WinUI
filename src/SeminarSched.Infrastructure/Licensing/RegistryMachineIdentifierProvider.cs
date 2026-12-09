using System.Runtime.Versioning;
using Microsoft.Win32;
using SeminarSched.Application.Licensing;
using SeminarSched.Domain.Licensing;

namespace SeminarSched.Infrastructure.Licensing;

/// <summary>
/// ユーザー要望「レジストリのMachineGuid（HKLM\SOFTWARE\Microsoft\Cryptography）にアプリ固有の
/// 文字列を加え、SHA-256でハッシュ化したものを送る（生のIDは送らない）」への対応（ADR 0015）。
/// HKLM\SOFTWARE\Microsoft\Cryptography\MachineGuidはWindowsがWOW64のレジストリリフレクション
/// 対象から明示的に除外しているキーの1つのため、本アプリがx86/x64/ARM64のどのビットネスで
/// ビルド・実行されても（WindowsAppUninstallerと同様、RegistryViewの明示指定は不要で）同じ値が
/// 読める。
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RegistryMachineIdentifierProvider : IMachineIdentifierProvider
{
    private const string KeyPath = @"SOFTWARE\Microsoft\Cryptography";
    private const string ValueName = "MachineGuid";

    // レジストリが読めない異常系（壊れたOSイメージ等、実運用では極めて稀）でも例外で起動を
    // 落とさず、「その機体では常に同じ（本来のMachineGuidとは異なる）ハッシュになる」という
    // 安全側の動作にとどめるためのフォールバック値。
    private const string FallbackMachineGuid = "UNKNOWN-MACHINE-GUID";

    public string GetMachineIdHash()
    {
        string? machineGuid;
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(KeyPath);
            machineGuid = key?.GetValue(ValueName) as string;
        }
        catch (System.Security.SecurityException)
        {
            machineGuid = null;
        }

        return MachineIdentifierHasher.ComputeHash(string.IsNullOrWhiteSpace(machineGuid) ? FallbackMachineGuid : machineGuid);
    }
}
