using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace McloudClient.Services;

/// <summary>
/// 系统代理接管：启用前保存原始设置，退出时恢复。
/// </summary>
public static class SystemProxy
{
    private const string InternetSettings = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int dwOption, IntPtr lpBuffer, int dwBufferLength);

    private const int INTERNET_OPTION_SETTINGS_CHANGED = 39;
    private const int INTERNET_OPTION_REFRESH = 37;

    // 保存的原始设置
    private static int _origEnable;
    private static string? _origServer;
    private static string? _origOverride;
    private static bool _saved;

    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettings);
            return key?.GetValue("ProxyEnable") is int v && v == 1;
        }
    }

    public static void Enable(string socksAddress)
    {
        using var key = Registry.CurrentUser.CreateSubKey(InternetSettings);
        // 首次启用时保存原始值
        if (!_saved)
        {
            _origEnable = key.GetValue("ProxyEnable") is int e ? e : 0;
            _origServer = key.GetValue("ProxyServer") as string;
            _origOverride = key.GetValue("ProxyOverride") as string;
            _saved = true;
        }
        key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
        key.SetValue("ProxyServer", $"socks={socksAddress}", RegistryValueKind.String);
        key.SetValue("ProxyOverride", "localhost;127.*;10.*;192.168.*;<local>", RegistryValueKind.String);
        NotifyChange();
    }

    /// <summary>恢复到启用前的原始代理设置。</summary>
    public static void Restore()
    {
        if (!_saved) return;
        using var key = Registry.CurrentUser.CreateSubKey(InternetSettings);
        key.SetValue("ProxyEnable", _origEnable, RegistryValueKind.DWord);
        if (_origServer != null)
            key.SetValue("ProxyServer", _origServer, RegistryValueKind.String);
        else
            key.DeleteValue("ProxyServer", false);
        if (_origOverride != null)
            key.SetValue("ProxyOverride", _origOverride, RegistryValueKind.String);
        else
            key.DeleteValue("ProxyOverride", false);
        _saved = false;
        NotifyChange();
    }

    public static void Disable()
    {
        using var key = Registry.CurrentUser.CreateSubKey(InternetSettings);
        key.SetValue("ProxyEnable", 0, RegistryValueKind.DWord);
        NotifyChange();
    }

    private static void NotifyChange()
    {
        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_SETTINGS_CHANGED, IntPtr.Zero, 0);
        InternetSetOption(IntPtr.Zero, INTERNET_OPTION_REFRESH, IntPtr.Zero, 0);
    }
}