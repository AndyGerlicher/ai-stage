using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;

namespace AiFrame.Native;

/// <summary>
/// Ctrl+Tab / Ctrl+Shift+Tab for the whole frame. WPF key events can't see keystrokes delivered to the
/// cross-process terminal HWNDs, so a low-level keyboard hook watches for them. The hook lives on its own
/// thread, so a busy UI thread can't stall system input, and it's installed only while this frame is the
/// foreground window, so typing in other apps never passes through it.
/// </summary>
internal sealed class FrameTabShortcut : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WM_QUIT = 0x0012;
    private const uint GA_ROOT = 2;

    private readonly nint _frame;
    private readonly Dispatcher _dispatcher;
    private readonly Action<bool> _cycle;
    private readonly HookCallback _keyboardCallback;
    private readonly WinEventCallback _foregroundCallback;
    private readonly Thread _thread;
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private uint _threadId;
    private nint _keyboardHook;
    private nint _foregroundHook;
    private bool _capturedTab;
    private bool _disposed;

    public FrameTabShortcut(nint frame, Dispatcher dispatcher, Action<bool> cycle)
    {
        _frame = frame;
        _dispatcher = dispatcher;
        _cycle = cycle;
        _keyboardCallback = OnKeyboard;
        _foregroundCallback = OnForegroundChanged;
        _thread = new Thread(Run) { IsBackground = true, Name = "ai-frame Ctrl+Tab" };
        _thread.Start();
        _started.Task.GetAwaiter().GetResult();
    }

    private void Run()
    {
        _threadId = GetCurrentThreadId();
        _foregroundHook = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, 0, _foregroundCallback,
            0, 0, WINEVENT_OUTOFCONTEXT);
        if (_foregroundHook == 0)
        {
            _started.SetException(new Win32Exception("Could not watch the foreground window for Ctrl+Tab."));
            return;
        }
        UpdateKeyboardHook();
        _started.SetResult();

        while (GetMessage(out var message, 0, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        if (_keyboardHook != 0) UnhookWindowsHookEx(_keyboardHook);
        UnhookWinEvent(_foregroundHook);
    }

    private void OnForegroundChanged(nint hook, uint eventType, nint window, int objectId, int childId,
        uint eventThread, uint time) => UpdateKeyboardHook();

    private void UpdateKeyboardHook()
    {
        bool foreground = OwnsForeground(_frame, GetForegroundWindow());
        if (foreground && _keyboardHook == 0)
        {
            _keyboardHook = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardCallback, GetModuleHandle(null), 0);
        }
        else if (!foreground && _keyboardHook != 0)
        {
            UnhookWindowsHookEx(_keyboardHook);
            _keyboardHook = 0;
            _capturedTab = false;
        }
    }

    private nint OnKeyboard(int code, nint message, nint data)
    {
        if (code >= 0 && Marshal.ReadInt32(data) == 0x09 && OwnsForeground(_frame, GetForegroundWindow()))
        {
            bool down = message == 0x0100 || message == 0x0104;
            bool up = message == 0x0101 || message == 0x0105;
            if (down && (GetAsyncKeyState(0x11) & 0x8000) != 0 && (GetAsyncKeyState(0x12) & 0x8000) == 0)
            {
                bool reverse = (GetAsyncKeyState(0x10) & 0x8000) != 0;
                _capturedTab = true;
                if (!_dispatcher.HasShutdownStarted)
                    _dispatcher.BeginInvoke(() =>
                    {
                        if (OwnsForeground(_frame, GetForegroundWindow())) _cycle(reverse);
                    });
                return 1;
            }
            if (up && _capturedTab)
            {
                _capturedTab = false;
                return 1;
            }
        }
        return CallNextHookEx(_keyboardHook, code, message, data);
    }

    private static bool OwnsForeground(nint frame, nint foreground) =>
        foreground != 0 && (foreground == frame || GetAncestor(foreground, GA_ROOT) == frame);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        PostThreadMessage(_threadId, WM_QUIT, 0, 0);
        _thread.Join(TimeSpan.FromSeconds(2));
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nint WParam;
        public nint LParam;
        public uint Time;
        public int X;
        public int Y;
        public uint Private;
    }

    private delegate nint HookCallback(int code, nint message, nint data);
    private delegate void WinEventCallback(nint hook, uint eventType, nint window, int objectId, int childId,
        uint eventThread, uint time);

    [DllImport("user32.dll", EntryPoint = "SetWindowsHookExW", SetLastError = true)]
    private static extern nint SetWindowsHookEx(int type, HookCallback callback, nint module, uint thread);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")]
    private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")]
    private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint module, WinEventCallback callback,
        uint process, uint thread, uint flags);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll", EntryPoint = "GetMessageW")]
    private static extern int GetMessage(out Message message, nint window, uint filterMin, uint filterMax);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(ref Message message);
    [DllImport("user32.dll", EntryPoint = "PostThreadMessageW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint thread, uint message, nint wParam, nint lParam);
    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);
}
