using System.Text;
using HostControl.Agent;
using HostControl.Protocol;

namespace HostControl.Tests;

public sealed class SigningTests
{
    private static readonly byte[] Body = Encoding.UTF8.GetBytes("{\"confirm\":\"stage1\"}");

    [Fact]
    public void Request_signature_round_trips()
    {
        using var key = Signing.CreateKey();
        var canonical = Signing.CanonicalRequest("POST", "/v1/units/dockerweb/stage1/stop", 1700000000, "n1", "server-a", Body);
        var sig = Signing.Sign(key, canonical);
        using var pub = Signing.ImportPem(Signing.ExportPublicPem(key));
        Assert.True(Signing.Verify(pub, canonical, sig));
    }

    [Theory]
    [InlineData("GET", "/v1/units/dockerweb/stage1/stop", "server-a")] // method changed
    [InlineData("POST", "/v1/units/dockerweb/stage2/stop", "server-a")] // path changed
    [InlineData("POST", "/v1/units/dockerweb/stage1/stop", "server-b")] // replay against another server
    public void Changed_request_does_not_verify(string method, string path, string audience)
    {
        using var key = Signing.CreateKey();
        var sig = Signing.Sign(key, Signing.CanonicalRequest("POST", "/v1/units/dockerweb/stage1/stop", 1700000000, "n1", "server-a", Body));
        Assert.False(Signing.Verify(key, Signing.CanonicalRequest(method, path, 1700000000, "n1", audience, Body), sig));
    }

    [Fact]
    public void Changed_body_does_not_verify()
    {
        using var key = Signing.CreateKey();
        var sig = Signing.Sign(key, Signing.CanonicalRequest("POST", "/p", 1, "n", "a", Body));
        Assert.False(Signing.Verify(key, Signing.CanonicalRequest("POST", "/p", 1, "n", "a", "{}"u8), sig));
    }

    [Fact]
    public void Other_key_does_not_verify()
    {
        using var key = Signing.CreateKey();
        using var other = Signing.CreateKey();
        var canonical = Signing.CanonicalResponse(200, "n1", 1, "a", Body);
        Assert.False(Signing.Verify(other, canonical, Signing.Sign(key, canonical)));
    }

    [Fact]
    public void Garbage_signature_is_rejected_without_exception()
    {
        using var key = Signing.CreateKey();
        Assert.False(Signing.Verify(key, "x", "not base64!"));
        Assert.False(Signing.Verify(key, "x", Convert.ToBase64String(new byte[200])));
    }

    [Fact]
    public void Key_id_is_stable_for_the_same_public_key()
    {
        using var key = Signing.CreateKey();
        Assert.Equal(Signing.KeyId(key), Signing.KeyId(Signing.ExportPublicPem(key)));
        Assert.Equal(16, Signing.KeyId(key).Length);
    }

    [Fact]
    public void Nonce_cache_rejects_a_second_use()
    {
        var cache = new NonceCache();
        Assert.True(cache.TryAdd("abc"));
        Assert.False(cache.TryAdd("abc"));
        Assert.True(cache.TryAdd("abd"));
    }
}
