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
        // 初始页由 SessionCoordinator 决定（审查 A2）：已登录→代理页；未登录→代理页（E7 解耦）
        NavView.SelectedItem = NavView.MenuItems[0];
        ContentFrame.Navigate(typeof(ProxyPage));
        // 登录成功后自动从 LoginPage 切到 AccountPage（状态驱动导航）
        App.Session.StateChanged += OnSessionStateChanged;
    }

    private void OnSessionStateChanged(SessionState state)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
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
        if (args.SelectedItem is NavigationViewItem item && item.Tag is string tag)
        {
            var pageType = tag switch
            {
                "proxy" => typeof(ProxyPage),
                "account" => App.Session.IsAuthenticated ? typeof(AccountPage) : typeof(LoginPage),
                _ => null,
            };
            if (pageType != null && ContentFrame.CurrentSourcePageType != pageType)
                ContentFrame.Navigate(pageType);
        }
    }
}