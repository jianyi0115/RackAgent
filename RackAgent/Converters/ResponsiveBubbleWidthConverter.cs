using System.Globalization;
using System.Windows.Data;

namespace RackAgent.Converters;

/// <summary>
/// 根据消息区可视宽度计算聊天气泡的最大宽度：
/// clamp(可视宽度 × Ratio, MinWidth, MaxWidth)，让气泡随窗口变宽但不铺满整行。
/// </summary>
public sealed class ResponsiveBubbleWidthConverter : IValueConverter
{
    public double Ratio { get; set; } = 0.78;

    public double MinWidth { get; set; } = 680;

    public double MaxWidth { get; set; } = 1100;

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var viewportWidth = value is double width && !double.IsNaN(width) && width > 0
            ? width
            : 0;
        var adaptive = viewportWidth * Ratio;
        return Math.Min(MaxWidth, Math.Max(MinWidth, adaptive));
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
