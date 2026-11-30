using System;
using System.Globalization;
using System.Windows.Data;

namespace InstantReplay.GUI;

/// <summary>
/// Converts slider value/minimum/maximum and the track width into a pixel width
/// for the colored portion of a custom slider template.
/// </summary>
public sealed class SliderFillConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values == null || values.Length < 4) return 0.0;

        double value = ToDouble(values[0]);
        double minimum = ToDouble(values[1]);
        double maximum = ToDouble(values[2]);
        double width = ToDouble(values[3]);

        if (double.IsNaN(value) || double.IsNaN(minimum) || double.IsNaN(maximum) ||
            double.IsNaN(width) || width <= 0 || maximum <= minimum)
            return 0.0;

        double ratio = (value - minimum) / (maximum - minimum);
        ratio = Math.Min(1.0, Math.Max(0.0, ratio));
        return ratio * width;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static double ToDouble(object? value)
    {
        if (value is double d) return d;
        if (value is int i) return i;
        if (value is float f) return f;
        if (value is long l) return l;
        return double.NaN;
    }
}
