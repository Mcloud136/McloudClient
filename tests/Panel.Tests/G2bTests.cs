using McloudClient.Panel;
using Xunit;

namespace Panel.Tests;

/// <summary>G2b：Clash YAML → 内核 profile 转换器测试（fixture 驱动，无真实凭据）。</summary>
public class ClashConverterTests
{
    private const string Yaml = """
        proxies:
          - name: HK-1
            type: vless
            server: hk1.example.com
            port: 443
            uuid: 11111111-1111-1111-1111-111111111111
            network: ws
            tls: true
            servername: hk1.example.com
            encryption: mlkem768x25519plus.native.1rtt.TESTKEY
            ws-opts:
              path: /cdn-api
              headers:
                Host: hk1.example.com
            ech-opts:
              enable: true
              query-server-name: cloudflare-ech.com
          - name: HK-2
            type: vless
            server: hk2.example.com
            port: 443
            uuid: 22222222-2222-2222-2222-222222222222
            network: ws
            tls: true
          - name: US-1
            type: vless
            server: us1.example.com
            port: 443
            uuid: 33333333-3333-3333-3333-333333333333
            network: ws
            tls: true
          - name: SS-1
            type: shadowsocks
            server: ss.example.com
            port: 8388
            cipher: aes-256-gcm
            password: test
          - name: TCP-1
            type: vless
            server: tcp.example.com
            port: 443
            uuid: 44444444-4444-4444-4444-444444444444
            network: tcp
            tls: true
        proxy-groups:
          - name: 默认出口
            type: select
            proxies:
              - HK负载
              - DIRECT
          - name: HK负载
            type: load-balance
            url: http://cp.cloudflare.com/generate_204
            interval: 60
            proxies:
              - "/(?i)HK/"
          - name: US负载
            type: url-test
            url: http://cp.cloudflare.com/generate_204
            interval: 120
            tolerance: 30
            proxies:
              - "/(?i)US/"
          - name: 空组
            type: select
            proxies:
              - "/(?i)不存在/"
        rules:
          - IP-CIDR,192.168.0.0/16,DIRECT
          - DOMAIN,example.com,DIRECT
          - GEOSITE,CN,DIRECT
          - GEOIP,CN,DIRECT
          - DOMAIN,orphan.com,不存在的策略
          - MATCH,默认出口
        """;

    private static async Task<ClashProfileConverter.ConversionResult> ConvertAsync()
    {
        var rulesDir = Path.Combine(Path.GetTempPath(), "mcloud-test-rules-" + Guid.NewGuid().ToString("N"));
        try { return await ClashProfileConverter.ConvertAsync(Yaml, rulesDir); }
        finally { if (Directory.Exists(rulesDir)) Directory.Delete(rulesDir, true); }
    }

    [Fact]
    public async Task FiltersUnsupportedProxies()
    {
        var result = await ConvertAsync();
        Assert.Equal(3, result.ProxyCount); // HK-1/HK-2/US-1
        Assert.Equal(2, result.SkippedProxies); // SS-1 + TCP-1
    }

    [Fact]
    public async Task ExpandsRegexGroups()
    {
        var result = await ConvertAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(result.ProfileJson);
        var groups = doc.RootElement.GetProperty("proxy-groups").EnumerateArray().ToList();
        var hk = groups.First(g => g.GetProperty("name").GetString() == "HK负载");
        var members = hk.GetProperty("proxies").EnumerateArray().Select(m => m.GetString()).ToList();
        Assert.Equal(new[] { "HK-1", "HK-2" }, members);
        var us = groups.First(g => g.GetProperty("name").GetString() == "US负载");
        Assert.Equal(new[] { "US-1" }, us.GetProperty("proxies").EnumerateArray().Select(m => m.GetString()).ToList());
    }

    [Fact]
    public async Task DropsEmptyGroups()
    {
        var result = await ConvertAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(result.ProfileJson);
        var names = doc.RootElement.GetProperty("proxy-groups").EnumerateArray()
            .Select(g => g.GetProperty("name").GetString()).ToList();
        Assert.DoesNotContain("空组", names);
        Assert.Equal(3, result.GroupCount);
    }

    [Fact]
    public async Task DropsOrphanRules()
    {
        var result = await ConvertAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(result.ProfileJson);
        var rules = doc.RootElement.GetProperty("rules").EnumerateArray().Select(r => r.GetString()).ToList();
        Assert.DoesNotContain(rules, r => r!.Contains("orphan.com"));
        Assert.Contains("MATCH,默认出口", rules);
        Assert.Equal(5, result.RuleCount);
    }

