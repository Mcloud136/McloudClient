using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using McloudClient.Core;

namespace McloudClient.Panel;

/// <summary>
/// 面板 HTTP 客户端（v4 §1/§3.5）。
/// 超时：连接 10s / 请求 30s；重试：仅 GET 幂等 1s/2s/4s 上限 3 次；login/logout 永不重试。
/// 日志只写方法名/状态码/耗时（不写 URL/body/头）。
/// </summary>
public sealed class PanelClient : IDisposable
{
    private readonly HttpClient _http;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan[] RetryDelays = [TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4)];

    public PanelClient()
    {
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = Timeout.InfiniteTimeSpan, // 用 per-request CTS 控制
        };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("McloudClient/0.2.0");
    }

    /// <summary>
    /// 发送加密请求。返回解密后的 JSON 字符串。
    /// 失败抛 PanelException（含分类）。GET 幂等请求自动退避重试；POST 不重试。
    /// GET 带参时 bodyObj 序列化为 JSON 经 ?q= 加密透传（中间件 ctx.query.q 机制）。
    /// </summary>
    public async Task<string> RequestAsync(string method, string pathname, object? bodyObj, string? auth, CancellationToken ct = default)
    {
        var isGet = method.Equals("GET", StringComparison.OrdinalIgnoreCase);
        var isLogin = pathname.Contains("/auth/login", StringComparison.Ordinal);
        var maxAttempts = isGet ? RetryDelays.Length + 1 : 1;

        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(RetryDelays[attempt - 1], ct);

            try
            {
                var (status, body) = await SendOnceAsync(method, pathname, bodyObj, auth, ct);
                if (status == 200)
                    return body;

                var error = PanelErrorClassifier.Classify(status, body, isLogin);
                // 仅 GET 且 Server/RateLimited 可重试
                if (isGet && attempt < maxAttempts - 1 &&
                    error.Category is PanelErrorCategory.Server or PanelErrorCategory.RateLimited)
                    continue;
                throw new PanelException(error);
            }
            catch (PanelException) { throw; }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // 超时
                if (isGet && attempt < maxAttempts - 1) continue;
                throw new PanelException(PanelErrorClassifier.NetworkFailure(new TimeoutException()));
            }
            catch (HttpRequestException ex)
            {
                if (isGet && attempt < maxAttempts - 1) continue;
                throw new PanelException(PanelErrorClassifier.NetworkFailure(ex));
            }
            catch (CryptographicException ex)
            {
                throw new PanelException(PanelErrorClassifier.DecryptFailure(ex));
            }
        }
        throw new PanelException(new PanelError(PanelErrorCategory.Server, "重试耗尽"));
    }

    private async Task<(int status, string body)> SendOnceAsync(string method, string pathname, object? bodyObj, string? auth, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(RequestTimeout);

        // body/query 加密与 x-salt 必须用同一 IV（中间件用 x-salt 解密）。
        // GET 带参：JSON 经 ?q= 加密透传（中间件 ctx.query.q 机制）；POST：body 加密。
        string ivB64;
        string? cipherB64 = null;
        string? queryParam = null;
        if (bodyObj != null)
        {
            var json = JsonSerializer.Serialize(bodyObj);
            if (method.Equals("GET", StringComparison.OrdinalIgnoreCase))
            {
                ivB64 = PanelCrypto.NewIvB64();
                queryParam = PanelCrypto.EncryptQuery(json, ivB64);
            }
            else
            {
                (cipherB64, ivB64) = PanelCrypto.EncryptBody(json);
            }
        }
        else
        {
            ivB64 = PanelCrypto.NewIvB64();
        }

        var hashedPath = PanelCrypto.HashPath(pathname);
        if (queryParam != null)
            hashedPath += "?q=" + Uri.EscapeDataString(queryParam);
        using var req = new HttpRequestMessage(
            method.Equals("POST", StringComparison.OrdinalIgnoreCase) ? HttpMethod.Post : HttpMethod.Get,
            AppConfig.SiteBaseUrl + hashedPath);
        req.Headers.TryAddWithoutValidation("x-salt", ivB64);
        req.Headers.TryAddWithoutValidation("x-encrypt-response", "1");
        if (auth != null)
            req.Headers.TryAddWithoutValidation("Authorization", auth); // 裸 JWT，无 Bearer（§0.3 C7）

        if (cipherB64 != null)
        {
            req.Content = new StringContent(cipherB64, Encoding.UTF8, "text/plain");
            req.Headers.TryAddWithoutValidation("x-origin-content-type", "application/json");
        }

        var resp = await _http.SendAsync(req, cts.Token);
        var respBody = await resp.Content.ReadAsStringAsync(cts.Token);

        // 响应解密
        var enc = resp.Headers.TryGetValues("x-encrypt-response", out var ev) && ev.Any(v => v == "1");
        if (enc && resp.Headers.TryGetValues("x-salt", out var sv))
        {
            var salt = sv.First();
            var decrypted = PanelCrypto.DecryptBody(respBody, salt);
            return ((int)resp.StatusCode, decrypted);
        }
        return ((int)resp.StatusCode, respBody);
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>面板请求异常（含错误分类）。</summary>
public sealed class PanelException(PanelError error) : Exception(error.Message)
{
    public PanelError Error { get; } = error;
}