using System.Windows;
using System.Windows.Media;

namespace MZ7Zapret.UI;

/// <summary>Срезает два угла (верхний-правый и нижний-левый) — геометрия NeonLab: top-end + bottom-start.</summary>
public static class CutCorner
{
    public static readonly DependencyProperty CutProperty = DependencyProperty.RegisterAttached(
        "Cut", typeof(double), typeof(CutCorner), new PropertyMetadata(0d, OnCutChanged));

    public static void SetCut(DependencyObject d, double value) => d.SetValue(CutProperty, value);
    public static double GetCut(DependencyObject d) => (double)d.GetValue(CutProperty);

    private static void OnCutChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;
        fe.SizeChanged -= OnSizeChanged;
        double cut = (double)e.NewValue;
        if (cut > 0)
        {
            fe.SizeChanged += OnSizeChanged;
            Update(fe);
        }
        else
        {
            fe.Clip = null;
        }
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e) => Update((FrameworkElement)sender);

    private static void Update(FrameworkElement fe)
    {
        double cut = GetCut(fe);
        double w = fe.ActualWidth, h = fe.ActualHeight;
        if (cut <= 0 || w <= 0 || h <= 0) { fe.Clip = null; return; }
        cut = Math.Min(cut, Math.Min(w, h) / 2.0);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(0, 0), true, true);
            ctx.LineTo(new Point(w - cut, 0), true, false);
            ctx.LineTo(new Point(w, cut), true, false);
            ctx.LineTo(new Point(w, h), true, false);
            ctx.LineTo(new Point(cut, h), true, false);
            ctx.LineTo(new Point(0, h - cut), true, false);
        }
        geo.Freeze();
        fe.Clip = geo;
    }
}
