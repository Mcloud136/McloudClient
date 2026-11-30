using System.Security.Cryptography;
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
    /// <summary>转换结果：profile JSON 字节 + 统计；秘密只在独立内存列表中，不在 ProfileJson。</summary>
    public sealed record ConversionResult(byte[] ProfileJson, int ProxyCount, int GroupCount, int RuleCount, int SkippedProxies)
    {
        public IReadOnlyList<CapabilitySecretRecord> CapabilitySecrets { get; init; } = [];
    }

    /// <summary>
    /// 转换 Clash YAML。rulesDir 为 rule-provider payload 落盘目录（绝对路径）。
    /// </summary>
    public static async Task<ConversionResult> ConvertAsync(string yaml, string rulesDir, CancellationToken ct = default) =>
        await ConvertAsync(yaml, rulesDir, allowPrivateCapability: false, ct);

    /// <summary>
    /// 转换 Clash YAML。仅 authenticated self-client subscription 可显式允许私有 capability；
    /// 通用第三方配置默认忽略整段 capability，绝不输出秘密。
    /// </summary>
    public static async Task<ConversionResult> ConvertAsync(
        string yaml, string rulesDir, bool allowPrivateCapability, CancellationToken ct = default)
    {
        var deserializer = new DeserializerBuilder().Build();
        var root = deserializer.Deserialize<Dictionary<object, object?>>(yaml)
            ?? throw new PanelException(new PanelError(PanelErrorCategory.Server, "订阅内容为空"));

        var capabilitySecrets = new List<CapabilitySecretRecord>();
        var proxies = ConvertProxies(root, allowPrivateCapability, capabilitySecrets, out var skipped);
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
        return new ConversionResult(json, proxies.Count, groups.Count, rules.Count, skipped)
        {
            CapabilitySecrets = capabilitySecrets,
        };
    }

    private static List<Dictionary<string, object?>> ConvertProxies(
        Dictionary<object, object?> root, bool allowPrivateCapability,
        List<CapabilitySecretRecord> capabilitySecrets, out int skipped)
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
            if (p.GetValueOrDefault("alpn") is List<object?> alpn)
                proxy["alpn"] = alpn.Select(Str).ToList();
            if (p.GetValueOrDefault("require-alpn") is { } requireAlpn)
                proxy["require-alpn"] = Bool(requireAlpn);
            if (p.GetValueOrDefault("happy-eyeballs") is Dictionary<object, object?> happyEyeballs)
                proxy["happy-eyeballs"] = ConvertHappyEyeballs(happyEyeballs);
            if (p.GetValueOrDefault("http-headers") is Dictionary<object, object?> policy)
                proxy["http-headers"] = ConvertHttpHeaders(policy);

            if (p.GetValueOrDefault("ws-opts") is Dictionary<object, object?> ws)
            {
                var wsOpts = new Dictionary<string, object?>();
                if (ws.GetValueOrDefault("path") is { } path) wsOpts["path"] = Str(path);
                if (ws.GetValueOrDefault("headers") is Dictionary<object, object?> headers)
                {
                    var h = new Dictionary<string, string>();
                    foreach (var (k, v) in headers) h[Str(k)] = Str(v);
                    // Clash 常在 ws-opts.headers 下发这三类非秘密头；转换为内核统一策略。
                    if (!p.ContainsKey("http-headers"))
                    {
                        var derived = new Dictionary<string, object?>();
                        foreach (var (name, canonical) in new[]
                        {
                            ("User-Agent", "user_agent"), ("Origin", "origin"),
                            ("Accept-Language", "accept_language")
                        })
                        {
                            var entry = h.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
                            if (entry.Value != null) derived[canonical] = entry.Value;
                        }
                        if (derived.Count > 0) proxy["http-headers"] = derived;
                    }
                    wsOpts["headers"] = h;
                }
                proxy["ws-opts"] = wsOpts;
            }
            if (p.GetValueOrDefault("ech-opts") is Dictionary<object, object?> ech)
            {
                var echOpts = new Dictionary<string, object?> { ["enable"] = Bool(ech.GetValueOrDefault("enable")) };
                if (ech.GetValueOrDefault("mode") is { } echMode)
                {
                    var mode = Str(echMode).ToLowerInvariant();
                    if (mode is not ("off" or "auto" or "strict"))
                        throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid ECH mode"));
                    echOpts["mode"] = mode;
                }
                if (ech.GetValueOrDefault("query-server-name") is { } qsn && Str(qsn) is { Length: > 0 } qsnv)
                    echOpts["query-server-name"] = qsnv;
                proxy["ech-opts"] = echOpts;
            }
            if (allowPrivateCapability && p.GetValueOrDefault("capability") is Dictionary<object, object?> capability)
            {
                var metadata = ConvertCapability(capability, Str(p.GetValueOrDefault("name")), out var secret);
                proxy["capability"] = metadata;
                if (secret != null) capabilitySecrets.Add(secret);
            }
            result.Add(proxy);
        }
        return result;
    }

    private static Dictionary<string, object?> ConvertHttpHeaders(Dictionary<object, object?> source)
    {
        var result = new Dictionary<string, object?>();
        foreach (var (key, canonical) in new[]
        {
            ("user_agent", "user_agent"), ("user-agent", "user_agent"), ("User-Agent", "user_agent"),
            ("origin", "origin"), ("Origin", "origin"),
            ("accept_language", "accept_language"), ("accept-language", "accept_language"),
            ("Accept-Language", "accept_language")
        })
        {
            if (source.TryGetValue(key, out var value)) result[canonical] = Str(value);
        }
        if (source.Keys.Any(key => !new[] { "user_agent", "user-agent", "User-Agent", "origin", "Origin",
                "accept_language", "accept-language", "Accept-Language" }.Contains(Str(key))))
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "Disallowed HTTP header policy"));
        return result;
    }

    private static Dictionary<string, object?> ConvertHappyEyeballs(Dictionary<object, object?> source)
    {
        var result = new Dictionary<string, object?>();
        foreach (var key in new[] { "resolution_delay_ms", "attempt_delay_ms", "minimum_attempt_delay_ms",
                     "maximum_attempt_delay_ms", "first_address_family_count" })
            if (source.TryGetValue(key, out var value)) result[key] = Int(value);
        if (source.Keys.Any(key => !result.ContainsKey(Str(key))))
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid happy-eyeballs option"));
        return result;
    }

    private static Dictionary<string, object?> ConvertCapability(
        Dictionary<object, object?> source, string nodeName, out CapabilitySecretRecord? secret)
    {
        secret = null;
        var mode = Str(source.GetValueOrDefault("mode")).ToLowerInvariant() switch
        {
            "" or "off" => "off",
            "optional" => "optional",
            "required" => "required",
            _ => throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability mode")),
        };
        var header = Str(source.GetValueOrDefault("header"));
        if (header.Length == 0) header = "X-Wxmuma-Capability";
        if (header.Length > 64 || !header.All(b => b is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9'
            || "!#$%&'*+-.^_`|~".Contains(b))
            || new[] { "host", "connection", "upgrade", "sec-websocket-key", "sec-websocket-version",
                "sec-websocket-protocol", "content-length", "transfer-encoding" }
                .Any(reserved => header.Equals(reserved, StringComparison.OrdinalIgnoreCase)))
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability header"));

        var kid = Str(source.GetValueOrDefault("kid"));
        if (kid.Length > 64 || kid.Any(c => c is '\r' or '\n' or '\0'))
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability kid"));
        var ttl = CapabilityInt(source, "ttl_sec", "ttl", "max_ttl_sec", 300);
        var skew = CapabilityInt(source, "skew_sec", "skew", "clock_skew_sec", 120);
        if (ttl is < 1 or > 3600 || skew is < 0 or > 3600)
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability timing"));
        var nodeId = CapabilityLong(source, "node_id", 0);
        if (nodeId is < 0 or > uint.MaxValue)
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability node_id"));

        var secretRef = Str(source.GetValueOrDefault("secret_ref"));
        if (secretRef.Length == 0)
            secretRef = "node-" + Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(nodeName)))[..32].ToLowerInvariant();
        if (secretRef.Length > 128 || !secretRef.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':'))
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability secret_ref"));

        var metadata = new Dictionary<string, object?>
        {
            ["mode"] = mode,
            ["header"] = header,
            ["kid"] = kid,
            ["ttl_sec"] = ttl,
            ["skew_sec"] = skew,
            ["node_id"] = nodeId,
            ["secret_ref"] = secretRef,
        };
        var encodedSecret = Str(source.GetValueOrDefault("secret"));
        if (encodedSecret.Length == 0)
        {
            if (mode == "required")
                throw new PanelException(new PanelError(PanelErrorCategory.Server, "Missing required capability secret"));
            return metadata;
        }

        string base64;
        try
        {
            base64 = encodedSecret.Replace('-', '+').Replace('_', '/');
            base64 = base64.PadRight((base64.Length + 3) / 4 * 4, '=');
            if (Convert.FromBase64String(base64).Length != 32) throw new FormatException();
        }
        catch (FormatException)
        {
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability secret"));
        }
        if (mode != "off")
            secret = new CapabilitySecretRecord { SecretRef = secretRef, Kid = kid, Secret = encodedSecret };
        return metadata;
    }

    private static int CapabilityInt(
        Dictionary<object, object?> source, string name, int defaultValue)
    {
        if (!source.TryGetValue(name, out var value)) return defaultValue;
        if (value is int i) return i;
        if (int.TryParse(Str(value), out var parsed)) return parsed;
        throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability integer"));
    }

    private static long CapabilityLong(
        Dictionary<object, object?> source, string name, long defaultValue)
    {
        if (!source.TryGetValue(name, out var value)) return defaultValue;
        if (value is long l) return l;
        if (value is int i) return i;
        if (long.TryParse(Str(value), out var parsed)) return parsed;
        throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability integer"));
    }

    private static int CapabilityInt(
        Dictionary<object, object?> source, string preferred, string alias1,
        string alias2, int defaultValue)
    {
        foreach (var key in new[] { preferred, alias1, alias2 })
        {
            if (!source.TryGetValue(key, out var value)) continue;
            if (value is int i) return i;
            if (int.TryParse(Str(value), out var parsed)) return parsed;
            throw new PanelException(new PanelError(PanelErrorCategory.Server, "Invalid capability integer"));
        }
        return defaultValue;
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