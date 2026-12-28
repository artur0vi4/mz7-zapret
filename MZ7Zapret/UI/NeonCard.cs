using System.Windows;
using System.Windows.Controls;

namespace MZ7Zapret.UI;

/// <summary>Панель NeonLab: 1px градиентная рамка cyan→violet→magenta + тёмная заливка, срезы top-end + bottom-start.</summary>
public class NeonCard : ContentControl
{
    public static readonly DependencyProperty CutProperty = DependencyProperty.Register(
        nameof(Cut), typeof(double), typeof(NeonCard), new FrameworkPropertyMetadata(22d));

    public double Cut
    {
        get => (double)GetValue(CutProperty);
        set => SetValue(CutProperty, value);
    }
}
