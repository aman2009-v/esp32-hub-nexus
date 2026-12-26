using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ESP32Hub.Agent;

// Runs in the signed-in user's Agent. A Windows service cannot reliably observe desktop mouse input.
public sealed class DesktopEventMonitor : IDisposable
{
    private const int WhMouseLl = 14;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const uint WmQuit = 0x0012;
    private readonly LowLevelMouseProc _callback;
    private readonly HashSet<int> _knownProcessIds = [];
    private readonly ManualResetEventSlim _started = new();
    private readonly Thread _hookThread;
    private IntPtr _hook;
    private uint _hookThreadId;

    public event Action<bool>? MouseClicked;
    public event Action<string>? AppStarted;

    public DesktopEventMonitor()
    {
        _callback = MouseHook;
        SnapshotProcesses();
        _hookThread = new Thread(RunMouseHook)
        {
            IsBackground = true,
            Name = "ESP32 Hub mouse automation",
        };
        _hookThread.Start();
        _started.Wait(TimeSpan.FromSeconds(2));
    }

    public void PollProcesses()
    {
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (_knownProcessIds.Add(process.Id)) AppStarted?.Invoke(process.ProcessName);
            }
            finally { process.Dispose(); }
        }
    }

    private void RunMouseHook()
    {
        _hookThreadId = GetCurrentThreadId();
        _hook = SetWindowsHookEx(WhMouseLl, _callback, IntPtr.Zero, 0);
        _started.Set();
        while (GetMessage(out var message, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref message);
            DispatchMessage(ref message);
        }

        if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    private void SnapshotProcesses()
    {
        foreach (var process in Process.GetProcesses())
        {
            try { _knownProcessIds.Add(process.Id); }
            finally { process.Dispose(); }
        }
    }

    private IntPtr MouseHook(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0)
        {
            if (wParam.ToInt32() == WmLButtonDown) MouseClicked?.Invoke(true);
            if (wParam.ToInt32() == WmRButtonDown) MouseClicked?.Invoke(false);
        }
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hookThreadId != 0) PostThreadMessage(_hookThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        _hookThread.Join(TimeSpan.FromSeconds(1));
        _started.Dispose();
    }

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr wParam, IntPtr lParam);
    [StructLayout(LayoutKind.Sequential)] private struct Message { public IntPtr Hwnd; public uint MessageId; public UIntPtr WParam; public IntPtr LParam; public uint Time; public Point Point; }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X; public int Y; }
    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc callback, IntPtr module, uint threadId);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll")] private static extern int GetMessage(out Message message, IntPtr window, uint min, uint max);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostThreadMessage(uint threadId, uint message, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
}
