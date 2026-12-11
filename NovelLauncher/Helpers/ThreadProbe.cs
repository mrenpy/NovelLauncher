#if DEBUG
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
#endif

namespace NovelLauncher.Helpers;

/// <summary>
/// «Где крутится поток» — диагностика для сторожа зависаний.
///
/// Когда поток отрисовки занят на 100% ядра, по одной цифре нагрузки не понять, где он
/// застрял: в видеодрайвере, в ANGLE/Direct3D или в цикле самой Avalonia. Чтобы узнать,
/// поток нужно много раз подряд на мгновение остановить и посмотреть, какую инструкцию
/// он исполняет и что лежит у него на стеке.
///
/// Изнутри процесса .NET так делать нельзя: начнись сборка мусора, пока чужой поток
/// остановлен, — встанет весь процесс. Поэтому замер делает отдельный короткий процесс,
/// тот же exe с ключом <c>--probe-thread=PID:TID:файл</c>: он ничего не знает о библиотеке,
/// не трогает мьютекс и лог, пишет одну строку в файл и выходит. Сторож ждёт его
/// не дольше нескольких секунд.
///
/// Стек читается приблизительно: без отладочных символов берутся значения со стека,
/// похожие на адреса возврата (указывают в исполняемую память сразу после команды
/// вызова). Для вопроса «какой модуль крутится» этого достаточно.
/// </summary>
public static class ThreadProbe
{
#if DEBUG
    private const string Key = "--probe-thread=";
    private const int Samples = 50;
    private const int IntervalMs = 20;
    private const int StackBytes = 4096;
    private const int ChainLength = 14;

