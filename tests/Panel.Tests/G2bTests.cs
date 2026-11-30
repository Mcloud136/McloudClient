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
            alpn: [http/1.1]
            require-alpn: true
            happy-eyeballs:
              resolution_delay_ms: 60
              first_address_family_count: 1
            http-headers:
              user_agent: McloudClient/test
              accept_language: zh-CN
            encryption: mlkem768x25519plus.native.1rtt.TESTKEY
            ws-opts:
              path: /cdn-api
              headers:
                Host: hk1.example.com
            ech-opts:
              enable: true
              mode: strict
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
        Assert.Equal("http/1.1", hk1.GetProperty("alpn")[0].GetString());
        Assert.True(hk1.GetProperty("require-alpn").GetBoolean());
        Assert.Equal(60, hk1.GetProperty("happy-eyeballs").GetProperty("resolution_delay_ms").GetInt32());
        Assert.Equal("McloudClient/test", hk1.GetProperty("http-headers").GetProperty("user_agent").GetString());
        Assert.Equal("zh-CN", hk1.GetProperty("http-headers").GetProperty("accept_language").GetString());
        Assert.StartsWith("mlkem768x25519plus", hk1.GetProperty("encryption").GetString());
        Assert.Equal("/cdn-api", hk1.GetProperty("ws-opts").GetProperty("path").GetString());
        Assert.Equal("hk1.example.com", hk1.GetProperty("ws-opts").GetProperty("headers").GetProperty("Host").GetString());
        Assert.True(hk1.GetProperty("ech-opts").GetProperty("enable").GetBoolean());
        Assert.Equal("strict", hk1.GetProperty("ech-opts").GetProperty("mode").GetString());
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

public class CapabilityConverterTests
{
    private const string Secret = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";
    private const string Yaml = """
        proxies:
          - name: HK-1
            type: vless
            server: hk1.example.com
            port: 443
            uuid: 11111111-1111-1111-1111-111111111111
            network: ws
            tls: true
            capability:
              mode: required
              header: X-Wxmuma-Capability
              kid: k2026-01
              ttl_sec: 300
              skew_sec: 120
              node_id: 10
              secret_ref: node-10
              secret: AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8
        rules:
          - MATCH,HK-1
        """;

    private static async Task<ClashProfileConverter.ConversionResult> Convert(bool allowPrivate)
    {
        var rulesDir = Path.Combine(Path.GetTempPath(), "mcloud-capability-" + Guid.NewGuid().ToString("N"));
        try { return await ClashProfileConverter.ConvertAsync(Yaml, rulesDir, allowPrivate); }
        finally { if (Directory.Exists(rulesDir)) Directory.Delete(rulesDir, true); }
    }

    [Fact]
    public async Task GenericConversionDropsCapabilityAndSecret()
    {
        var result = await Convert(false);
        var json = System.Text.Encoding.UTF8.GetString(result.ProfileJson);
        Assert.Empty(result.CapabilitySecrets);
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain("capability", json);
    }

    [Fact]
    public async Task ControlledConversionSeparatesMetadataFromSecret()
    {
        var result = await Convert(true);
        var json = System.Text.Encoding.UTF8.GetString(result.ProfileJson);
        Assert.DoesNotContain(Secret, json);
        Assert.DoesNotContain("\"secret\"", json);
        Assert.Contains("secret_ref", json);
        var secret = Assert.Single(result.CapabilitySecrets);
        Assert.Equal("node-10", secret.SecretRef);
        Assert.Equal("k2026-01", secret.Kid);
        Assert.Equal(Secret, secret.Secret);
        Assert.DoesNotContain(Secret, secret.ToString());
    }

    [Fact]
    public async Task ControlledRequiredWithoutSecretFailsClosed()
    {
        var yaml = Yaml.Replace("secret: " + Secret, "secret: \"\"");
        var rulesDir = Path.Combine(Path.GetTempPath(), "mcloud-capability-" + Guid.NewGuid().ToString("N"));
        try
        {
            var ex = await Assert.ThrowsAsync<PanelException>(() =>
                ClashProfileConverter.ConvertAsync(yaml, rulesDir, allowPrivateCapability: true));
            Assert.Contains("Missing required capability secret", ex.Error.Message);
            Assert.DoesNotContain(Secret, ex.Error.Message);
        }
        finally { if (Directory.Exists(rulesDir)) Directory.Delete(rulesDir, true); }
    }
}

public class CapabilitySecretStoreTests
{
    [Fact]
    public void ProtectedStoreRoundTripDoesNotExposeSecretInToString()
    {
        var target = "McloudClient:Test:Capability:" + Guid.NewGuid().ToString("N");
        var secret = new CapabilitySecretRecord
        {
            SecretRef = "node-10",
            Kid = "k2026-01",
            Secret = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8",
        };
        try
        {
            SecretStore.SaveCapabilitySecrets(new[] { secret }, target);
            var loaded = Assert.Single(SecretStore.LoadCapabilitySecrets(target));
            Assert.Equal(secret.SecretRef, loaded.SecretRef);
            Assert.Equal(secret.Kid, loaded.Kid);
            Assert.Equal(secret.Secret, loaded.Secret);
            Assert.DoesNotContain(secret.Secret, loaded.ToString());
        }
        finally { SecretStore.DeleteCapabilitySecrets(target); }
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