using System.Runtime.InteropServices;
using Avalonia.Controls;
using Serilog;

namespace HSKaraoke.Player.UI;

/// <summary>
/// Ctrl+Shift+Q as a Windows system-wide hotkey. A player started by Task Scheduler at sign-in often never
/// gets keyboard focus (Windows won't let a background launch take the foreground), so a normal key handler
/// would not see the keys even though the window covers the screen. The hotkey arrives regardless, and
/// receiving it gives this process the right to take the foreground so the password can be typed.
/// </summary>
internal sealed partial class GlobalHotkey : IDisposable
{
    private const int Id = 0x4853;          // any app-unique id
    private const uint ModControl = 0x0002, ModShift = 0x0004, ModNoRepeat = 0x4000;
    private const uint VkQ = 0x51;
    private const uint WmHotkey = 0x0312;

    private readonly IntPtr _hwnd;
    private readonly bool _registered;

    private GlobalHotkey(IntPtr hwnd, bool registered) => (_hwnd, _registered) = (hwnd, registered);

    /// <summary>Registers the hotkey for <paramref name="window"/>; null when not on Windows or it failed.</summary>
    public static GlobalHotkey? TryRegister(Window window, Action pressed)
    {
        if (!OperatingSystem.IsWindows()) return null;
        var hwnd = window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (hwnd == IntPtr.Zero) return null;

        Win32Properties.AddWndProcHookCallback(window, (IntPtr _, uint msg, IntPtr wParam, IntPtr _, ref bool handled) =>
        {
            if (msg == WmHotkey && wParam == Id)
            {
                handled = true;
                pressed();
            }
            return IntPtr.Zero;
        });
        if (!RegisterHotKey(hwnd, Id, ModControl | ModShift | ModNoRepeat, VkQ))
        {
            // Another program owns Ctrl+Shift+Q; the in-window key handler still works when the player has focus.
            Log.Warning("Could not register Ctrl+Shift+Q as a global hotkey (error {Error}); it only works while the player has focus",
                Marshal.GetLastPInvokeError());
            return null;
        }
        Log.Information("Ctrl+Shift+Q registered as a global hotkey");
        return new GlobalHotkey(hwnd, true);
    }

    /// <summary>Brings the window to the front with keyboard focus (allowed right after our hotkey fired).</summary>
    public void BringToFront() => SetForegroundWindow(_hwnd);

    public void Dispose()
    {
        if (_registered) UnregisterHotKey(_hwnd, Id);
    }

    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UnregisterHotKey(IntPtr hWnd, int id);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetForegroundWindow(IntPtr hWnd);
}
