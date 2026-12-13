using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Most.Windows.Views;

internal sealed class CountryFlags : IValueConverter
{
    internal static readonly CountryFlags Source = new();
    private readonly Dictionary<string, ImageSource> _images = new();

    internal ImageSource? Get(string country)
    {
        var file = country == "msk" ? "ru" : country;
        if (file is not ("ru" or "al" or "de" or "ee" or "fi" or "nl" or "pl")) return null;
        if (_images.TryGetValue(file, out var cached)) return cached;
        var bitmap = new BitmapImage(new Uri($"pack://application:,,,/MOST;component/Assets/Flags/{file}.png", UriKind.Absolute));
        bitmap.Freeze();
        _images[file] = bitmap;
        return bitmap;
    }

    internal static StackPanel WithLabel(TextBlock label, string country, bool bridge)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        void Add(string code)
        {
            if (Source.Get(code) is not { } flag) return;
            row.Children.Add(new Image {
                Source = flag, Width = 19, Height = 14, Stretch = Stretch.Uniform,
                Margin = new Thickness(0, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center,
            });
        }
        if (bridge && country.Length > 0 && country != "msk") Add("msk");
        Add(country);
        row.Children.Add(label);
        return row;
    }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not Most.Windows.Core.Profile profile) return DependencyProperty.UnsetValue;
        if (parameter is "origin") return profile.IsBridge && profile.Country.Length > 0 && profile.Country != "msk"
            ? (object)Get("msk")! : DependencyProperty.UnsetValue;
        return (object?)Get(profile.Country) ?? DependencyProperty.UnsetValue;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
