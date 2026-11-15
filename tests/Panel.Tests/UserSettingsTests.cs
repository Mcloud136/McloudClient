using System.Text.Json.Nodes;
using McloudClient.Core;
using Xunit;

namespace Panel.Tests;

public class UserSettingsTests
{
    [Theory]
    [InlineData("https://1.1.1.1/cdn-cgi/trace", true)]
    [InlineData("http://www.gstatic.com/generate_204", true)]
    [InlineData("https://example.com:8443/x", true)]
    [InlineData("ftp://example.com", false)]
    [InlineData("1.1.1.1", false)]
    [InlineData("https://", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void ProbeUrlValidation(string? url, bool expected)
    {
        Assert.Equal(expected, UserSettings.IsValidProbeUrl(url));
    }

    [Fact]
    public void OverrideProbeUrl_RewritesAutoGroupsOnly()
    {
        var profile = JsonNode.Parse("""
        {
          "proxy-groups": [
            {"name":"auto","type":"url-test","proxies":["a"],"url":"http://old.example/204"},
            {"name":"fb","type":"fallback","proxies":["a"]},
            {"name":"pick","type":"select","proxies":["a"],"url":"http://keep.example/"},
            {"name":"lb","type":"load-balance","proxies":["a"]}
          ]
        }
        """)!.AsObject();

        Assert.True(UserSettings.OverrideProbeUrl(profile, UserSettings.DefaultProbeUrl));
        var groups = profile["proxy-groups"]!.AsArray();
        Assert.Equal(UserSettings.DefaultProbeUrl, groups[0]!["url"]!.GetValue<string>());
        Assert.Equal(UserSettings.DefaultProbeUrl, groups[1]!["url"]!.GetValue<string>());
        Assert.Equal("http://keep.example/", groups[2]!["url"]!.GetValue<string>());
        Assert.Null(groups[3]!["url"]);
    }

    [Fact]
    public void OverrideProbeUrl_Idempotent()
    {
        var profile = JsonNode.Parse("""
        {"proxy-groups":[{"name":"auto","type":"url-test","proxies":["a"],"url":"https://1.1.1.1/cdn-cgi/trace"}]}
        """)!.AsObject();
        Assert.False(UserSettings.OverrideProbeUrl(profile, UserSettings.DefaultProbeUrl));
    }

    [Fact]
    public void OverrideProbeUrl_NoGroups_ReturnsFalse()
    {
        var profile = JsonNode.Parse("""{"proxies":[]}""")!.AsObject();
        Assert.False(UserSettings.OverrideProbeUrl(profile, UserSettings.DefaultProbeUrl));
    }
}