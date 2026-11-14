using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using McloudClient.Core;
using McloudClient.Panel;

namespace McloudClient;

/// <summary>
/// QQ 式小登录窗口（v4 UX 修订：纯 QQ 式，未登录不可用代理）。
/// 登录成功 → 关闭自身 → App 打开大主窗口。
/// </summary>
public sealed partial class LoginWindow : Window
{
    private bool _startupTried;
    private bool _opened;

    public LoginWindow()
    {
        InitializeComponent();
        // 固定小窗尺寸，不可最大化/调整
        AppWindow.Resize(new Windows.Graphics.SizeInt32(360, 480));
        var presenter = Microsoft.UI.Windowing.OverlappedPresenter.Create();
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        AppWindow.SetPresenter(presenter);
        // 关闭按钮 = 退出应用（登录框无处可藏）
        AppWindow.Closing += (_, _) =>
        {
            Application.Current.Exit();
        };
        // 回车登录
        PasswordInput.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) OnLoginClick(this, new RoutedEventArgs());
        };
        // 启动静默登录（有凭据时）
        Activated += async (_, _) => await TryStartupAsync();
    }

    private async Task TryStartupAsync()
    {
        if (_startupTried || _opened) return;
        _startupTried = true;
        if (!SecretStore.Exists()) return;
        SetBusy(true, "自动登录中...");
        await App.Session.InitializeAsync();
        if (App.Session.IsAuthenticated)
        {
            OpenMainOnce();
        }
        else
        {
            SetBusy(false, "登录面板账号");
            ErrorText.Text = App.Session.LastError ?? "";
        }
    }

    private void OpenMainOnce()
    {
        if (_opened) return;
        _opened = true;
        App.OpenMainWindow();
        Close();
    }

    private async void OnLoginClick(object sender, RoutedEventArgs e)
    {
        var email = EmailInput.Text.Trim();
        var password = PasswordInput.Password;
        if (string.IsNullOrEmpty(email) || string.IsNullOrEmpty(password))
        {
            ErrorText.Text = "请输入邮箱和密码";
            return;
        }
        SetBusy(true, "登录中...");
        ErrorText.Text = "";
        await App.Session.LoginAsync(email, password, RememberCheck.IsChecked == true);
        if (App.Session.IsAuthenticated)
        {
            OpenMainOnce();
        }
        else
        {
            SetBusy(false, "登录面板账号");
            ErrorText.Text = App.Session.LastError ?? "登录失败";
        }
    }

    private void SetBusy(bool busy, string status)
    {
        LoginButton.IsEnabled = !busy;
        EmailInput.IsEnabled = !busy;
        PasswordInput.IsEnabled = !busy;
        RememberCheck.IsEnabled = !busy;
        StatusText.Text = status;
    }
}