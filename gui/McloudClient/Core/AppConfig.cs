namespace McloudClient.Core;

/// <summary>
/// 应用常量与命令行配置（v4 §0.6/§1）。
/// 管道名与安装器一致（installer.nsi:72）；站点基址编译期固定（审查 C2：防凭据劫持）。
/// </summary>
public static class AppConfig
{
    /// <summary>内核命名管道名（不含 \\.\pipe\ 前缀）。与 installer.nsi/install-service.sh 一致。</summary>
    public const string PipeName = "mcloud-client";

    /// <summary>面板站点基址。编译期固定，不可编辑（审查 C2：可编辑基址=凭据劫持漏洞）。</summary>
    public const string SiteBaseUrl = "https://origin.wxmuma.cn";

    /// <summary>Windows 服务名（仅服务控制用，与管道名无关）。</summary>
    public const string ServiceName = "McloudCore";

    /// <summary>凭据库目标名。</summary>
    public const string CredentialTarget = "McloudClient:Panel";

    /// <summary>解析命令行 --pipe 参数（安装器传入）；缺省用 PipeName。优先级：命令行 > 默认。</summary>
    public static string ResolvePipeName(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--pipe")
            {
                var v = args[i + 1];
                // 接受完整路径 \\.\pipe\xxx 或裸名 xxx
                const string prefix = @"\\.\pipe\";
                return v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                    ? v[prefix.Length..]
                    : v;
            }
        }
        return PipeName;
    }
}