using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace McloudClient.Views;

/// <summary>byte[]（PNG）→ BitmapImage（二维码显示，纯内存流）。
/// x:Bind 转换器在 UI 线程同步调用；异步加载完成后通知绑定刷新。</summary>
public class BytesToImageConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not byte[] { Length: > 0 } bytes) return null;
        var image = new BitmapImage();
        _ = LoadAsync(image, bytes);
        return image;
    }

    private static async Task LoadAsync(BitmapImage image, byte[] bytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
        }
        stream.Seek(0);
        await image.SetSourceAsync(stream);
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

/// <summary>bool → Visibility（true=Visible）。</summary>
public class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is bool b && b ? Microsoft.UI.Xaml.Visibility.Visible : Microsoft.UI.Xaml.Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is Microsoft.UI.Xaml.Visibility v && v == Microsoft.UI.Xaml.Visibility.Visible;
}

/// <summary>bool → Visibility（true=Collapsed，反向）。</summary>
public class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is bool b && b ? Microsoft.UI.Xaml.Visibility.Collapsed : Microsoft.UI.Xaml.Visibility.Visible;
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is Microsoft.UI.Xaml.Visibility v && v == Microsoft.UI.Xaml.Visibility.Collapsed;
}