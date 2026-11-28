using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using PharmaDocShare.Core.Models;

namespace PharmaDocShare.Client.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool b) return b ? Visibility.Visible : Visibility.Collapsed;
        if (value is int count) return count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (value is long lCount) return lCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        return Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is Visibility.Visible;
    }
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is bool b) return b ? Visibility.Collapsed : Visibility.Visible;
        if (value is int count) return count > 0 ? Visibility.Collapsed : Visibility.Visible;
        if (value is long lCount) return lCount > 0 ? Visibility.Collapsed : Visibility.Visible;
        return Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is not Visibility.Visible;
    }
}

public sealed class EqualityToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool match = string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);
        return match ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class InverseEqualityToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        bool match = string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.OrdinalIgnoreCase);
        return match ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class FileSizeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not long bytes)
        {
            if (value is int intBytes) bytes = intBytes;
            else return "0 B";
        }

        string[] suffixes = ["B", "KB", "MB", "GB", "TB"];
        int counter = 0;
        decimal number = bytes;

        while (Math.Round(number / 1024) >= 1)
        {
            number /= 1024;
            counter++;
        }

        return $"{number:n1} {suffixes[counter]}";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class DateTimeConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DateTime dt) return "-";

        var local = dt.ToLocalTime();
        if (string.Equals(parameter as string, "exact", StringComparison.OrdinalIgnoreCase))
        {
            return local.ToString("dd MMM yyyy, hh:mm tt");
        }

        var diff = DateTime.Now - local;
        string rel = diff.TotalMinutes < 1 ? "Just now" :
                     diff.TotalMinutes < 60 ? $"{(int)diff.TotalMinutes}m ago" :
                     diff.TotalHours < 24 ? $"{(int)diff.TotalHours}h ago" :
                     diff.TotalDays < 7 ? $"{(int)diff.TotalDays}d ago" : "";

        if (string.Equals(parameter as string, "audit", StringComparison.OrdinalIgnoreCase))
        {
            return string.IsNullOrEmpty(rel)
                ? local.ToString("dd MMM yyyy, hh:mm tt")
                : $"{local:dd MMM yyyy, hh:mm tt} ({rel})";
        }

        return string.IsNullOrEmpty(rel) ? local.ToString("MMM dd, yyyy HH:mm") : rel;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class LockIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is true ? "\uD83D\uDD12" : "\uD83D\uDD13";
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class RoleBadgeBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not UserRole role) return new SolidColorBrush(Color.FromRgb(107, 114, 128));

        return role switch
        {
            UserRole.SuperAdmin => new SolidColorBrush(Color.FromRgb(220, 38, 38)), // Red
            UserRole.Admin => new SolidColorBrush(Color.FromRgb(0, 120, 212)),      // Blue
            UserRole.Manager => new SolidColorBrush(Color.FromRgb(0, 180, 216)),    // Teal
            UserRole.Auditor => new SolidColorBrush(Color.FromRgb(124, 58, 237)),   // Purple
            UserRole.Staff => new SolidColorBrush(Color.FromRgb(16, 185, 129)),     // Green
            UserRole.Viewer => new SolidColorBrush(Color.FromRgb(107, 114, 128)),   // Gray
            _ => new SolidColorBrush(Color.FromRgb(107, 114, 128))
        };
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}

public sealed class NotNullToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value != null;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) => throw new NotSupportedException();
}
