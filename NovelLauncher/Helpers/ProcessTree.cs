using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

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
    /// Несколько попыток найти живой игровой процесс после выхода лаунчера-прокладки:
    /// сначала проверяются прямые и вложенные потомки <paramref name="parentPid"/>,
    /// затем любые новые процессы внутри <paramref name="underDirectory"/>, запущенные
    /// не раньше <paramref name="notBefore"/> (на случай запуска через оболочку/прокладку).
    /// </summary>
    public static async Task<Process?> FindChildAsync(
        int parentPid,
        DateTime notBefore,
        string underDirectory,
        int attempts = 3,
        int delayMs = 250,
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(underDirectory)) return null;
        var tries = Math.Max(1, attempts);
        for (var i = 0; i < tries; i++)
        {
            var found = FindChild(parentPid, notBefore, underDirectory);
            if (found is not null) return found;
            if (i + 1 < tries)
                await Task.Delay(delayMs, cancellationToken);
        }
        return null;
    }

    /// <summary>
    /// Живой процесс, запущенный процессом <paramref name="parentPid"/> (или другой
    /// процесс, стартовавший не раньше <paramref name="notBefore"/>), чей exe
    /// лежит внутри папки <paramref name="underDirectory"/>.
    /// <paramref name="notBefore"/> защищает от повторно выданного PID:
    /// потомок не может быть старше родителя. Проверка папки — от случайных
    /// потомков: игра могла открыть браузер или программу обновления и выйти,
    /// а принимать их за игру (и внедрять в них оверлей) нельзя.
    /// </summary>
    public static Process? FindChild(int parentPid, DateTime notBefore, string underDirectory)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(underDirectory)) return null;

        string root;
        try
        {
            root = Path.GetFullPath(underDirectory).TrimEnd('\\', '/') + "\\";
        }
        catch
        {
            return null;
        }

        var entries = SnapshotProcesses();
        if (entries.Count == 0) return null;

        var selfPid = (uint)Environment.ProcessId;
        var stubPid = (uint)parentPid;
        var checkedPids = new HashSet<uint> { 0, selfPid, stubPid };

        // 1. Сначала ищем прямых и транзитивных потомков лаунчера-прокладки (BFS).
        var queue = new Queue<uint>();
        queue.Enqueue(stubPid);
        while (queue.Count > 0)
        {
            var currentParent = queue.Dequeue();
            foreach (var (pid, ppid) in entries)
            {
                if (ppid != currentParent || !checkedPids.Add(pid)) continue;
                var match = TryMatchProcess(pid, notBefore, root);
                if (match is not null) return match;
                queue.Enqueue(pid);
            }
        }

        // 2. Запасной проход: любой свежий процесс из папки игры (если пускатель запустил его
        //    через ShellExecute/COM и родительский PID перешёл к explorer/svchost).
        foreach (var (pid, _) in entries)
        {
            if (!checkedPids.Add(pid)) continue;
            var match = TryMatchProcess(pid, notBefore, root);
            if (match is not null) return match;
        }

        return null;
    }

    private static List<(uint Pid, uint ParentPid)> SnapshotProcesses()
    {
        var list = new List<(uint, uint)>();
        var snapshot = CreateToolhelp32Snapshot(SnapProcess, 0);
        if (snapshot == IntPtr.Zero || snapshot == InvalidHandle) return list;
        try
        {
            var entry = new ProcessEntry32 { Size = (uint)Marshal.SizeOf<ProcessEntry32>() };
            if (!Process32FirstW(snapshot, ref entry)) return list;
            do
            {
                list.Add((entry.ProcessId, entry.ParentProcessId));
            }
            while (Process32NextW(snapshot, ref entry));
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return list;
    }

    private static Process? TryMatchProcess(uint pid, DateTime notBefore, string root)
    {
        var path = ImagePath(pid);
        if (path is null || !path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;

        Process? child = null;
        try
        {
            child = Process.GetProcessById((int)pid);
            if (!child.HasExited && child.StartTime >= notBefore)
                return child;
        }
        catch
        {
            // Процесс уже вышел или к нему нет доступа — не наш случай.
        }
        child?.Dispose();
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
