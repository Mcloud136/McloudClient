using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace McloudClient.Core;

/// <summary>更新 manifest（对齐 docs/update-manifest.json）。</summary>
public sealed record UpdateManifest(string Version, string Url, string Sha256, string Signature);

/// <summary>更新检查结果。</summary>
public sealed record UpdateCheckResult(bool HasUpdate, string CurrentVersion, UpdateManifest? Manifest, string? Error);

/// <summary>
/// 自动更新：Ed25519 验签 manifest → 版本比较 → 下载 → SHA256 校验 → 静默安装。
/// 验签失败硬拒绝，无降级路径（FA 硬前置）。公钥编译期嵌入，私钥永不入库。
/// 签名消息格式：version\nurl\nsha256（与 tools 签名工具一致）。
/// </summary>
public sealed class UpdateService
{
    /// <summary>双渠道：Gitee 国内优先，GitHub 兜底。</summary>
    public static readonly string[] ManifestUrls =
    [
        "https://gitee.com/wxbns/mcloud-client/raw/main/update-manifest.json",
        "https://raw.githubusercontent.com/Mcloud136/McloudClient/main/docs/update-manifest.json",
    ];

    private readonly HttpClient _http;
    private readonly byte[] _publicKey;

    public UpdateService(HttpClient? http = null, byte[]? publicKey = null)
    {
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        _publicKey = publicKey ?? LoadEmbeddedPublicKey();
    }

    public static string CurrentVersion =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    private static byte[] LoadEmbeddedPublicKey()
    {
        var asm = Assembly.GetExecutingAssembly();
        var name = asm.GetManifestResourceNames().First(n => n.EndsWith("update-public-key.hex"));
        using var stream = asm.GetManifestResourceStream(name)!;
        using var reader = new StreamReader(stream);
        var hex = reader.ReadToEnd().Trim();
        return Convert.FromHexString(hex);
    }

    /// <summary>验签 manifest。签名消息 = version\nurl\nsha256。</summary>
    public bool VerifyManifest(UpdateManifest m)
    {
        if (string.IsNullOrEmpty(m.Signature) || m.Signature.Length != 128) return false;
        byte[] sig;
        try { sig = Convert.FromHexString(m.Signature); }
        catch (FormatException) { return false; }
        var message = Encoding.UTF8.GetBytes($"{m.Version}\n{m.Url}\n{m.Sha256}");
        return global::Ed25519.Ed25519.Verify(sig, message, _publicKey);
    }

    /// <summary>语义化版本比较：remote > current 返回 true。</summary>
    public static bool IsNewer(string remote, string current)
    {
        if (!Version.TryParse(remote, out var r) || !Version.TryParse(current, out var c))
            return false;
        return r > c;
    }

    /// <summary>逐渠道拉取并验签，返回首个通过验签且有更新的 manifest。</summary>
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken ct = default, IEnumerable<string>? channels = null)
    {
        var current = CurrentVersion;
        string? lastError = null;
        foreach (var url in channels ?? ManifestUrls)
        {
            try
            {
                var json = await _http.GetStringAsync(url, ct);
                var m = ParseManifest(json);
                if (m is null) { lastError = "manifest 格式无效"; continue; }
                if (!VerifyManifest(m)) { lastError = "manifest 验签失败（已拒绝）"; continue; }
                return new UpdateCheckResult(IsNewer(m.Version, current), current, m, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                lastError = ex.Message;
            }
        }
        return new UpdateCheckResult(false, current, null, lastError ?? "所有更新渠道不可达");
    }

    internal static UpdateManifest? ParseManifest(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!r.TryGetProperty("version", out var v) || !r.TryGetProperty("url", out var u) ||
            !r.TryGetProperty("sha256", out var s) || !r.TryGetProperty("signature", out var sig))
            return null;
        return new UpdateManifest(v.GetString() ?? "", u.GetString() ?? "", s.GetString() ?? "", sig.GetString() ?? "");
    }

    /// <summary>下载安装包并校验 SHA256，返回本地路径；校验失败抛异常。</summary>
    public async Task<string> DownloadVerifiedAsync(UpdateManifest m, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        if (!VerifyManifest(m)) throw new InvalidOperationException("manifest 验签失败，拒绝下载");
        var tmp = Path.Combine(Path.GetTempPath(), $"McloudClient-Setup-{m.Version}.exe");
        using var resp = await _http.GetAsync(m.Url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? -1;
        await using var fs = File.Create(tmp);
        var buffer = new byte[81920];
        long read = 0;
        var src = await resp.Content.ReadAsStreamAsync(ct);
        int n;
        while ((n = await src.ReadAsync(buffer, ct)) > 0)
        {
            await fs.WriteAsync(buffer.AsMemory(0, n), ct);
            read += n;
            if (total > 0) progress?.Report((double)read / total);
        }
        fs.Close();
        string actual;
        await using (var verifyStream = File.OpenRead(tmp))
        {
            actual = Convert.ToHexString(await SHA256.HashDataAsync(verifyStream, ct)).ToLowerInvariant();
        }
        if (!string.Equals(actual, m.Sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(tmp);
            throw new InvalidOperationException("安装包 SHA256 校验失败，已删除");
        }
        return tmp;
    }

    /// <summary>静默运行安装器（NSIS /S）。调用方负责退出自身。</summary>
    public static void LaunchInstaller(string path)
    {
        Process.Start(new ProcessStartInfo(path, "/S") { UseShellExecute = true });
    }
}