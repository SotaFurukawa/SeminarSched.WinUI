using SeminarSched.Domain.Licensing;

namespace SeminarSched.Domain.Tests.Licensing;

public sealed class OnlineLicenseKeyTests
{
    [Theory]
    [InlineData("abcde-fghjk-mnpqr-stuvw", "ABCDEFGHJKMNPQRSTUVW")]
    [InlineData("  ABCDE-FGHJK-MNPQR-STUVW  ", "ABCDEFGHJKMNPQRSTUVW")]
    [InlineData("abcdefghjkmnpqrstuvw", "ABCDEFGHJKMNPQRSTUVW")]
    public void Normalize_UppercasesAndRemovesHyphensAndWhitespace(string input, string expected)
    {
        Assert.Equal(expected, OnlineLicenseKey.Normalize(input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Normalize_NullOrWhitespace_ReturnsEmpty(string? input)
    {
        Assert.Equal(string.Empty, OnlineLicenseKey.Normalize(input));
    }

    [Fact]
    public void HasPlausibleLength_TwentyCharacters_IsTrue()
    {
        var normalized = OnlineLicenseKey.Normalize("ABCDE-FGHJK-MNPQR-STUVW");

        Assert.True(OnlineLicenseKey.HasPlausibleLength(normalized));
    }

    [Theory]
    [InlineData("ABCDEFGHJKMNPQRSTUV")] // 19文字
    [InlineData("ABCDEFGHJKMNPQRSTUVWX")] // 21文字
    [InlineData("")]
    public void HasPlausibleLength_WrongLength_IsFalse(string normalized)
    {
        Assert.False(OnlineLicenseKey.HasPlausibleLength(normalized));
    }

    [Fact]
    public void TailForDisplay_ReturnsLastFiveCharacters()
    {
        var normalized = OnlineLicenseKey.Normalize("ABCDE-FGHJK-MNPQR-STUVW");

        Assert.Equal("STUVW", OnlineLicenseKey.TailForDisplay(normalized));
    }

    [Fact]
    public void TailForDisplay_ShorterThanOneGroup_ReturnsWholeString()
    {
        Assert.Equal("AB", OnlineLicenseKey.TailForDisplay("AB"));
    }

    [Theory]
    [InlineData("ABCDEFGHJKMNPQRSTUVW", "ABCDE-FGHJK-MNPQR-STUVW")]
    [InlineData("ABCDE", "ABCDE")]
    [InlineData("ABC", "ABC")]
    [InlineData("", "")]
    public void FormatWithHyphens_GroupsEveryFiveCharacters(string normalized, string expected)
    {
        Assert.Equal(expected, OnlineLicenseKey.FormatWithHyphens(normalized));
    }
}
