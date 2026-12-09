using SeminarSched.Domain.Licensing;

namespace SeminarSched.Domain.Tests.Licensing;

public sealed class MachineIdentifierHasherTests
{
    [Fact]
    public void ComputeHash_IsDeterministicForSameInput()
    {
        var first = MachineIdentifierHasher.ComputeHash("11111111-1111-1111-1111-111111111111");
        var second = MachineIdentifierHasher.ComputeHash("11111111-1111-1111-1111-111111111111");

        Assert.Equal(first, second);
    }

    [Fact]
    public void ComputeHash_DifferentMachineGuids_ProduceDifferentHashes()
    {
        var first = MachineIdentifierHasher.ComputeHash("11111111-1111-1111-1111-111111111111");
        var second = MachineIdentifierHasher.ComputeHash("22222222-2222-2222-2222-222222222222");

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void ComputeHash_ReturnsUppercaseHexSha256Length()
    {
        var hash = MachineIdentifierHasher.ComputeHash("11111111-1111-1111-1111-111111111111");

        Assert.Equal(64, hash.Length); // SHA-256 = 32バイト = 16進64桁
        Assert.Equal(hash, hash.ToUpperInvariant());
        Assert.All(hash, c => Assert.True(Uri.IsHexDigit(c)));
    }

    [Fact]
    public void ComputeHash_TrimsWhitespaceBeforeHashing()
    {
        var withoutWhitespace = MachineIdentifierHasher.ComputeHash("11111111-1111-1111-1111-111111111111");
        var withWhitespace = MachineIdentifierHasher.ComputeHash("  11111111-1111-1111-1111-111111111111  ");

        Assert.Equal(withoutWhitespace, withWhitespace);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ComputeHash_NullOrWhitespaceInput_Throws(string input)
    {
        Assert.Throws<ArgumentException>(() => MachineIdentifierHasher.ComputeHash(input));
    }
}
