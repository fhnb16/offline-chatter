using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using OfflineChatter.Localization;

namespace OfflineChatter.Converters;

// Reserve room for the queue header and two rows before allowing the pinned pages to scroll.
public sealed class ImageNavigationHeight : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values[0] is not true || values[1] is not false ||
            values[2] is not double available || values[3] is not double top || values[4] is not double status)
            return double.PositiveInfinity;
        return Math.Max(48, available - top - status - 184);
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class LimitArcConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        const double center = 36;
        const double radius = 32;
        if (value is not double percent || percent <= 0) return Geometry.Empty;
        if (percent >= 100) return new EllipseGeometry(new Point(center, center), radius, radius);

        var angle = percent * Math.PI / 50;
        var end = new Point(center + radius * Math.Sin(angle), center - radius * Math.Cos(angle));
        var arc = new StreamGeometry();
        using (var context = arc.Open())
        {
            context.BeginFigure(new Point(center, center - radius), isFilled: false, isClosed: false);
            context.ArcTo(end, new Size(radius, radius), 0, percent > 50, SweepDirection.Clockwise, isStroked: true, isSmoothJoin: false);
        }
        arc.Freeze();
        return arc;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility v && v != Visibility.Visible;
}

/// <summary>Пустая строка → Visible (для подсказок-заглушек в полях ввода).</summary>
public sealed class EmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.IsNullOrEmpty(value as string) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Имя ресурса (например, "IconCube") → сам ресурс из словарей приложения.</summary>
public sealed class ResourceKeyConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is string key ? Application.Current?.TryFindResource(key) : null;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Сравнение с параметром: true → Visible.</summary>
public sealed class EqualsToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Null → Collapsed.</summary>
public sealed class NullToCollapsedConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value == null || (value is string s && s.Length == 0) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Размер в байтах → «1,4 ГБ».</summary>
public sealed class BytesConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value switch
        {
            long l => Core.Text.Units.FormatBytes(l),
            int i => Core.Text.Units.FormatBytes(i),
            double d => Core.Text.Units.FormatBytes((long)d),
            _ => string.Empty,
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Человекочитаемые названия значений перечислений: ключ Enum_{Тип}_{Значение} в Strings.resx.</summary>
public sealed class EnumDisplayConverter : IValueConverter
{
    public static string Get(object value) => L.Get("Enum_" + value.GetType().Name + "_" + value);

    /// <summary>Параметр "Hint" — пояснение к значению (ключ Enum_{Тип}_{Значение}_Hint).</summary>
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value == null ? string.Empty
        : parameter as string == "Hint" ? L.Get("Enum_" + value.GetType().Name + "_" + value + "_Hint")
        : Get(value);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
