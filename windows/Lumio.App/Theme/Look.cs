using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Lumio.App.Theme;

/// <summary>Reads design tokens for things XAML theme resources cannot reach, such as composition brushes.</summary>
public static class Look
{
    private static readonly Windows.UI.ViewManagement.AccessibilitySettings Access = new();
    private static ResourceDictionary? _tokens;

    public static bool ForceContrast { get; set; }
    public static bool HighContrast => ForceContrast || Access.HighContrast;

    public static ResourceDictionary Tokens => _tokens ??= Application.Current.Resources.MergedDictionaries
        .First(d => d.ThemeDictionaries.ContainsKey("Light") && ((ResourceDictionary)d.ThemeDictionaries["Light"]).ContainsKey("TealBrush"));

    public static Color Color(string token, ElementTheme theme)
    {
        string key = HighContrast ? "HighContrast" : theme == ElementTheme.Light ? "Light" : "Default";
        return ((SolidColorBrush)((ResourceDictionary)Tokens.ThemeDictionaries[key])[token + "Brush"]).Color;
    }

    public static Color Color(string token, FrameworkElement at) => Color(token, at.ActualTheme);
    public static Style Style(string key) => (Style)Application.Current.Resources[key];
    public static T Get<T>(string key) => (T)Application.Current.Resources[key];

    /// <summary>Emulates high contrast with the system colours, for screenshots.</summary>
    public static void UseContrastEverywhere()
    {
        ForceContrast = true;
        var t = Tokens.ThemeDictionaries;
        var hc = (ResourceDictionary)t["HighContrast"];
        foreach (var name in new[] { "Light", "Default" })
        {
            var target = (ResourceDictionary)t[name];
            foreach (var key in hc.Keys.ToList())
                if (hc[key] is SolidColorBrush b && target.ContainsKey(key)) ((SolidColorBrush)target[key]).Color = b.Color;
        }
    }
}
