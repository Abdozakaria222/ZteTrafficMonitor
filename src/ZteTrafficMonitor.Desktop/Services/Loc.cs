using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace ZteTrafficMonitor.Desktop.Services;

/// <summary>Arabic / English UI strings (resource dictionaries swapped at runtime) and RTL layout.</summary>
public static class Loc
{
    private static ResourceDictionary? _strings;

    public static string Language { get; private set; } = "en";

    public static bool IsArabic => Language == "ar";

    public static FlowDirection Flow => IsArabic ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

    public static void Apply(string language)
    {
        Language = string.Equals(language, "ar", StringComparison.OrdinalIgnoreCase) ? "ar" : "en";
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        if (_strings is not null)
        {
            dictionaries.Remove(_strings);
        }

        _strings = new ResourceDictionary { Source = new Uri("pack://application:,,,/Localization/Strings." + Language + ".xaml", UriKind.Absolute) };
        dictionaries.Add(_strings);

        foreach (Window w in Application.Current.Windows)
        {
            w.FlowDirection = Flow;
            w.Language = System.Windows.Markup.XmlLanguage.GetLanguage(IsArabic ? "ar-EG" : "en-US");
        }
    }

    public static string T(string key)
    {
        var value = Application.Current?.TryFindResource(key) as string;
        return string.IsNullOrEmpty(value) ? key : value;
    }

    public static string F(string key, params object[] args)
    {
        try
        {
            return string.Format(CultureInfo.InvariantCulture, T(key), args);
        }
        catch (FormatException)
        {
            return T(key);
        }
    }

    public static string DefaultLanguage() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar" ? "ar" : "en";
}

/// <summary>Light / dark theme switching.</summary>
public static class ThemeManager
{
    private static ResourceDictionary? _theme;

    public static string Current { get; private set; } = "Light";

    public static void Apply(string theme)
    {
        Current = string.Equals(theme, "Dark", StringComparison.OrdinalIgnoreCase) ? "Dark" : "Light";
        var dictionaries = Application.Current.Resources.MergedDictionaries;
        if (_theme is not null)
        {
            dictionaries.Remove(_theme);
        }

        _theme = new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/" + Current + ".xaml", UriKind.Absolute) };
        dictionaries.Insert(0, _theme);
    }

    public static Brush Brush(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
}
