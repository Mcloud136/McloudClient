using System.Text.Json;
using System.Text.Json.Nodes;

namespace McloudClient.Core;

/// <summary>
/// 用户设置（%ProgramData%\McloudClient\settings.json）。
/// 仅存非敏感偏好；凭据一律走 CredentialManager，不进本文件。
/// </summary>
public sealed class UserSettings
{
    /// <summary>url-test/fallback 自动选路的 HTTP 探测地址（经节点隧道）。</summary>
    public const string DefaultProbeUrl = "https://1.1.1.1/cdn-cgi/trace";

    private static readonly string SettingsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "McloudClient", "settings.json");

    public string ProbeUrl { get; set; } = DefaultProbeUrl;

    public static UserSettings Load()
    {
        try
        {
            if (File.Exists(SettingsPath))
            {
                var loaded = JsonSerializer.Deserialize<UserSettings>(File.ReadAllText(SettingsPath));
                if (loaded is not null && IsValidProbeUrl(loaded.ProbeUrl))
                    return loaded;
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // 损坏/不可读的设置回退默认，不阻塞启动
        }
        return new UserSettings();
    }

    public void Save()
    {
        var dir = Path.GetDirectoryName(SettingsPath)!;
        Directory.CreateDirectory(dir);
        var tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, SettingsPath, overwrite: true);
    }

    /// <summary>仅接受 http/https 绝对地址且 host 非空。</summary>
    public static bool IsValidProbeUrl(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
        && uri.Host.Length > 0;

    /// <summary>
    /// 用户测速地址优先于订阅自带 url：改写所有 url-test/fallback 组。
    /// 返回是否发生改写。
    /// </summary>
    public static bool OverrideProbeUrl(JsonObject profile, string probeUrl)
    {
        if (profile["proxy-groups"] is not JsonArray groups) return false;
        var changed = false;
        foreach (var group in groups.OfType<JsonObject>())
        {
            var kind = group["type"]?.GetValue<string>();
            if (kind is not ("url-test" or "fallback")) continue;
            if (group["url"]?.GetValue<string>() == probeUrl) continue;
            group["url"] = probeUrl;
            changed = true;
        }
        return changed;
    }
}