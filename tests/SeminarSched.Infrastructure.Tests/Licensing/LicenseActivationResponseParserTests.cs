using SeminarSched.Application.Licensing;
using SeminarSched.Infrastructure.Licensing;

namespace SeminarSched.Infrastructure.Tests.Licensing;

public sealed class LicenseActivationResponseParserTests
{
    [Fact]
    public void Parse_StatusOk_ReturnsOk()
    {
        var result = LicenseActivationResponseParser.Parse("""{"status": "ok", "message": "認証が完了しました。"}""");

        Assert.Equal(LicenseActivationStatus.Ok, result.Status);
        Assert.Equal("認証が完了しました。", result.ServerMessage);
    }

    [Fact]
    public void Parse_StatusUsed_ReturnsUsed()
    {
        var result = LicenseActivationResponseParser.Parse("""{"status": "used"}""");

        Assert.Equal(LicenseActivationStatus.Used, result.Status);
    }

    [Fact]
    public void Parse_StatusInvalid_ReturnsInvalid()
    {
        var result = LicenseActivationResponseParser.Parse("""{"status": "invalid"}""");

        Assert.Equal(LicenseActivationStatus.Invalid, result.Status);
    }

    [Fact]
    public void Parse_StatusRevoked_ReturnsRevoked()
    {
        var result = LicenseActivationResponseParser.Parse("""{"status": "revoked"}""");

        Assert.Equal(LicenseActivationStatus.Revoked, result.Status);
    }

    [Fact]
    public void Parse_StatusError_ReturnsError()
    {
        var result = LicenseActivationResponseParser.Parse("""{"status": "error", "message": "予期しないエラーが発生しました"}""");

        Assert.Equal(LicenseActivationStatus.Error, result.Status);
        Assert.Equal("予期しないエラーが発生しました", result.ServerMessage);
    }

    [Theory]
    [InlineData("""{"status": "OK"}""")]
    [InlineData("""{"status": "  ok  "}""")]
    public void Parse_StatusIsCaseAndWhitespaceInsensitive(string json)
    {
        var result = LicenseActivationResponseParser.Parse(json);

        Assert.Equal(LicenseActivationStatus.Ok, result.Status);
    }

    [Theory]
    [InlineData("""{"other_field": "value"}""")]
    [InlineData("""{"status": "unknown-status"}""")]
    [InlineData("not json at all")]
    [InlineData("")]
    public void Parse_MissingOrUnrecognizedStatus_ReturnsError(string json)
    {
        var result = LicenseActivationResponseParser.Parse(json);

        Assert.Equal(LicenseActivationStatus.Error, result.Status);
    }
}
