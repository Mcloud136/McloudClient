using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using McloudClient.Core;
using McloudClient.Views;

namespace McloudClient;

public sealed partial class MainWindow : Window
{
    /// <summary>托盘"退出"时置 true，允许真正关闭。</summary>
    public static bool AllowExit;

    public MainWindow()
    {
        InitializeComponent();
        AppWindow.Closing += (_, args) =>
        {
            if (!AllowExit)
            {
                args.Cancel = true;
                AppWindow.Hide();
            }
        };
        // 主窗口仅在登录后打开（QQ 式）；初始页=代理页
        NavView.SelectedItem = NavView.MenuItems[0];
        ContentFrame.Navigate(typeof(ProxyPage));
        // 登出后回登录框
        App.Session.StateChanged += OnSessionStateChanged;
    }

    private void OnSessionStateChanged(SessionState state)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (state == SessionState.LoggedOut)
            {
                // 登出：关主窗口，回小登录框
                var login = new LoginWindow();
                login.Activate();
                Close();
                return;
            }
            if (NavView.SelectedItem is NavigationViewItem { Tag: "account" })
            {
                var target = state is SessionState.Authenticated or SessionState.Degraded
                    ? typeof(AccountPage) : typeof(LoginPage);
                if (ContentFrame.CurrentSourcePageType != target)
                    ContentFrame.Navigate(target);
            }
        });
    }

    private void NavView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        // 左下角内置设置按钮 = 客户端设置菜单（测速地址/规则编辑）。
        if (args.IsSettingsSelected)
        {
            if (ContentFrame.CurrentSourcePageType != typeof(SettingsPage))
                ContentFrame.Navigate(typeof(SettingsPage));
            return;
        }
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            var pageType = tag switch
            {
                "proxy" => typeof(ProxyPage),
                "account" => App.Session.IsAuthenticated ? typeof(AccountPage) : typeof(LoginPage),
                "shop" => typeof(ShopPage),
                _ => null,
            };
            if (pageType != null && ContentFrame.CurrentSourcePageType != pageType)
                ContentFrame.Navigate(pageType);
        }
    }
}