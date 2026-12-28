using System.Windows;
using System.Windows.Media;
using MZ7Zapret.Core;

namespace MZ7Zapret.UI;

public sealed class ListRowVm
{
    public string Name { get; set; } = "";
    public string IpsLabel { get; set; } = "";
    public string IpsTip { get; set; } = "";
    public string Tip { get; set; } = "";
    public Brush Accent { get; set; } = Brushes.Cyan;
    public ListKind Kind { get; set; }
    public bool IsManual { get; set; }
}

public sealed class PickRowVm
{
    public string Rank { get; set; } = "";
    public string Name { get; set; } = "";
    public string Sub { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Latency { get; set; } = "";
    public Brush RowBg { get; set; } = Brushes.Transparent;
    public Brush RowBorder { get; set; } = Brushes.Transparent;
    public Brush RankBrush { get; set; } = Brushes.Gray;
    public Brush NameBrush { get; set; } = Brushes.White;
    public Brush DetailBrush { get; set; } = Brushes.Gray;
    public string Marker { get; set; } = "";
    public Brush MarkerBg { get; set; } = Brushes.Transparent;
    public Brush MarkerFg { get; set; } = Brushes.Black;
    public Visibility MarkerVisibility { get; set; } = Visibility.Collapsed;
}
