using Island.Core.Phone;

namespace Island.Core.Tests;

public sealed class PhoneTokenSyncTests
{
    // Vector computed independently: sha256("dynamic-island-token-v1:" + projectId), first 32 lowercase hex chars.
    private const string Project = "projeto-de-teste";

    // Shape of a real FCM registration token (base64url-ish, long).
    private const string Token =
        "fZ3xQ9k1LmTwo7Vb8Ns4Rd6Yh0Jc2Kp5Wq8Zt1Uv3Xy6Ab9Cd2Ef5Gh8Ij1Kl4Mn7Op0Qr3St6Uv9Wx2Yz5Ab8Cd1Ef4Gh7Ij0Kl3";

    [Fact]
    public void The_topic_is_derived_from_the_firebase_project_exactly_like_the_android_app()
    {
        Assert.Equal("di-token-6435673fce5bae150711dfc32333c332", PhoneTokenSync.TopicFor(Project));
    }

    [Fact]
    public void The_topic_is_stable_and_independent_from_the_token()
    {
        Assert.Equal(PhoneTokenSync.TopicFor(Project), PhoneTokenSync.TopicFor("  " + Project + "  "));
        Assert.NotEqual(PhoneTokenSync.TopicFor(Project), PhoneTokenSync.TopicFor(Project + "2"));
        Assert.StartsWith("di-token-", PhoneTokenSync.TopicFor(Project), StringComparison.Ordinal);
        Assert.Equal(41, PhoneTokenSync.TopicFor(Project).Length);
    }

    [Fact]
    public void A_token_payload_is_parsed()
    {
        string payload = $$"""{"v":1,"token":"{{Token}}"}""";

        Assert.True(PhoneTokenSync.TryParse(payload, out string? token));
        Assert.Equal(Token, token);
    }

    [Fact]
    public void A_message_line_from_the_ntfy_stream_is_parsed()
    {
        string payload = $$"""{"v":1,"token":"{{Token}}"}""";
        string line = $$"""{"id":"abc","event":"message","message":{{System.Text.Json.JsonSerializer.Serialize(payload)}}}""";

        Assert.True(PhoneTokenSync.TryParseNtfyLine(line, out string? token));
        Assert.Equal(Token, token);
    }

    [Theory]
    [InlineData("""{"id":"abc","event":"keepalive"}""")]
    [InlineData("""{"id":"abc","event":"open"}""")]
    [InlineData("""{"event":"message","message":"{\"v\":1}"}""")]
    [InlineData("""{"event":"message","message":"{\"token\":\"curto\"}"}""")]
    [InlineData("""{"event":"message","message":"{\"token\":\"tem espaço e acento ç\"}"}""")]
    [InlineData("""{"event":"message","message":"não é json"}""")]
    [InlineData("")]
    public void Anything_that_is_not_a_token_message_is_ignored(string line)
    {
        Assert.False(PhoneTokenSync.TryParseNtfyLine(line, out _));
    }

    [Fact]
    public void A_payload_with_the_token_but_invalid_shape_is_refused()
    {
        Assert.False(PhoneTokenSync.TryParse("""{"token":123}""", out _));
        Assert.False(PhoneTokenSync.TryParse("[]", out _));
        Assert.False(PhoneTokenSync.TryParse(new string('x', 5000), out _));
    }
}
