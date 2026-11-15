using System.Text.RegularExpressions;
using YamlDotNet.Serialization;

namespace McloudClient.Panel;

/// <summary>
/// Clash YAML → 内核 profile JSON 转换器（G2b）。
/// 对齐 scripts/clash2profile.py 语义 + 内核 profile.rs 约束：
/// - 仅保留 vless+ws 节点（内核 validate_proxy 硬约束），其余跳过并计数；
/// - 策略组正则成员（"/(?i)HK/"）展开为匹配节点名（内核无正则支持）；
/// - 空组丢弃；规则引用的策略不存在时丢弃该规则（与 Clash 降级语义一致）；
/// - rule-providers 下载 payload 写本地文本文件（内核只读本地文件）；
/// - 未知字段忽略（serde 侧 likewise）。
/// 输出 JSON 含节点凭据（uuid/encryption），仅在 Panel/ 内流转，禁日志。
/// </summary>
public static class ClashProfileConverter
{
    /// <summary>转换结果：profile JSON 字节 + 统计。</summary>
    public sealed record ConversionResult(byte[] ProfileJson, int ProxyCount, int GroupCount, int RuleCount, int SkippedProxies);

    /// <summary>
    /// 转换 Clash YAML。rulesDir 为 rule-provider payload 落盘目录（绝对路径）。
    /// </summary>
    public static async Task<ConversionResult> ConvertAsync(string yaml, string rulesDir, CancellationToken ct = default)
    {
        var deserializer = new DeserializerBuilder().Build();
        var root = deserializer.Deserialize<Dictionary<object, object?>>(yaml)
            ?? throw new PanelException(new PanelError(PanelErrorCategory.Server, "订阅内容为空"));

        var proxies = ConvertProxies(root, out var skipped);
        var proxyNames = proxies.Select(p => (string)p["name"]!).ToHashSet(StringComparer.Ordinal);
        var groups = ConvertGroups(root, proxyNames);
        var groupNames = groups.Select(g => (string)g["name"]!).ToHashSet(StringComparer.Ordinal);

        var providers = await ConvertProvidersAsync(root, rulesDir, ct);
        var rules = ConvertRules(root, proxyNames, groupNames, providers.Keys.ToHashSet(StringComparer.Ordinal));

        if (proxies.Count == 0)
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "订阅中没有可用节点（仅支持 VLESS+WS）"));
        if (rules.Count == 0)
            rules.Add("MATCH," + (groups.Count > 0 ? (string)groups[0]["name"]! : "DIRECT"));

        var profile = new Dictionary<string, object?>
        {
            ["proxies"] = proxies,
            ["proxy-groups"] = groups,
            ["rule-providers"] = providers,
            ["rules"] = rules,
        };
        var json = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(profile);
        return new ConversionResult(json, proxies.Count, groups.Count, rules.Count, skipped);
    }

    private static List<Dictionary<string, object?>> ConvertProxies(Dictionary<object, object?> root, out int skipped)
    {
        skipped = 0;
        var result = new List<Dictionary<string, object?>>();
        foreach (var item in AsList(root.GetValueOrDefault("proxies")))
        {
            if (item is not Dictionary<object, object?> p) { skipped++; continue; }
            var type = Str(p.GetValueOrDefault("type"));
            var network = Str(p.GetValueOrDefault("network"));
            if (type != "vless" || network != "ws") { skipped++; continue; }

            var proxy = new Dictionary<string, object?>
            {
                ["name"] = Str(p.GetValueOrDefault("name")),
                ["type"] = "vless",
                ["server"] = Str(p.GetValueOrDefault("server")),
                ["port"] = Int(p.GetValueOrDefault("port")),
                ["uuid"] = Str(p.GetValueOrDefault("uuid")),
                ["network"] = "ws",
                ["tls"] = Bool(p.GetValueOrDefault("tls")),
            };
            if (p.GetValueOrDefault("servername") is { } sn && Str(sn) is { Length: > 0 } snv)
                proxy["servername"] = snv;
            if (p.GetValueOrDefault("encryption") is { } enc && Str(enc) is { Length: > 0 } encv)
                proxy["encryption"] = encv;
            if (Bool(p.GetValueOrDefault("skip-cert-verify")))
                proxy["skip-cert-verify"] = true;

            if (p.GetValueOrDefault("ws-opts") is Dictionary<object, object?> ws)
            {
                var wsOpts = new Dictionary<string, object?>();
                if (ws.GetValueOrDefault("path") is { } path) wsOpts["path"] = Str(path);
                if (ws.GetValueOrDefault("headers") is Dictionary<object, object?> headers)
                {
                    var h = new Dictionary<string, string>();
                    foreach (var (k, v) in headers) h[Str(k)] = Str(v);
                    wsOpts["headers"] = h;
                }
                proxy["ws-opts"] = wsOpts;
            }
            if (p.GetValueOrDefault("ech-opts") is Dictionary<object, object?> ech)
            {
                var echOpts = new Dictionary<string, object?> { ["enable"] = Bool(ech.GetValueOrDefault("enable")) };
                if (ech.GetValueOrDefault("query-server-name") is { } qsn && Str(qsn) is { Length: > 0 } qsnv)
                    echOpts["query-server-name"] = qsnv;
                proxy["ech-opts"] = echOpts;
            }
            result.Add(proxy);
        }
        return result;
    }

    private static List<Dictionary<string, object?>> ConvertGroups(Dictionary<object, object?> root, HashSet<string> proxyNames)
    {
        var result = new List<Dictionary<string, object?>>();
        foreach (var item in AsList(root.GetValueOrDefault("proxy-groups")))
        {
            if (item is not Dictionary<object, object?> g) continue;
            var name = Str(g.GetValueOrDefault("name"));
            var kind = Str(g.GetValueOrDefault("type"));
            if (name.Length == 0 || kind.Length == 0) continue;

            var members = new List<string>();
            foreach (var m in AsList(g.GetValueOrDefault("proxies")))
            {
                var member = Str(m);
                if (member.Length == 0) continue;
                if (member.StartsWith('/') && member.EndsWith('/') && member.Length > 2)
                {
                    // 正则过滤器：展开为匹配的节点名（面板 ClashVerge 同语义）
                    var pattern = member[1..^1];
                    Regex regex;
                    try { regex = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1)); }
                    catch (ArgumentException) { continue; }
                    foreach (var proxyName in proxyNames)
                        if (regex.IsMatch(proxyName) && !members.Contains(proxyName))
                            members.Add(proxyName);
                }
                else if (proxyNames.Contains(member) || member.Equals("DIRECT", StringComparison.OrdinalIgnoreCase)
                    || member.Equals("REJECT", StringComparison.OrdinalIgnoreCase))
                {
                    if (!members.Contains(member)) members.Add(member);
                }
                // 其他组名引用：内核 resolve_depth 支持嵌套组，保留
                else if (!members.Contains(member)) members.Add(member);
            }
            if (members.Count == 0) continue; // 空组丢弃（面板 array_filter 同语义）

            var group = new Dictionary<string, object?>
            {
                ["name"] = name,
                ["type"] = kind,
                ["proxies"] = members,
            };
            if (g.GetValueOrDefault("url") is { } url && Str(url) is { Length: > 0 } urlv) group["url"] = urlv;
            if (g.GetValueOrDefault("interval") is { } interval) group["interval"] = Int(interval);
            if (g.GetValueOrDefault("tolerance") is { } tolerance) group["tolerance"] = Int(tolerance);
            result.Add(group);
        }
        return result;
    }

    private static async Task<Dictionary<string, object?>> ConvertProvidersAsync(
        Dictionary<object, object?> root, string rulesDir, CancellationToken ct)
    {
        var providers = new Dictionary<string, object?>();
        if (root.GetValueOrDefault("rule-providers") is not Dictionary<object, object?> spec)
            return providers;

        Directory.CreateDirectory(rulesDir);
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        foreach (var (key, value) in spec)
        {
            if (value is not Dictionary<object, object?> provider) continue;
            var name = Str(key);
            var behavior = Str(provider.GetValueOrDefault("behavior"));
            if (name.Length == 0 || behavior is not ("domain" or "ipcidr" or "classical")) continue;

            List<string>? payload = null;
            // 优先本地缓存，其次 url 下载（clash2profile.py 同语义）
            if (provider.GetValueOrDefault("path") is { } localPath && File.Exists(Str(localPath)))
            {
                try { payload = ParsePayload(await File.ReadAllTextAsync(Str(localPath), ct)); }
                catch { /* 本地不可读则走 url */ }
            }
            if (payload == null && provider.GetValueOrDefault("url") is { } url && Str(url) is { Length: > 0 } urlv)
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Get, urlv);
                    req.Headers.UserAgent.ParseAdd("clash-verge/v2.3.0");
                    using var resp = await http.SendAsync(req, ct);
                    if (resp.IsSuccessStatusCode)
                        payload = ParsePayload(await resp.Content.ReadAsStringAsync(ct));
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
            }
            if (payload == null || payload.Count == 0) continue; // 跳过不可用 provider

            var fileName = Path.Combine(rulesDir, SanitizeFileName(name) + ".txt");
            await File.WriteAllLinesAsync(fileName, payload, ct);
            providers[name] = new Dictionary<string, object?> { ["behavior"] = behavior, ["path"] = fileName };
        }
        return providers;
    }

    private static List<string> ConvertRules(Dictionary<object, object?> root,
        HashSet<string> proxyNames, HashSet<string> groupNames, HashSet<string> providerNames)
    {
        var rules = new List<string>();
        foreach (var item in AsList(root.GetValueOrDefault("rules")))
        {
            var rule = Str(item).Trim();
            if (rule.Length == 0 || rule.StartsWith('#')) continue;
            var parts = rule.Split(',');
            if (parts.Length < 2) continue;
            var policy = parts[^1].Trim();
            var isBuiltin = policy.Equals("DIRECT", StringComparison.OrdinalIgnoreCase)
                || policy.Equals("REJECT", StringComparison.OrdinalIgnoreCase);
            if (!isBuiltin && !proxyNames.Contains(policy) && !groupNames.Contains(policy)) continue;
            if (parts[0].Trim().Equals("RULE-SET", StringComparison.OrdinalIgnoreCase)
                && parts.Length >= 3 && !providerNames.Contains(parts[1].Trim())) continue;
            rules.Add(rule);
        }
        return rules;
    }

    private static List<string> ParsePayload(string text)
    {
        var deserializer = new DeserializerBuilder().Build();
        var doc = deserializer.Deserialize<Dictionary<object, object?>>(text);
        return AsList(doc?.GetValueOrDefault("payload"))
            .Select(Str).Where(s => s.Length > 0).ToList();
    }

    private static IEnumerable<object?> AsList(object? value) =>
        value is List<object?> list ? list : [];

    private static string Str(object? value) => value?.ToString() ?? "";
    private static int Int(object? value) => value switch
    {
        int i => i,
        long l => (int)l,
        string s when int.TryParse(s, out var i) => i,
        _ => 0,
    };
    private static bool Bool(object? value) => value switch
    {
        bool b => b,
        string s => s.Equals("true", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };
    private static string SanitizeFileName(string name) =>
        string.Join("_", name.Split(Path.GetInvalidFileNameChars()));
}