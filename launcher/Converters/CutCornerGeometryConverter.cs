using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace FTBELauncher.Converters;

/// <summary>
/// Строит геометрию кнопки со срезанными верхним правым и нижним левым углами.
/// </summary>
public sealed class CutCornerGeometryConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 ||
            values[0] is not double width ||
            values[1] is not double height ||
            width <= 0 ||
            height <= 0)
        {
            return Geometry.Empty;
        }

        var cut = 11d;
        if (parameter is string text && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
        {
            cut = parsed;
        }

        cut = Math.Min(cut, Math.Min(width, height) / 2);
        var half = 0.5;

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            context.BeginFigure(new Point(half, half), isFilled: true, isClosed: true);
            context.LineTo(new Point(width - cut, half), isStroked: true, isSmoothJoin: false);
            context.LineTo(new Point(width - half, cut), isStroked: true, isSmoothJoin: false);
            context.LineTo(new Point(width - half, height - half), isStroked: true, isSmoothJoin: false);
            context.LineTo(new Point(cut, height - half), isStroked: true, isSmoothJoin: false);
            context.LineTo(new Point(half, height - cut), isStroked: true, isSmoothJoin: false);
        }

        geometry.Freeze();
        return geometry;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