    /// <summary>Запущены как помощник (--probe-thread=…)? Тогда делаем замер и возвращаем код выхода.</summary>
    public static int? TryRunAsHelper(string[] args)
    {
        foreach (var arg in args)
        {
            if (!arg.StartsWith(Key, StringComparison.Ordinal)) continue;
            var parts = arg[Key.Length..].Split(':', 3); // в пути файла есть своё двоеточие
            if (parts.Length != 3
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var tid))
                return 2;

            string text;
            try
            {
                text = Sample(pid, tid);
            }
            catch (Exception ex)
            {
                text = "замер не удался: " + ex.GetType().Name + ": " + ex.Message;
            }
            try
            {
                File.WriteAllText(parts[2], text, Encoding.UTF8);
            }
            catch
            {
                return 3;
            }
            return 0;
        }
        return null;
    }

    /// <summary>
    /// Из сторожа: замерить поток своего процесса. null — не вышло (нет прав, не успел,
    /// не 64-бит). Ждёт не дольше <paramref name="timeoutMs"/>, потоков не создаёт.
    /// </summary>
    public static string? Run(int threadId, int timeoutMs = 8000)
    {
        if (!Environment.Is64BitProcess || threadId == 0 || Environment.ProcessPath is not { } exe) return null;
        string? file = null;
        try
        {
            var dir = Path.Combine(PathHelper.BaseDirectory, "logs");
            Directory.CreateDirectory(dir);
            file = Path.Combine(dir, FormattableString.Invariant($"probe-{Environment.ProcessId}.txt"));
            File.Delete(file);

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            psi.ArgumentList.Add(FormattableString.Invariant($"{Key}{Environment.ProcessId}:{threadId}:{file}"));
            using var helper = Process.Start(psi);
            if (helper is null) return null;
            if (!helper.WaitForExit(timeoutMs))
            {
                try { helper.Kill(); } catch { /* уже вышел */ }
                return null;
            }
            var text = File.ReadAllText(file, Encoding.UTF8).Trim();
            return text.Length > 0 ? text : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            try { if (file is not null) File.Delete(file); } catch { /* останется до следующего раза */ }
        }
    }

    // ------------------------------------------------------------------ замер (в процессе-помощнике)

    private readonly record struct Module(long Start, long End, string Name);

    private static string Sample(int pid, int tid)
    {
        if (!Environment.Is64BitProcess) return "замер рассчитан на 64-битный процесс";

        var modules = new List<Module>();
        using (var process = Process.GetProcessById(pid))
        {
            foreach (ProcessModule m in process.Modules)
            {
                try
                {
                    var start = m.BaseAddress.ToInt64();
                    modules.Add(new Module(start, start + m.ModuleMemorySize, m.ModuleName));
                }
                finally { m.Dispose(); }
            }
        }

        var hProcess = OpenProcess(ProcessQueryInformation | ProcessVmRead, false, (uint)pid);
        var hThread = OpenThread(ThreadSuspendResume | ThreadGetContext | ThreadQueryInformation, false, (uint)tid);
        if (hThread == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            if (hProcess != IntPtr.Zero) CloseHandle(hProcess);
            return FormattableString.Invariant($"поток #{tid} открыть не удалось (ошибка {error})");
        }

        // CONTEXT (x64) — 1232 байта с выравниванием на 16.
        var raw = Marshal.AllocHGlobal(ContextSize + 16);
        var context = new IntPtr((raw.ToInt64() + 15) & ~15L);
        var stack = new byte[StackBytes];
        var code = new CodeMap(hProcess, modules);
        var points = new List<long>();
        var chains = new List<long[]>();
        var clock = Stopwatch.StartNew();
        try
        {
            for (var i = 0; i < Samples; i++)
            {
                for (var o = 0; o < ContextSize; o += 8) Marshal.WriteInt64(context, o, 0);
                Marshal.WriteInt32(context, ContextFlagsOffset, ContextControl);

                long rip = 0, rsp = 0;
                var read = 0;
                if (SuspendThread(hThread) == uint.MaxValue) break; // поток завершился
                try
                {
                    if (GetThreadContext(hThread, context))
                    {
                        rip = Marshal.ReadInt64(context, RipOffset);
                        rsp = Marshal.ReadInt64(context, RspOffset);
                        // Стек — пока поток стоит. У вершины стека запрошенный кусок может
                        // не поместиться: пробуем короче.
                        for (var size = StackBytes; size >= 256 && read == 0 && hProcess != IntPtr.Zero; size /= 4)
                            if (ReadProcessMemory(hProcess, new IntPtr(rsp), stack, new IntPtr(size), out var got))
                                read = (int)got.ToInt64();
                    }
                }
                finally
                {
                    ResumeThread(hThread);
                }

                if (rip != 0)
                {
                    points.Add(rip);
                    chains.Add(ReturnAddresses(stack, read, code));
                }
                Thread.Sleep(IntervalMs);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(raw);
            CloseHandle(hThread);
            if (hProcess != IntPtr.Zero) CloseHandle(hProcess);
        }

        return points.Count == 0
            ? "ни одного замера не получилось"
            : Report(points, chains, code, clock.ElapsedMilliseconds);
    }

    /// <summary>Значения со стека, похожие на адреса возврата, сверху вниз.</summary>
    private static long[] ReturnAddresses(byte[] stack, int length, CodeMap code)
    {
        var found = new List<long>(ChainLength);
        for (var o = 0; o + 8 <= length && found.Count < ChainLength; o += 8)
        {
            var value = BitConverter.ToInt64(stack, o);
            if (value < 0x10000 || value > 0x7FFF_FFFF_FFFF) continue;
            if (code.IsReturnAddress(value)) found.Add(value);
        }
        return found.ToArray();
    }

    private static string Report(List<long> points, List<long[]> chains, CodeMap code, long elapsedMs)
    {
        var sb = new StringBuilder();
        sb.Append(FormattableString.Invariant($"{points.Count} замеров за {elapsedMs / 1000.0:0.0} с. Исполняется в:"));
        foreach (var g in points.GroupBy(code.ModuleOf).OrderByDescending(g => g.Count()).Take(5))
            sb.Append(FormattableString.Invariant($" {g.Key} {g.Count() * 100 / points.Count}%;"));

        sb.Append(" частые точки:");
        foreach (var g in points.GroupBy(p => p).OrderByDescending(g => g.Count()).Take(4))
            sb.Append(FormattableString.Invariant($" {code.Describe(g.Key)} ×{g.Count()};"));

        // Самая частая цепочка модулей на стеке — с адресами из первого такого замера.
        var typical = chains
            .Select((chain, index) => (Index: index, Shape: Shape(points[index], chain, code)))
            .GroupBy(x => x.Shape)
            .OrderByDescending(g => g.Count())
            .First();
        var sample = typical.First().Index;
        sb.Append(FormattableString.Invariant($" стек (приблизительно, {typical.Count()} из {chains.Count} замеров): "));
        sb.Append(code.Describe(points[sample]));
        foreach (var address in chains[sample])
            sb.Append(" < ").Append(code.Describe(address));
        if (chains[sample].Length == 0) sb.Append(" < (прочитать стек не удалось)");
        return sb.ToString();
    }

    /// <summary>Цепочка модулей без повторов подряд: «ntdll.dll&lt;KERNELBASE.dll&lt;libGLESv2.dll».</summary>
    private static string Shape(long point, long[] chain, CodeMap code)
    {
        var sb = new StringBuilder(code.ModuleOf(point));
        var last = sb.ToString();
        foreach (var address in chain)
        {
            var module = code.ModuleOf(address);
            if (module == last) continue;
            sb.Append('<').Append(module);
            last = module;
        }
        return sb.ToString();
    }

    /// <summary>Что по этому адресу в чужом процессе: модуль, исполняемая ли память, стоит ли перед ним вызов.</summary>
    private sealed class CodeMap
    {
        private readonly IntPtr _process;
        private readonly List<Module> _modules;
        private readonly List<(long Start, long End, bool Executable)> _regions = new();
        private readonly Dictionary<long, bool> _returns = new();
        private readonly byte[] _before = new byte[8];

        public CodeMap(IntPtr process, List<Module> modules)
        {
            _process = process;
            _modules = modules;
        }

        public string ModuleOf(long address)
        {
            foreach (var m in _modules)
                if (address >= m.Start && address < m.End) return m.Name;
            // Исполняемая память вне модулей — код .NET (JIT и заранее скомпилированный из exe).
            return "[код .NET]";
        }

        public string Describe(long address)
        {
            foreach (var m in _modules)
                if (address >= m.Start && address < m.End)
                    return FormattableString.Invariant($"{m.Name}+0x{address - m.Start:X}");
            return "[код .NET]";
        }

        public bool IsReturnAddress(long address)
        {
            if (_returns.TryGetValue(address, out var known)) return known;
            var result = IsExecutable(address) && FollowsCall(address);
            if (_returns.Count < 20_000) _returns[address] = result;
            return result;
        }

        private bool IsExecutable(long address)
        {
            foreach (var (start, end, executable) in _regions)
                if (address >= start && address < end) return executable;
            if (_process == IntPtr.Zero
                || VirtualQueryEx(_process, new IntPtr(address), out var info, new IntPtr(Marshal.SizeOf<MemoryBasicInformation>())) == IntPtr.Zero)
                return false;
            var regionStart = info.BaseAddress.ToInt64();
            var isCode = info.State == MemCommit && (info.Protect & PageExecuteAny) != 0;
            if (_regions.Count < 4096) _regions.Add((regionStart, regionStart + info.RegionSize.ToInt64(), isCode));
            return isCode;
        }

        /// <summary>Перед адресом возврата стоит команда вызова: E8 rel32 или одна из форм FF /2.</summary>
        private bool FollowsCall(long address)
        {
            if (!ReadProcessMemory(_process, new IntPtr(address - 8), _before, new IntPtr(8), out var got)
                || got.ToInt64() != 8)
                return false;
            // _before[i] — байт по адресу (address - 8 + i).
            return _before[3] == 0xE8                      // call rel32, 5 байт
                   || IsIndirectCall(6, 2) || IsIndirectCall(5, 3) || IsIndirectCall(4, 4)
                   || IsIndirectCall(2, 6) || IsIndirectCall(1, 7);
        }

        /// <summary>FF /2 длиной ровно <paramref name="length"/> байт, начиная с _before[at].</summary>
        private bool IsIndirectCall(int at, int length)
        {
            if (_before[at] != 0xFF) return false;
            var modrm = _before[at + 1];
            if (((modrm >> 3) & 7) != 2) return false;     // поле reg = 2 — это call
            var mod = modrm >> 6;
            var rm = modrm & 7;
            var expected = mod switch
            {
                3 => 2,                                    // call reg
                0 => rm == 4 ? 3 : rm == 5 ? 6 : 2,        // [reg] / [SIB] / [rip+disp32]
                1 => rm == 4 ? 4 : 3,                      // [reg+disp8], с SIB — на байт длиннее
                _ => rm == 4 ? 7 : 6,                      // [reg+disp32]
            };
            return expected == length;
        }
    }

    // ------------------------------------------------------------------ Win32

    private const int ContextSize = 1232;
    private const int ContextFlagsOffset = 0x30;
    private const int RspOffset = 0x98;
    private const int RipOffset = 0xF8;
    private const int ContextControl = 0x0010_0001;     // CONTEXT_AMD64 | CONTEXT_CONTROL

    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ThreadSuspendResume = 0x0002;
    private const uint ThreadGetContext = 0x0008;
    private const uint ThreadQueryInformation = 0x0040;
    private const uint MemCommit = 0x1000;
    private const uint PageExecuteAny = 0x10 | 0x20 | 0x40 | 0x80;

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(uint access, bool inherit, uint threadId);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll")]
    private static extern uint SuspendThread(IntPtr thread);

    [DllImport("kernel32.dll")]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll")]
    private static extern bool GetThreadContext(IntPtr thread, IntPtr context);

    [DllImport("kernel32.dll")]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address, [Out] byte[] buffer, IntPtr size, out IntPtr read);

    [DllImport("kernel32.dll")]
    private static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address, out MemoryBasicInformation info, IntPtr length);
#else
    /// <summary>В Release-сборках диагностика приостановки потоков отключена.</summary>
    public static int? TryRunAsHelper(string[] args) => null;

    /// <summary>В Release-сборках диагностика приостановки потоков отключена.</summary>
    public static string? Run(int threadId, int timeoutMs = 8000) => null;
#endif
}
