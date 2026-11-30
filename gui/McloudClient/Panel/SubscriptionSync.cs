using System.Text.Json;
using McloudClient.Core;

namespace McloudClient.Panel;

/// <summary>
/// 订阅同步（G2b）：getSubscribe→subscribe_url→GET(UA clash-verge)→
/// Clash YAML→ClashProfileConverter→IPC apply_profile。
/// 订阅 URL 与 profile JSON（含 uuid/encryption）仅在本类内流转，禁日志/UI。
/// </summary>
public sealed class SubscriptionSync : IDisposable
{
    private readonly PanelClient _client;
    private readonly IpcClient _ipc;
    private readonly HttpClient _subHttp;
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private static string RulesDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "McloudClient", "rules");

    public SubscriptionSync(PanelClient client, IpcClient ipc)
    {
        _client = client;
        _ipc = ipc;
        _subHttp = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromSeconds(60),
        };
        _subHttp.DefaultRequestHeaders.UserAgent.ParseAdd("clash-verge/v2.3.0");
    }

    /// <summary>
    /// 执行一次同步。auth 为 JWT（Panel 内部传入）。
    /// 失败抛 PanelException/IpcException；内核保证失败保留旧配置。
    /// </summary>
    public async Task<SubscriptionSyncResult> SyncAsync(string auth, CancellationToken ct = default)
    {
        await _syncLock.WaitAsync(ct);
        try
        {
            // 1. getSubscribe → subscribe_url（内存，不落盘）
            var subJson = await _client.RequestAsync("GET", "/api/v1/user/getSubscribe", null, auth, ct);
            using var subDoc = JsonDocument.Parse(subJson);
            var subscribeUrl = subDoc.RootElement.GetProperty("data").GetProperty("subscribe_url").GetString()
                ?? throw new PanelException(new PanelError(PanelErrorCategory.Server, "订阅地址为空"));

            // 2. 直拉订阅（Clash YAML；subscription-userinfo 头透传）
            using var resp = await _subHttp.GetAsync(subscribeUrl, ct);
            if (!resp.IsSuccessStatusCode)
                throw new PanelException(new PanelError(PanelErrorCategory.Server, $"订阅拉取失败（HTTP {(int)resp.StatusCode}）"));
            var yaml = await resp.Content.ReadAsStringAsync(ct);
            var userInfo = ParseUserInfo(resp.Headers.TryGetValues("subscription-userinfo", out var values)
                ? values.FirstOrDefault() : null);

            // 3. YAML → 内核 profile JSON
            var conversion = await ClashProfileConverter.ConvertAsync(
                yaml, RulesDir, allowPrivateCapability: true, ct);

            // 3.5 用户测速地址优先于订阅自带 url（设置页可改）
            var profileNode = System.Text.Json.Nodes.JsonNode.Parse(conversion.ProfileJson)
                ?? throw new PanelException(new PanelError(PanelErrorCategory.Server, "订阅转换结果为空"));
            UserSettings.OverrideProbeUrl((System.Text.Json.Nodes.JsonObject)profileNode, UserSettings.Load().ProbeUrl);

            // 4. IPC apply_profile（内核先构建后替换，失败保留旧配置）
            // 用原始 JSON 字节构造请求，避免 JsonElement 二次序列化
            var applyResult = await _ipc.RequestRawAsync("apply_profile",
                "{\"profile\":" + profileNode.ToJsonString() + "}", ct);
            var version = applyResult.GetProperty("version").GetInt32();

            // 4.5 秘密走独立 IPC，仅驻留内核内存；落盘只走 DPAPI/Credential Manager。
            await InjectCapabilitySecretsAsync(_ipc, conversion.CapabilitySecrets, ct);
            SecretStore.SaveCapabilitySecrets(conversion.CapabilitySecrets);

            return new SubscriptionSyncResult
            {
                ProxyCount = conversion.ProxyCount,
                GroupCount = conversion.GroupCount,
                RuleCount = conversion.RuleCount,
                SkippedProxies = conversion.SkippedProxies,
                KernelVersion = version,
                UserInfo = userInfo,
            };
        }
        finally { _syncLock.Release(); }
    }

    /// <summary>通过独立 IPC 原子替换内核 capability 秘密快照；空列表清除旧秘密。</summary>
    internal static async Task<JsonElement> InjectCapabilitySecretsAsync(
        IpcClient ipc, IEnumerable<CapabilitySecretRecord> secrets, CancellationToken ct = default)
    {
        var payload = secrets.Select(secret => new
        {
            secret_ref = secret.SecretRef,
            kid = secret.Kid,
            secret = secret.Secret,
        }).ToArray();
        return await ipc.RequestAsync("inject_capability_secrets", new { secrets = payload }, ct);
    }

    /// <summary>解析 subscription-userinfo: upload=N; download=N; total=N; expire=N。</summary>
    internal static SubscriptionUserInfo? ParseUserInfo(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        long upload = 0, download = 0, total = 0;
        long? expire = null;
        foreach (var part in header.Split(';', StringSplitOptions.TrimEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2 || !long.TryParse(kv[1], out var value)) continue;
            switch (kv[0])
            {
                case "upload": upload = value; break;
                case "download": download = value; break;
                case "total": total = value; break;
                case "expire": expire = value; break;
            }
        }
        return new SubscriptionUserInfo(upload, download, total, expire);
    }

    public void Dispose()
    {
        _subHttp.Dispose();
        _syncLock.Dispose();
    }
}