namespace SeminarSched.Application.Licensing;

/// <summary>
/// 現在のPCの識別子ハッシュを求める。実装（SeminarSched.Infrastructure.Licensing.
/// RegistryMachineIdentifierProvider）がレジストリのMachineGuidを読み、
/// SeminarSched.Domain.Licensing.MachineIdentifierHasherでハッシュ化する。
/// </summary>
public interface IMachineIdentifierProvider
{
    string GetMachineIdHash();
}
