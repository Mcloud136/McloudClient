using McloudClient.Panel;
using Xunit;

namespace Panel.Tests;

/// <summary>
/// 错误决策树全分支单测（v4 §3.5 / 门禁 4A-1 / 验收 V2）。
/// fixture 来源：evidence/g2a/fixtures（脱敏实测响应）。
/// </summary>
public class ErrorClassifierTests
{
    // ── 200 不经过分类器（PanelClient 直接返回），此处测非 200 ──

    [Fact]
    public void Login429_AlwaysLocked_RegardlessOfMessage()
    {
        // login 429 一律 Locked（状态码判定，不依赖消息语言）
        var e = PanelErrorClassifier.Classify(429, """{"message":"密码错误次数过多，请 60 分钟后再试"}""", isLogin: true);
        Assert.Equal(PanelErrorCategory.Locked, e.Category);

        var e2 = PanelErrorClassifier.Classify(429, """{"message":"some unknown rate limit"}""", isLogin: true);
        Assert.Equal(PanelErrorCategory.Locked, e2.Category);
    }

    [Fact]
    public void NonLogin429_RateLimited()
    {
        var e = PanelErrorClassifier.Classify(429, """{"message":"too many requests"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.RateLimited, e.Category);
    }

    [Fact]
    public void WrongPassword500_Chinese_InvalidCredentials()
    {
        var e = PanelErrorClassifier.Classify(500, """{"message":"邮箱或密码错误"}""", isLogin: true);
        Assert.Equal(PanelErrorCategory.InvalidCredentials, e.Category);
    }

    [Fact]
    public void WrongPassword500_English_InvalidCredentials()
    {
        var e = PanelErrorClassifier.Classify(500, """{"message":"Incorrect email or password"}""", isLogin: true);
        Assert.Equal(PanelErrorCategory.InvalidCredentials, e.Category);
    }

    [Fact]
    public void Other500_Server()
    {
        var e = PanelErrorClassifier.Classify(500, """{"message":"internal error"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.Server, e.Category);
    }

    [Fact]
    public void Expired403_Chinese()
    {
        var e = PanelErrorClassifier.Classify(403, """{"message":"未登录或登陆已过期"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.Expired, e.Category);
    }

    [Fact]
    public void Banned403_Chinese()
    {
        var e = PanelErrorClassifier.Classify(403, """{"message":"账号已被封禁"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.Banned, e.Category);
    }

    [Fact]
    public void Banned403_English()
    {
        var e = PanelErrorClassifier.Classify(403, """{"message":"Account banned"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.Banned, e.Category);
    }

    [Fact]
    public void DecryptError403()
    {
        var e = PanelErrorClassifier.Classify(403, """{"message":"请求解密失败"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.DecryptError, e.Category);
    }

    [Fact]
    public void Unauthorized401_Expired()
    {
        var e = PanelErrorClassifier.Classify(401, """{"message":"unauthorized"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.Expired, e.Category);
    }

    [Fact]
    public void NotFound404_Server()
    {
        var e = PanelErrorClassifier.Classify(404, """{"message":"Not Found"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.Server, e.Category);
    }

    [Fact]
    public void MethodNotAllowed405_Server()
    {
        var e = PanelErrorClassifier.Classify(405, "<html>405</html>", isLogin: false);
        Assert.Equal(PanelErrorCategory.Server, e.Category);
    }

    [Fact]
    public void Validation422_InvalidInput()
    {
        var e = PanelErrorClassifier.Classify(422, """{"message":"The email field is required."}""", isLogin: true);
        Assert.Equal(PanelErrorCategory.InvalidInput, e.Category);
    }

    [Theory]
    [InlineData(502)]
    [InlineData(504)]
    public void GatewayErrors_Server(int code)
    {
        var e = PanelErrorClassifier.Classify(code, """{"message":"后端服务不可用"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.Server, e.Category);
    }

    [Fact]
    public void NonJsonHtml_Server()
    {
        var e = PanelErrorClassifier.Classify(500, "<html><body>error</body></html>", isLogin: false);
        Assert.Equal(PanelErrorCategory.Server, e.Category);
    }

    [Fact]
    public void EmptyBody_Server()
    {
        var e = PanelErrorClassifier.Classify(503, "", isLogin: false);
        Assert.Equal(PanelErrorCategory.Server, e.Category);
    }

    [Fact]
    public void UnknownStatus_Server()
    {
        var e = PanelErrorClassifier.Classify(418, """{"message":"teapot"}""", isLogin: false);
        Assert.Equal(PanelErrorCategory.Server, e.Category);
    }

    [Fact]
    public void DecryptFailure_DecryptError()
    {
        var e = PanelErrorClassifier.DecryptFailure(new System.Security.Cryptography.CryptographicException());
        Assert.Equal(PanelErrorCategory.DecryptError, e.Category);
    }

    [Fact]
    public void NetworkFailure_Network()
    {
        var e = PanelErrorClassifier.NetworkFailure(new HttpRequestException());
        Assert.Equal(PanelErrorCategory.Network, e.Category);
    }

    [Fact]
    public void MessagePreserved_OriginalText()
    {
        var e = PanelErrorClassifier.Classify(429, """{"message":"密码错误次数过多，请 60 分钟后再试"}""", isLogin: true);
        Assert.Contains("60 分钟", e.Message);
    }
}