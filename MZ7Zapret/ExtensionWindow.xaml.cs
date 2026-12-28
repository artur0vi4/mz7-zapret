using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using MZ7Zapret.Core;

namespace MZ7Zapret;

public partial class ExtensionWindow : Window
{
    public ExtensionWindow()
    {
        InitializeComponent();
        ChromePathBox.Text = ExtensionInstaller.ChromeDir;
        FirefoxPathBox.Text = System.IO.Path.Combine(ExtensionInstaller.FirefoxDir, "manifest.json");
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) { try { DragMove(); } catch { } }
    private void BtnClose_Click(object sender, RoutedEventArgs e) => Close();

    private static void OpenFolder(string dir)
    {
        try { System.IO.Directory.CreateDirectory(dir); Process.Start(new ProcessStartInfo("explorer.exe", "\"" + dir + "\"") { UseShellExecute = true }); } catch { }
    }

    private static void OpenBrowser(string exeName, string url, string[] candidates)
    {
        try
        {
            foreach (var c in candidates)
            {
                if (System.IO.File.Exists(c))
                {
                    Process.Start(new ProcessStartInfo(c, "\"" + url + "\"") { UseShellExecute = false });
                    return;
                }
            }
            var found = FindOnPath(exeName);
            if (found != null) { Process.Start(new ProcessStartInfo(found, "\"" + url + "\"") { UseShellExecute = false }); return; }
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch { }
    }

    private static string? FindOnPath(string exe)
    {
        try
        {
            foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                var p = System.IO.Path.Combine(dir.Trim(), exe);
                if (System.IO.File.Exists(p)) return p;
            }
        }
        catch { }
        return null;
    }

    private void BtnOpenChromeFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(ExtensionInstaller.ChromeDir);
    private void BtnOpenFirefoxFolder_Click(object sender, RoutedEventArgs e) => OpenFolder(ExtensionInstaller.FirefoxDir);

    private void BtnOpenEdge_Click(object sender, RoutedEventArgs e) => OpenBrowser("msedge.exe", "edge://extensions", new[]
    {
        @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
        @"C:\Program Files\Microsoft\Edge\Application\msedge.exe"
    });

    private void BtnOpenChrome_Click(object sender, RoutedEventArgs e) => OpenBrowser("chrome.exe", "chrome://extensions", new[]
    {
        @"C:\Program Files\Google\Chrome\Application\chrome.exe",
        @"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe",
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Google\Chrome\Application\chrome.exe")
    });

    private void BtnOpenFirefoxDebug_Click(object sender, RoutedEventArgs e) => OpenBrowser("firefox.exe", "about:debugging#/runtime/this-firefox", new[]
    {
        @"C:\Program Files\Mozilla Firefox\firefox.exe",
        @"C:\Program Files (x86)\Mozilla Firefox\firefox.exe"
    });
}
