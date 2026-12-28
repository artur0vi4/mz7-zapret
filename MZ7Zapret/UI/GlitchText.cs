using System.Windows;
using System.Windows.Controls;

namespace MZ7Zapret.UI;

/// <summary>Заголовок с RGB-расслоением (cyan / magenta / violet), как в Neon Cyberpunk v1.0.</summary>
public class GlitchText : Control
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(GlitchText), new FrameworkPropertyMetadata(""));

    public static readonly DependencyProperty GlowColorProperty = DependencyProperty.Register(
        nameof(GlowColor), typeof(System.Windows.Media.Color), typeof(GlitchText),
        new FrameworkPropertyMetadata(System.Windows.Media.Color.FromRgb(0x00, 0xF0, 0xFF)));

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    public System.Windows.Media.Color GlowColor
    {
        get => (System.Windows.Media.Color)GetValue(GlowColorProperty);
        set => SetValue(GlowColorProperty, value);
    }
}