    [Fact]
    public async Task PreservesNodeFields()
    {
        var result = await ConvertAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(result.ProfileJson);
        var hk1 = doc.RootElement.GetProperty("proxies").EnumerateArray()
            .First(p => p.GetProperty("name").GetString() == "HK-1");
        Assert.Equal("vless", hk1.GetProperty("type").GetString());
        Assert.Equal("ws", hk1.GetProperty("network").GetString());
        Assert.True(hk1.GetProperty("tls").GetBoolean());
        Assert.Equal("hk1.example.com", hk1.GetProperty("servername").GetString());
        Assert.StartsWith("mlkem768x25519plus", hk1.GetProperty("encryption").GetString());
        Assert.Equal("/cdn-api", hk1.GetProperty("ws-opts").GetProperty("path").GetString());
        Assert.Equal("hk1.example.com", hk1.GetProperty("ws-opts").GetProperty("headers").GetProperty("Host").GetString());
        Assert.True(hk1.GetProperty("ech-opts").GetProperty("enable").GetBoolean());
        Assert.Equal("cloudflare-ech.com", hk1.GetProperty("ech-opts").GetProperty("query-server-name").GetString());
    }

    [Fact]
    public async Task PreservesGroupHealthFields()
    {
        var result = await ConvertAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(result.ProfileJson);
        var us = doc.RootElement.GetProperty("proxy-groups").EnumerateArray()
            .First(g => g.GetProperty("name").GetString() == "US负载");
        Assert.Equal("http://cp.cloudflare.com/generate_204", us.GetProperty("url").GetString());
        Assert.Equal(120, us.GetProperty("interval").GetInt32());
        Assert.Equal(30, us.GetProperty("tolerance").GetInt32());
    }

    [Fact]
    public async Task EmptySubscriptionThrows()
    {
        var rulesDir = Path.Combine(Path.GetTempPath(), "mcloud-test-" + Guid.NewGuid().ToString("N"));
        var ex = await Assert.ThrowsAsync<PanelException>(() =>
            ClashProfileConverter.ConvertAsync("proxies: []\nrules: []", rulesDir));
        Assert.Contains("没有可用节点", ex.Error.Message);
    }

    [Fact]
    public async Task NoRulesFallsBackToMatch()
    {
        var yaml = """
            proxies:
              - name: N1
                type: vless
                server: n1.example.com
                port: 443
                uuid: 11111111-1111-1111-1111-111111111111
                network: ws
                tls: true
            proxy-groups:
              - name: G1
                type: select
                proxies: [N1]
            rules: []
            """;
        var rulesDir = Path.Combine(Path.GetTempPath(), "mcloud-test-" + Guid.NewGuid().ToString("N"));
        var result = await ClashProfileConverter.ConvertAsync(yaml, rulesDir);
        using var doc = System.Text.Json.JsonDocument.Parse(result.ProfileJson);
        var rules = doc.RootElement.GetProperty("rules").EnumerateArray().Select(r => r.GetString()).ToList();
        Assert.Equal(new[] { "MATCH,G1" }, rules);
    }
}

/// <summary>G2b：subscription-userinfo 头解析测试。</summary>
public class SubscriptionUserInfoTests
{
    [Fact]
    public void ParsesFullHeader()
    {
        var info = SubscriptionSync.ParseUserInfo("upload=100; download=200; total=5368709120; expire=1893456000");
        Assert.NotNull(info);
        Assert.Equal(100, info!.Upload);
        Assert.Equal(200, info.Download);
        Assert.Equal(5368709120, info.Total);
        Assert.Equal(1893456000, info.Expire);
    }

    [Fact]
    public void ParsesWithoutExpire()
    {
        var info = SubscriptionSync.ParseUserInfo("upload=0; download=0; total=1073741824");
        Assert.NotNull(info);
        Assert.Null(info!.Expire);
    }

    [Fact]
    public void NullOrEmptyReturnsNull()
    {
        Assert.Null(SubscriptionSync.ParseUserInfo(null));
        Assert.Null(SubscriptionSync.ParseUserInfo(""));
        Assert.Null(SubscriptionSync.ParseUserInfo("   "));
    }

    [Fact]
    public void MalformedPartsIgnored()
    {
        var info = SubscriptionSync.ParseUserInfo("upload=abc; download=50; badpart; total=100");
        Assert.NotNull(info);
        Assert.Equal(0, info!.Upload);
        Assert.Equal(50, info.Download);
        Assert.Equal(100, info.Total);
    }
}

/// <summary>G2c：周期标签映射测试。</summary>
public class PeriodLabelTests
{
    [Theory]
    [InlineData("month_price", "月付")]
    [InlineData("quarter_price", "季付")]
    [InlineData("half_year_price", "半年付")]
    [InlineData("year_price", "年付")]
    [InlineData("two_year_price", "两年付")]
    [InlineData("three_year_price", "三年付")]
    [InlineData("onetime_price", "一次性")]
    [InlineData("reset_price", "流量重置包")]
    public void KnownKeysMapped(string key, string expected)
        => Assert.Equal(expected, PeriodLabels.Label(key));

    [Fact]
    public void UnknownKeyReturnsItself()
        => Assert.Equal("unknown", PeriodLabels.Label("unknown"));
}