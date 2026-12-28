using System.Runtime.InteropServices;

namespace MZ7Zapret.Core;

/// <summary>
/// Глобальные горячие клавиши Ctrl+Alt+B / Ctrl+Alt+W и низкоуровневый хук правой кнопки мыши
/// ( для попапа "добавить в список" при выделенном тексте в браузере ).
/// </summary>
public sealed class TextCapture : IDisposable
{
    public const int HotkeyBlackId = 0x4E01;
    public const int HotkeyWhiteId = 0x4E02;

    private Native.LowLevelMouseProc? _hookProc;
    private IntPtr _hook = IntPtr.Zero;
    private Thread? _hookThread;
    private uint _hookThreadId;
    private Action<Native.POINT>? _onRightClick;
    private volatile bool _hookWanted;

    public bool HookRunning { get; private set; }

    // ================= HOTKEYS =================

    public bool RegisterHotkeys(IntPtr hwnd)
    {
        bool b = Native.RegisterHotKey(hwnd, HotkeyBlackId, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, Native.VK_B);
        bool w = Native.RegisterHotKey(hwnd, HotkeyWhiteId, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, Native.VK_W);
        if (!b || !w) Log.Warn("Не удалось зарегистрировать глобальные горячие клавиши (заняты другой программой?)");
        return b && w;
    }

    public void UnregisterHotkeys(IntPtr hwnd)
    {
        try { Native.UnregisterHotKey(hwnd, HotkeyBlackId); } catch { }
        try { Native.UnregisterHotKey(hwnd, HotkeyWhiteId); } catch { }
    }

    // ================= CLIPBOARD CAPTURE =================

    public static async Task WaitModifiersReleasedAsync(int timeoutMs = 1500)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            bool ctrl = (Native.GetAsyncKeyState(Native.VK_CONTROL) & 0x8000) != 0;
            bool alt = (Native.GetAsyncKeyState(Native.VK_MENU) & 0x8000) != 0;
            if (!ctrl && !alt) return;
            await Task.Delay(25).ConfigureAwait(false);
        }
    }

    /// <summary>Копирует выделение из активного окна (эмулирует Ctrl+C) и возвращает текст, если буфер обмена изменился.</summary>
    public static async Task<string> CopySelectionAsync(int waitMs = 400)
    {
        uint before = Native.GetClipboardSequenceNumber();
        Native.SendCtrlC();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitMs)
        {
            await Task.Delay(25).ConfigureAwait(false);
            uint now = Native.GetClipboardSequenceNumber();
            if (now != before)
            {
                await Task.Delay(15).ConfigureAwait(false);
                return Native.GetClipboardText();
            }
        }
        return "";
    }

    // ================= MOUSE HOOK =================

    public void StartMouseHook(Action<Native.POINT> onRightClickUp)
    {
        if (_hookWanted) { _onRightClick = onRightClickUp; return; }
        _onRightClick = onRightClickUp;
        _hookWanted = true;
        _hookThread = new Thread(HookThreadProc) { IsBackground = true, Name = "MZ7Zapret.MouseHook" };
        _hookThread.Start();
    }

    public void StopMouseHook()
    {
        _hookWanted = false;
        try
        {
            if (_hookThreadId != 0) Native.PostThreadMessage(_hookThreadId, Native.WM_QUIT, IntPtr.Zero, IntPtr.Zero);
            _hookThread?.Join(800);
        }
        catch { }
        _hookThread = null;
        _hookThreadId = 0;
        _hook = IntPtr.Zero;
        HookRunning = false;
    }

    private void HookThreadProc()
    {
        _hookThreadId = Native.GetCurrentThreadId();
        _hookProc = HookCallback;
        _hook = Native.SetWindowsHookEx(Native.WH_MOUSE_LL, _hookProc, Native.GetModuleHandle(null), 0);
        HookRunning = _hook != IntPtr.Zero;
        if (!HookRunning)
        {
            Log.Warn("Не удалось установить хук мыши: " + Marshal.GetLastWin32Error());
            return;
        }
        while (Native.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            Native.TranslateMessage(ref msg);
            Native.DispatchMessage(ref msg);
        }
        if (_hook != IntPtr.Zero)
        {
            Native.UnhookWindowsHookEx(_hook);
            _hook = IntPtr.Zero;
        }
        HookRunning = false;
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (int)wParam == Native.WM_RBUTTONUP)
        {
            try
            {
                var info = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
                _onRightClick?.Invoke(info.pt);
            }
            catch { }
        }
        return Native.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    public void Dispose()
    {
        StopMouseHook();
    }
}
