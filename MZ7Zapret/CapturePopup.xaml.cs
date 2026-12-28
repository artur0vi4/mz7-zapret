using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using MZ7Zapret.Core;

namespace MZ7Zapret;

/// <summary>Мини-попап возле курсора: «В чёрный / В белый» для домена, выделенного в браузере.</summary>
public partial class CapturePopup : Window
{
    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hwnd, int index, int newStyle);

    public event Action<ListKind, string>? Chosen;

    private readonly DispatcherTimer _timer;
    private string _value = "";

    public CapturePopup()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5.5) };
        _timer.Tick += (_, _) => { _timer.Stop(); Hide(); };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int style = GetWindowLong(hwnd, GWL_EXSTYLE);
            SetWindowLong(hwnd, GWL_EXSTYLE, style | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        };
    }

    public void ShowFor(string value, bool isIp, double left, double top, bool bypassActive)
    {
        _value = value;
        ValueText.Text = value;
        ValueText.ToolTip = value;
        HintText.Text = isIp
            ? "IP / подсеть · куда добавить?"
            : (bypassActive ? "Выделено в браузере · куда добавить?" : "Выделено в браузере · обход сейчас выключен, но в список добавить можно");
        Left = left;
        Top = top;
        _timer.Stop();
        _timer.Start();
        if (!IsVisible) Show();
    }

    public void ForceClose()
    {
        _timer.Stop();
        try { Close(); } catch { }
    }

    private void Choose(ListKind kind)
    {
        _timer.Stop();
        string v = _value;
        Hide();
        try { Chosen?.Invoke(kind, v); } catch { }
    }

    private void BtnBlack_Click(object sender, RoutedEventArgs e) => Choose(ListKind.Black);
    private void BtnWhite_Click(object sender, RoutedEventArgs e) => Choose(ListKind.White);
    private void BtnClose_Click(object sender, RoutedEventArgs e) { _timer.Stop(); Hide(); }
}
