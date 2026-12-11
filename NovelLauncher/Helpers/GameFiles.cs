using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NovelLauncher.Models;

namespace NovelLauncher.Helpers;

/// <summary>
/// Файлы игры на диске: какие папки занимает игра, можно ли удалить их целиком
/// и само удаление. Запись об игре в базе (время, оценка, заметки, прохождения,
/// скриншоты) эти методы не трогают.
/// </summary>
public static class GameFiles
{
    /// <summary>Сколько в папках файлов и байтов. Complete = false — счёт оборван по времени.</summary>
    public readonly record struct Measure(long Files, long Bytes, bool Complete);

    public enum DeleteResult
    {
        /// <summary>Папки больше нет.</summary>
        Deleted,
        /// <summary>Пользователь отказался в окне Windows (папка не помещается в корзину).</summary>
        Cancelled,
        /// <summary>Удалить не вышло — папка (или её часть) осталась.</summary>
        Failed,
    }

    /// <summary>
    /// Папки, в которых лежит игра: папка основного пути и папки вариантов запуска,
    /// лежащие не в ней. Только существующие и без вложенных друг в друга.
    /// </summary>
    public static List<string> Folders(Game game)
    {
        var dirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        Add(dirs, game, game.PrimaryPath);
        foreach (var target in game.LaunchTargets)
            Add(dirs, game, target.Path);
        return dirs
            .Where(d => !dirs.Any(o => !Same(o, d) && IsInside(d, o)))
            .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Папка игры по пути варианта: папка проекта Ren'Py и корневая папка сезонов —
    /// она сама, для .exe — папка, где он лежит (как в «Открыть папку»).
    /// </summary>
    private static void Add(HashSet<string> dirs, Game game, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        string? dir = null;
        try
        {
            var full = Path.GetFullPath(PathHelper.ToAbsolute(path));
            if (Directory.Exists(full)) dir = full;
            else if (game.EngineType != EngineType.RenPy_SDK && File.Exists(full))
                dir = Path.GetDirectoryName(full);
        }
        catch
        {
            // Путь с недопустимыми символами — такой папки нет.
        }
        if (!string.IsNullOrEmpty(dir)) dirs.Add(Trim(dir));
    }

    /// <summary>
    /// Почему папку нельзя удалять целиком — готовая фраза для окна с отказом;
    /// null — можно. Отсекается то, что по ошибке унесло бы чужие файлы: корень диска,
    /// системные и личные папки, папка самого лаунчера, папка с другими играми библиотеки
    /// и общая папка, где .exe игры лежит рядом с папками других программ.
    /// </summary>
    public static string? WhyNotDeletable(string folder, Game game, IEnumerable<Game> library)
    {
        try
        {
            folder = Trim(Path.GetFullPath(folder));
        }
        catch
        {
            return "Путь к папке не удалось разобрать.";
        }

        // Проверяем саму папку и её реальную цель, если папка или её предок — символическая ссылка / junction.
        var pathsToValidate = new List<string> { folder };
        if (!TryCollectLinkTargets(folder, pathsToValidate))
            return "Не удалось безопасно разрешить ссылку на папку — удалять целиком небезопасно.";

        var protectedFolders = ProtectedFolders();
        var libraryList = library as ICollection<Game> ?? library.ToList();
        foreach (var candidate in pathsToValidate)
        {
            var root = Path.GetPathRoot(candidate);
            if (string.IsNullOrEmpty(root) || Same(Trim(root), candidate))
                return "Это корень диска.";
            if (SameOrInside(PathHelper.BaseDirectory, candidate))
                return "В этой папке лежит сам лаунчер с библиотекой.";
            if (protectedFolders.Any(special => SameOrInside(special, candidate)))
                return "Это системная или личная папка — в ней лежит не только игра.";

            var others = libraryList
                .Where(g => g.Id != game.Id && PathsOf(g).Any(p => SameOrInside(p, candidate)))
                .Select(g => $"«{g.Title}»")
                .ToList();
            if (others.Count > 0)
                return "В этой папке лежат и другие игры из библиотеки: "
                       + string.Join(", ", others.Take(3)) + (others.Count > 3 ? " и ещё " + (others.Count - 3) : string.Empty) + ".";
        }

        // Папку, которую выбрали как папку игры (проект Ren'Py, корень сезонов), считаем
        // игрой целиком. А папка, где лежит .exe, бывает общей: «D:\Games\game.exe» рядом
        // с папками других игр, которых в библиотеке нет.
        var own = PathsOf(game);
        if (!own.Any(p => Same(p, folder)))
        {
            var foreign = ForeignPrograms(folder, own);
            if (foreign.Count > 0)
                return "Похоже, это общая папка, а не папка одной игры. В ней есть папки с другими программами: "
                       + string.Join(", ", foreign.Take(3)) + (foreign.Count > 3 ? " и другие" : string.Empty) + ".";
        }
        return null;
    }

    /// <summary>
    /// Проверяет ReparsePoint у папки и её предков; добавляет реальные целевые пути
    /// в <paramref name="targets"/>. Возвращает false, если ссылку не удалось безопасно разрешить.
    /// </summary>
    private static bool TryCollectLinkTargets(string folder, List<string> targets)
    {
        try
        {
            var current = folder;
            var tail = string.Empty;
            var depth = 0;
            while (!string.IsNullOrEmpty(current) && depth++ < 64)
            {
                if (Directory.Exists(current)
                    && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    var linkTarget = Directory.ResolveLinkTarget(current, returnFinalTarget: true);
                    if (linkTarget is not null)
                    {
                        var resolvedBase = Trim(Path.GetFullPath(linkTarget.FullName));
                        var resolvedFull = string.IsNullOrEmpty(tail)
                            ? resolvedBase
                            : Trim(Path.GetFullPath(Path.Combine(resolvedBase, tail)));
                        if (!targets.Any(t => Same(t, resolvedFull)))
                            targets.Add(resolvedFull);
                    }
                }

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || Same(parent, current)) break;
                var name = Path.GetFileName(current);
                tail = string.IsNullOrEmpty(tail) ? name : Path.Combine(name, tail);
                current = parent;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Вложенные папки, в которых .exe — обычное дело для одной игры (движок, библиотеки, установщики).</summary>
    private static readonly HashSet<string> EngineFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "lib", "renpy", "bin", "engine", "resources", "locales", "swiftshader", "plugins", "tools", "support",
        "redist", "_redist", "redists", "commonredist", "_commonredist", "directx", "vcredist", "dotnet",
        "prerequisites", "launcher", "updater",
    };

    /// <summary>
    /// Вложенные папки (первого уровня) со своими .exe, не относящиеся к этой игре, —
    /// признак общей папки. Не больше четырёх имён: дальше считать незачем.
    /// </summary>
    private static List<string> ForeignPrograms(string folder, List<string> ownPaths)
    {
        var found = new List<string>();
        try
        {
            foreach (var sub in Directory.EnumerateDirectories(folder))
            {
                var name = Path.GetFileName(sub);
                if (EngineFolders.Contains(name)) continue;
                if (ownPaths.Any(p => SameOrInside(p, sub))) continue;   // вариант запуска этой же игры
                try
                {
                    if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                    if (!Directory.EnumerateFiles(sub, "*.exe").Any()) continue;
                }
                catch
                {
                    continue;   // папка закрыта для чтения — судить по ней не можем
                }
                found.Add(name);
                if (found.Count == 4) break;
            }
        }
        catch
        {
            // Папку не удалось прочитать — удаление всё равно спросит подтверждение.
        }
        return found;
    }

    /// <summary>Все пути игры (основной и варианты), абсолютные; существование не проверяется.</summary>
    private static List<string> PathsOf(Game game)
    {
        var result = new List<string>();
        foreach (var path in game.LaunchTargets.Select(t => t.Path).Prepend(game.PrimaryPath))
        {
            if (string.IsNullOrWhiteSpace(path)) continue;
            try
            {
                result.Add(Trim(Path.GetFullPath(PathHelper.ToAbsolute(path))));
            }
            catch
            {
                // Битый путь ничего не занимает.
            }
        }
        return result;
    }

    /// <summary>Папки, которые (и всё, что выше них) удалять нельзя ни при каких путях игры.</summary>
    private static List<string> ProtectedFolders()
    {
        var list = new List<string>();
        foreach (var special in new[]
                 {
                     Environment.SpecialFolder.Windows, Environment.SpecialFolder.System,
                     Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86,
                     Environment.SpecialFolder.CommonProgramFiles, Environment.SpecialFolder.CommonApplicationData,
                     Environment.SpecialFolder.UserProfile, Environment.SpecialFolder.DesktopDirectory,
                     Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures,
                     Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.MyVideos,
                     Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData,
                     Environment.SpecialFolder.CommonDesktopDirectory, Environment.SpecialFolder.CommonDocuments,
                 })
        {
            var path = Environment.GetFolderPath(special);
            if (!string.IsNullOrEmpty(path)) list.Add(Trim(path));
        }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(profile))
            list.Add(Path.Combine(profile, "Downloads"));
        return list;
    }

    /// <summary>
    /// Считает файлы и их размер, но не дольше <paramref name="budget"/>: на большой
    /// папке с медленного диска окно подтверждения не должно ждать минуту.
    /// </summary>
    public static Measure Size(IEnumerable<string> folders, TimeSpan budget)
    {
        long files = 0, bytes = 0;
        var watch = Stopwatch.StartNew();
        // Скрытые и системные файлы тоже считаем; в ссылки на другие папки не заходим.
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (var folder in folders)
        {
            try
            {
                foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*", options))
                {
                    files++;
                    try { bytes += file.Length; }
                    catch { /* файл исчез между перечислением и чтением */ }
                    if ((files & 127) == 0 && watch.Elapsed > budget)
                        return new Measure(files, bytes, false);
                }
            }
            catch
            {
                // Папка пропала или недоступна — считаем остальное.
            }
        }
        return new Measure(files, bytes, true);
    }

    /// <summary>«1 240 файлов, 3,2 ГБ» / «больше 12 ГБ, файлов больше 50 000» / «папка пуста».</summary>
    public static string Describe(Measure measure)
    {
        if (measure.Files == 0 && measure.Complete) return "папка пуста";
        var size = PathHelper.FormatSize(measure.Bytes);
        return measure.Complete
            ? $"{measure.Files:N0} {Plural(measure.Files, "файл", "файла", "файлов")}, {size}"
            : $"больше {size}, файлов больше {measure.Files:N0}";
    }

    private static string Plural(long n, string one, string few, string many)
    {
        var d = n % 100;
        if (d is >= 11 and <= 14) return many;
        return (n % 10) switch { 1 => one, 2 or 3 or 4 => few, _ => many };
    }

    /// <summary>
    /// Удаляет папку средствами оболочки Windows: в корзину либо сразу. Если папка
    /// в корзину не помещается, Windows сама спросит, удалять ли её насовсем
    /// (окно поверх <paramref name="owner"/>). Работает в отдельном потоке:
    /// большая папка удаляется не мгновенно.
    /// </summary>
    public static Task<DeleteResult> DeleteAsync(string folder, bool permanently, IntPtr owner)
    {
        var done = new TaskCompletionSource<DeleteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(OperatingSystem.IsWindows()
                    ? Delete(folder, permanently, owner)
                    : DeleteResult.Failed);
            }
            catch (Exception ex)
            {
                AppLog.Info($"Удаление папки «{folder}» не удалось: {ex.Message}");
                done.SetResult(DeleteResult.Failed);
            }
        })
        {
            IsBackground = true,
            Name = "Game files delete",
        };
        if (OperatingSystem.IsWindows()) thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static DeleteResult Delete(string folder, bool permanently, IntPtr owner)
    {
        if (!Directory.Exists(folder)) return DeleteResult.Deleted;

        var flags = FofSilent | FofNoConfirmation | FofNoErrorUi;
        // FOF_WANTNUKEWARNING: «в корзину» не превращается молча в «насовсем».
        if (!permanently) flags |= FofAllowUndo | FofWantNukeWarning;
        var op = new SHFILEOPSTRUCT
        {
            hwnd = owner,
            wFunc = FoDelete,
            pFrom = folder + "\0\0",   // список путей: каждый с нулём, в конце ещё один
            fFlags = (ushort)flags,
        };
        var code = SHFileOperationW(ref op);
        if (!Directory.Exists(folder)) return DeleteResult.Deleted;
        // 0x4C7 (ERROR_CANCELLED) и 0x75 (DE_OPCANCELLED) — отказ пользователя.
        if (op.fAnyOperationsAborted || code is 0x4C7 or 0x75) return DeleteResult.Cancelled;
        AppLog.Info($"Удаление папки «{folder}»: оболочка вернула код 0x{code:X}, папка осталась.");
        return DeleteResult.Failed;
    }

    /// <summary>path лежит внутри folder (и не совпадает с ней).</summary>
    public static bool IsInside(string path, string folder)
    {
        var prefix = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;
        return path.Length > prefix.Length && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool SameOrInside(string path, string folder) => Same(path, folder) || IsInside(path, folder);

    /// <summary>Без завершающего разделителя («D:\Games\»), кроме корня диска («D:\»).</summary>
    private static string Trim(string path) => Path.TrimEndingDirectorySeparator(path);

    private const uint FoDelete = 3;
    private const int FofSilent = 0x0004;
    private const int FofNoConfirmation = 0x0010;
    private const int FofAllowUndo = 0x0040;
    private const int FofNoErrorUi = 0x0400;
    private const int FofWantNukeWarning = 0x4000;

    // Раскладка для x64 (на x86 структура упакована по 1 байту, лаунчер — только x64).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        [MarshalAs(UnmanagedType.LPWStr)] public string pFrom;
        [MarshalAs(UnmanagedType.LPWStr)] public string? pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT lpFileOp);
}
