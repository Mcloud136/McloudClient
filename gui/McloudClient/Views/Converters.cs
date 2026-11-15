using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;

namespace McloudClient.Views;

public class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is bool b ? !b : value;
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => value is bool b ? !b : value;
}

public class StringToBrushConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is string s ? s switch
        {
            "Green" => new SolidColorBrush(Microsoft.UI.Colors.Green),
            "Red" => new SolidColorBrush(Microsoft.UI.Colors.Red),
            "Orange" => new SolidColorBrush(Microsoft.UI.Colors.Orange),
            _ => new SolidColorBrush(Microsoft.UI.Colors.Gray),
        } : new SolidColorBrush(Microsoft.UI.Colors.Gray);
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}

public class StringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language)
        => value is string s && s.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, string language)
        => throw new NotSupportedException();
}