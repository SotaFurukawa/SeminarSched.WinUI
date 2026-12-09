using SeminarSched.Application.Licensing;
using SeminarSched.Infrastructure.Licensing;

namespace SeminarSched.Infrastructure.Tests.Licensing;

// DPAPI（ProtectedData）には触れず、JSON往復だけを検証する（ADR 0015「DPAPI-backed storage
// abstraction mocked behind an interface so it's testable without touching the real registry/DPAPI
// in CI」への対応。実際のDPAPI暗号化・復号はFileLicenseStateStore側で行い、ここでは対象としない）。
public sealed class LicenseStatePayloadSerializerTests
{
    [Fact]
    public void Serialize_ThenDeserialize_RoundTripsAllFields()
    {
        var state = new LicenseState("ABCDEFGHJKMNPQRSTUVW", "DEADBEEF", new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.Zero));

        var json = LicenseStatePayloadSerializer.Serialize(state);
        var roundTripped = LicenseStatePayloadSerializer.Deserialize(json);

        Assert.Equal(state, roundTripped);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("")]
    [InlineData("{\"normalizedKey\": ")]
    public void Deserialize_MalformedJson_ReturnsNull(string json)
    {
        Assert.Null(LicenseStatePayloadSerializer.Deserialize(json));
    }
}
