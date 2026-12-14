using System.Security.Cryptography;
using System.Text;
using OrderFlow.Api.Infrastructure.Payments;

namespace OrderFlow.UnitTests.Payments;

public class WebhookSignatureTests
{
    private const string Secret = "unit-test-secret-0123456789";
    private const string Body = """{"id":"evt_1","type":"payment.succeeded"}""";
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Tolerance = TimeSpan.FromMinutes(5);

    // Computed independently of the code under test.
    private static string Header(long t, string body = Body, string secret = Secret) =>
        $"t={t},v1={Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{body}")))}";

    private static long T => Now.ToUnixTimeSeconds();

    [Fact]
    public void A_correct_fresh_signature_is_accepted() =>
        Assert.True(WebhookSignature.IsValid(Secret, Header(T), Body, Now, Tolerance));

    [Fact]
    public void Uppercase_hex_and_extra_entries_are_accepted() =>
        Assert.True(WebhookSignature.IsValid(Secret, "v0=ignored, " + Header(T).ToUpperInvariant().Replace("T=", "t=", StringComparison.Ordinal).Replace("V1=", "v1=", StringComparison.Ordinal), Body, Now, Tolerance));

    [Theory]
    [InlineData(301)]
    [InlineData(-301)]
    public void Signatures_more_than_five_minutes_off_are_rejected(int secondsOff) =>
        Assert.False(WebhookSignature.IsValid(Secret, Header(T - secondsOff), Body, Now, Tolerance));

    [Fact]
    public void A_changed_body_or_another_secret_is_rejected()
    {
        Assert.False(WebhookSignature.IsValid(Secret, Header(T), Body.Replace("evt_1", "evt_2", StringComparison.Ordinal), Now, Tolerance));
        Assert.False(WebhookSignature.IsValid(Secret, Header(T, secret: "another-secret-0123456789"), Body, Now, Tolerance));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("t=1")]
    [InlineData("v1=abc")]
    [InlineData("t=notanumber,v1=00")]
    [InlineData("t=1767225600,v1=zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public void Malformed_headers_are_rejected(string? header) =>
        Assert.False(WebhookSignature.IsValid(Secret, header, Body, Now, Tolerance));
}
