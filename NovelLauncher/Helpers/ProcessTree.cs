using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NovelLauncher.Helpers;

/// <summary>
/// Поиск дочернего процесса. Нужен для игр с пускателем: у Ren'Py до 7.4 exe
/// в корне игры только запускает настоящий процесс (lib\windows-i686\…) и сразу
/// выходит. Без этого лаунчер считал бы игру закрытой через секунду и внедрял
/// оверлей в уже мёртвый процесс.
/// </summary>
public static class ProcessTree
{
    /// <summary>
    /// Живой процесс, запущенный процессом <paramref name="parentPid"/>, чей exe
    /// лежит внутри папки <paramref name="underDirectory"/>.
    /// <paramref name="notBefore"/> защищает от повторно выданного PID:
    /// потомок не может быть старше родителя. Проверка папки — от случайных
    /// потомков: игра могла открыть браузер или программу обновления и выйти,
    /// а принимать их за игру (и внедрять в них оверлей) нельзя.
    /// </summary>
    public static Process? FindChild(int parentPid, DateTime notBefore, string underDirectory)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(underDirectory)) return null;
        var root = underDirectory.TrimEnd('\\', '/') + "\\";

        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandle) return null;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32FirstW(snapshot, ref entry)) return null;
            do
            {
                if (entry.ParentProcessId != (uint)parentPid || entry.ProcessId == 0) continue;

                Process? child = null;
                try
                {
                    child = Process.GetProcessById((int)entry.ProcessId);
                    if (!child.HasExited && child.StartTime >= notBefore
                        && ImagePath(entry.ProcessId) is { } path
                        && path.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                        return child;
                }
                catch
                {
                    // Процесс уже вышел или к нему нет доступа — не наш случай.
                }
                child?.Dispose();
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return null;
    }

    /// <summary>Полный путь exe процесса; null — нет доступа или процесс вышел.</summary>
    private static string? ImagePath(uint pid)
    {
        var handle = OpenProcess(QueryLimitedInformation, false, pid);
        if (handle == IntPtr.Zero) return null;
        try
        {
            var buffer = new System.Text.StringBuilder(1024);
            var size = (uint)buffer.Capacity;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref size) ? buffer.ToString(0, (int)size) : null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private const uint QueryLimitedInformation = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags,
        System.Text.StringBuilder name, ref uint size);

    private const uint SnapProcess = 0x00000002;
    private static readonly IntPtr InvalidHandle = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry32
    {
        public uint Size;
        public uint Usage;
        public uint ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId;
        public uint Threads;
        public uint ParentProcessId;
        public int PriorityClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref ProcessEntry32 entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
