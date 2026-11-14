using Microsoft.UI.Xaml.Controls;
using McloudClient.Core;
using McloudClient.ViewModels;

namespace McloudClient.Views;

public sealed partial class LoginPage : Page
{
    public AccountViewModel ViewModel { get; }

    public LoginPage()
    {
        ViewModel = new AccountViewModel(App.Session);
        InitializeComponent();
        // PasswordBox 不支持 x:Bind Password，手动同步。
        // UIA SetValue 不触发 PasswordChanged，故登录命令执行前再读一次（见 LoginCommand 包装）。
        PasswordInput.PasswordChanged += (_, _) => ViewModel.Password = PasswordInput.Password;
        // 禁复制（审查 C4）
        PasswordInput.ContextFlyout = null;
        // 登录前同步密码（兼容 UIA 自动化注入）
        ViewModel.PreLoginSync = () => ViewModel.Password = PasswordInput.Password;
    }
}