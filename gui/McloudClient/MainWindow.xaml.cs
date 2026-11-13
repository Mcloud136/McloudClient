using Microsoft.UI.Xaml;
using McloudClient.Views;

namespace McloudClient;

public sealed partial class MainWindow : Window
{
    /// <summary>托盘"退出"时置 true，允许真正关闭。</summary>
    public static bool AllowExit;

    public MainWindow()
    {
        InitializeComponent();
        RootFrame.Navigate(typeof(ProxyPage));
        AppWindow.Closing += (_, args) =>
        {
            if (!AllowExit)
            {
                args.Cancel = true;
                AppWindow.Hide();
            }
        };
    }
}