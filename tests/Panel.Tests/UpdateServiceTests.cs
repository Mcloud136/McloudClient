using System.Text;
using McloudClient.Core;
using Xunit;

namespace Panel.Tests;

public class UpdateServiceTests
{
    // 生产公钥（与 gui/Core/update-public-key.hex 一致，公钥可公开）。
    private static readonly byte[] PubKey =
        Convert.FromHexString("de8f9f3f26aec4a3e06b549d0be8b137bf28f351a61e7ff10c1a1333f2ddf733");

    private static UpdateService NewService() => new(publicKey: PubKey);

    [Fact]
    public void VerifyManifest_RealSignedManifest_Accepted()
    {
        // docs/update-manifest.json 的真实签名（v0.1.1）。
        var m = new UpdateManifest(
            "0.1.1",
            "https://github.com/Mcloud136/McloudClient/releases/download/v0.1.1/McloudClient-Setup-0.1.1.exe",
            "aa85fca38caec33df4ef03cf10bab9f63cfb6ce3a07084bf6d18c5eef61da757",
            "fbebc4f7a682dd07ce7dee436c6e0f36bb49bcbb23494540c273f22f158fbeeb4b19c1ac3d104bec83e12060aa66bfb756d024980048bcafd20c84df9d786008");
        Assert.True(NewService().VerifyManifest(m));
    }

    [Fact]
    public void VerifyManifest_TamperedVersion_Rejected()
    {
        var m = new UpdateManifest(
            "9.9.9", // 篡改版本
            "https://github.com/Mcloud136/McloudClient/releases/download/v0.1.1/McloudClient-Setup-0.1.1.exe",
            "aa85fca38caec33df4ef03cf10bab9f63cfb6ce3a07084bf6d18c5eef61da757",
            "fbebc4f7a682dd07ce7dee436c6e0f36bb49bcbb23494540c273f22f158fbeeb4b19c1ac3d104bec83e12060aa66bfb756d024980048bcafd20c84df9d786008");
        Assert.False(NewService().VerifyManifest(m));
    }

    [Fact]
    public void VerifyManifest_BadSignatureLength_Rejected()
    {
        var m = new UpdateManifest("0.1.1", "https://x/y.exe", new string('a', 64), "deadbeef");
        Assert.False(NewService().VerifyManifest(m));
    }

    [Fact]
    public void VerifyManifest_RoundTrip_FreshSignature()
    {
        // 用测试密钥对生成→签名→验签，确认签名消息格式 version\nurl\nsha256。
        var (pub, priv, _) = Ed25519.Ed25519.GenerateKeypair();
        var svc = new UpdateService(publicKey: pub);
        var version = "0.3.0";
        var url = "https://example.com/setup.exe";
        var sha = new string('b', 64);
        var msg = Encoding.UTF8.GetBytes($"{version}\n{url}\n{sha}");
        var sig = Ed25519.Ed25519.Sign(msg, priv);
        var m = new UpdateManifest(version, url, sha, Convert.ToHexString(sig).ToLowerInvariant());
        Assert.True(svc.VerifyManifest(m));
    }

    [Theory]
    [InlineData("0.2.2", "0.2.1", true)]
    [InlineData("0.3.0", "0.2.1", true)]
    [InlineData("1.0.0", "0.9.9", true)]
    [InlineData("0.2.1", "0.2.1", false)]
    [InlineData("0.2.0", "0.2.1", false)]
    [InlineData("garbage", "0.2.1", false)]
    public void IsNewer_ComparesSemver(string remote, string current, bool expected)
        => Assert.Equal(expected, UpdateService.IsNewer(remote, current));

    [Fact]
    public void ParseManifest_ValidJson_ReturnsRecord()
    {
        var json = """{"version":"0.2.1","url":"https://x/y.exe","sha256":"abc","signature":"def"}""";
        var m = UpdateService.ParseManifest(json);
        Assert.NotNull(m);
        Assert.Equal("0.2.1", m!.Version);
        Assert.Equal("https://x/y.exe", m.Url);
    }

    [Fact]
    public void ParseManifest_MissingField_ReturnsNull()
    {
        var json = """{"version":"0.2.1","url":"https://x/y.exe"}""";
        Assert.Null(UpdateService.ParseManifest(json));
    }
}