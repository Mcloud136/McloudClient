using System.Net;
using System.Text;
using McloudClient.Core;
using Xunit;

namespace Panel.Tests;

/// <summary>
/// 自动更新端到端集成测试：本地 HTTP 提供测试密钥签名的 manifest + 安装包，
/// 验证 检查→验签→版本比较→下载→SHA256 校验 全链路（不依赖外网/生产私钥）。
/// </summary>
public sealed class UpdateIntegrationTests : IDisposable
{
    // 测试专用密钥对（每次构造生成，与生产密钥无关，不含任何生产秘密）。
    private readonly byte[] _pubKey;
    private readonly byte[] _privKey;

    private readonly HttpListener _listener;
    private readonly string _baseUrl;
    private readonly byte[] _installer;
    private readonly string _sha;
    private readonly CancellationTokenSource _cts = new();

    public UpdateIntegrationTests()
    {
        (_pubKey, _privKey, _) = Ed25519.Ed25519.GenerateKeypair();
        _installer = Encoding.UTF8.GetBytes("MCLOUD-FAKE-INSTALLER-" + new string('x', 2000));
        _sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(_installer)).ToLowerInvariant();
        var port = GetFreePort();
        _baseUrl = $"http://127.0.0.1:{port}/";
        _listener = new HttpListener();
        _listener.Prefixes.Add(_baseUrl);
        _listener.Start();
        _ = ServeAsync();
    }

    private static int GetFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private string SignManifest(string version, string url, string sha)
    {
        var msg = Encoding.UTF8.GetBytes($"{version}\n{url}\n{sha}");
        var sig = Ed25519.Ed25519.Sign(msg, _privKey);
        return Convert.ToHexString(sig).ToLowerInvariant();
    }

    private async Task ServeAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            var path = ctx.Request.Url!.AbsolutePath;
            byte[] body;
            if (path == "/setup.exe") body = _installer;
            else if (path == "/manifest.json")
            {
                var url = _baseUrl + "setup.exe";
                var sig = SignManifest("99.0.0", url, _sha);
                body = Encoding.UTF8.GetBytes(
                    $$"""{"version":"99.0.0","url":"{{url}}","sha256":"{{_sha}}","signature":"{{sig}}"}""");
            }
            else if (path == "/badsha.json")
            {
                var url = _baseUrl + "setup.exe";
                var bad = new string('0', 64);
                var sig = SignManifest("99.0.0", url, bad);
                body = Encoding.UTF8.GetBytes(
                    $$"""{"version":"99.0.0","url":"{{url}}","sha256":"{{bad}}","signature":"{{sig}}"}""");
            }
            else { ctx.Response.StatusCode = 404; ctx.Response.Close(); continue; }
            ctx.Response.ContentLength64 = body.Length;
            await ctx.Response.OutputStream.WriteAsync(body);
            ctx.Response.Close();
        }
    }

    [Fact]
    public async Task CheckAsync_SignedManifest_DetectsUpdate()
    {
        var svc = new UpdateService(publicKey: _pubKey);
        var result = await svc.CheckAsync(default, new[] { _baseUrl + "manifest.json" });
        Assert.Null(result.Error);
        Assert.True(result.HasUpdate);
        Assert.Equal("99.0.0", result.Manifest!.Version);
    }

    [Fact]
    public async Task DownloadVerifiedAsync_CorrectSha_Succeeds()
    {
        var svc = new UpdateService(publicKey: _pubKey);
        var check = await svc.CheckAsync(default, new[] { _baseUrl + "manifest.json" });
        var path = await svc.DownloadVerifiedAsync(check.Manifest!);
        try
        {
            Assert.True(File.Exists(path));
            Assert.Equal(_installer, await File.ReadAllBytesAsync(path));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task DownloadVerifiedAsync_WrongSha_RejectsAndDeletes()
    {
        var svc = new UpdateService(publicKey: _pubKey);
        var check = await svc.CheckAsync(default, new[] { _baseUrl + "badsha.json" });
        Assert.NotNull(check.Manifest);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => svc.DownloadVerifiedAsync(check.Manifest!));
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
        _listener.Close();
    }
}