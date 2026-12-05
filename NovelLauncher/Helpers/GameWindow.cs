using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NovelLauncher.Helpers;

/// <summary>
/// Окно запущенной игры: вернуть ему фокус из окна-компаньона.
/// Как окно-компаньон остаётся видно над игрой — см. <see cref="GameWindowKeeper"/>.
/// </summary>
public static class GameWindow
{
    /// <summary>
    /// Делает окно игры активным. Работает, пока активно наше окно: Windows
    /// разрешает передавать фокус только процессу, у которого он сейчас есть.
    /// </summary>
    public static bool Activate(int pid)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            var hwnd = process.MainWindowHandle;
            if (hwnd == IntPtr.Zero) return false;
            if (IsIconic(hwnd)) ShowWindow(hwnd, SwRestore);
            return SetForegroundWindow(hwnd);
        }
        catch
        {
            return false; // игра уже закрылась
        }
    }

    private const int SwRestore = 9;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
}
