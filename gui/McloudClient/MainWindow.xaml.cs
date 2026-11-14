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