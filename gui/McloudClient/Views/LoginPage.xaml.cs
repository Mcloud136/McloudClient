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
        // PasswordBox 不支持 x:Bind Password，手动同步
        PasswordInput.PasswordChanged += (_, _) => ViewModel.Password = PasswordInput.Password;
        // 禁复制（审查 C4）
        PasswordInput.ContextFlyout = null;
    }
}