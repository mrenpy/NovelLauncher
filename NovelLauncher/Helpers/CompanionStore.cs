using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace NovelLauncher.Helpers;

/// <summary>Файл прохождения, прикреплённый к игре.</summary>
public sealed record GuideFile(string Name, string Path, GuideKind Kind)
{
    public override string ToString() => Name;
}

/// <summary>Избранная переменная игры: путь в привычном виде и его запись для агента (JSON).</summary>
public sealed class VarFavorite
{
    public string Path { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
}

/// <summary>Состояние компаньона для одной игры (Notes\&lt;Id&gt;\state.json).</summary>
public sealed class CompanionState
{
    public string Tab { get; set; } = "Notes";
    public string? Guide { get; set; }
    /// <summary>Имя файла прохождения → номер верхнего видимого абзаца.</summary>
    public Dictionary<string, int> GuidePositions { get; set; } = new();
    public bool FollowChoice { get; set; } = true;
    public bool Spoilers { get; set; }
    public List<VarFavorite> Favorites { get; set; } = new();
}

/// <summary>Положение окна компаньона — общее для всех игр (Notes\companion.json).</summary>
public sealed class CompanionWindowState
{
    public int X { get; set; }
    public int Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public bool HasBounds { get; set; }
    public bool Pinned { get; set; } = true;
}

/// <summary>
/// Данные окна-компаньона: заметки, прохождения и состояние. Всё лежит рядом
/// с exe, как Images и launcher.db: Notes\&lt;Id игры&gt;\notes.md, guides\, state.json.
/// Папка названа по Id, а не по названию: переименование игры ничего не ломает.
/// Запись атомарная (временный файл + замена): сбой питания не оставит полфайла.
/// </summary>
public static class CompanionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string RootDirectory => Path.Combine(PathHelper.BaseDirectory, "Notes");

    public static string DirFor(int gameId) =>
        Path.Combine(RootDirectory, gameId.ToString(CultureInfo.InvariantCulture));

    public static string NotesPath(int gameId) => Path.Combine(DirFor(gameId), "notes.md");
    public static string GuidesDir(int gameId) => Path.Combine(DirFor(gameId), "guides");
    private static string StatePath(int gameId) => Path.Combine(DirFor(gameId), "state.json");
    private static string WindowStatePath => Path.Combine(RootDirectory, "companion.json");

    // ---- заметки

    public static string ReadNotes(int gameId)
    {
        try
        {
            var path = NotesPath(gameId);
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : string.Empty;
        }
        catch (Exception ex)
        {
            AppLog.Write("WRN", "Companion", "Не удалось прочитать заметки", ex);
            return string.Empty;
        }
    }

    /// <summary>Пишет заметки. Пустой текст без файла — ничего не создаёт.</summary>
    public static bool WriteNotes(int gameId, string text)
    {
        try
        {
            var path = NotesPath(gameId);
            if (text.Length == 0 && !File.Exists(path)) return true;
            WriteAtomic(path, text);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("WRN", "Companion", "Не удалось сохранить заметки", ex);
            return false;
        }
    }

    // ---- прохождения

    public static List<GuideFile> ListGuides(int gameId)
    {
        var result = new List<GuideFile>();
        try
        {
            var dir = GuidesDir(gameId);
            if (!Directory.Exists(dir)) return result;
            foreach (var file in Directory.EnumerateFiles(dir).OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase))
                result.Add(new GuideFile(Path.GetFileName(file), file, GuideDocument.KindOf(file)));
        }
        catch (Exception ex)
        {
            AppLog.Write("WRN", "Companion", "Не удалось прочитать список прохождений", ex);
        }
        return result;
    }

    /// <summary>Копирует файл в папку прохождений игры. Возвращает путь копии.</summary>
    public static string AddGuideFile(int gameId, string sourcePath)
    {
        var dir = GuidesDir(gameId);
        Directory.CreateDirectory(dir);
        var target = UniquePath(dir, Path.GetFileName(sourcePath));
        File.Copy(sourcePath, target);
        return target;
    }

    /// <summary>Сохраняет вставленный текст как прохождение. Возвращает путь файла.</summary>
    public static string AddGuideText(int gameId, string title, string text)
    {
        var dir = GuidesDir(gameId);
        Directory.CreateDirectory(dir);
        var name = ScreenshotService.SanitizeFileName(string.IsNullOrWhiteSpace(title) ? "Прохождение" : title.Trim());
        if (name.Length > 60) name = name[..60].TrimEnd();
        var target = UniquePath(dir, name + ".txt");
        WriteAtomic(target, text);
        return target;
    }

    public static void RemoveGuide(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.GetFullPath(path);
            var guidesDir = Path.GetDirectoryName(full);
            var gameDir = guidesDir is not null ? Path.GetDirectoryName(guidesDir) : null;
            var notesDir = gameDir is not null ? Path.GetDirectoryName(gameDir) : null;
            var expectedRoot = Path.GetFullPath(RootDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var actualRoot = notesDir?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (guidesDir is null
                || !string.Equals(Path.GetFileName(guidesDir), "guides", StringComparison.OrdinalIgnoreCase)
                || !string.Equals(actualRoot, expectedRoot, StringComparison.OrdinalIgnoreCase)
                || !PathHelper.IsPathInsideDirectory(full, guidesDir))
            {
                AppLog.Write("WRN", "Companion", $"Отклонён небезопасный путь удаления прохождения: {path}", null);
                return;
            }

            if (File.Exists(full)) File.Delete(full);
        }
        catch (Exception ex) { AppLog.Write("WRN", "Companion", "Не удалось удалить прохождение", ex); }
    }

    private static string UniquePath(string dir, string fileName)
    {
        var name = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var candidate = Path.Combine(dir, fileName);
        for (var i = 2; File.Exists(candidate); i++)
            candidate = Path.Combine(dir, $"{name} ({i}){ext}");
        return candidate;
    }

    // ---- состояние

    public static CompanionState LoadState(int gameId) =>
        ReadJson<CompanionState>(StatePath(gameId)) ?? new CompanionState();

    public static void SaveState(int gameId, CompanionState state)
    {
        // Не заводим папку игры ради одних настроек по умолчанию.
        if (!Directory.Exists(DirFor(gameId)) && IsDefault(state)) return;
        WriteJson(StatePath(gameId), state);
    }

    private static bool IsDefault(CompanionState s) =>
        s.Guide is null && s.GuidePositions.Count == 0 && s.Favorites.Count == 0
        && !s.Spoilers && s.FollowChoice && s.Tab == "Notes";

    public static CompanionWindowState LoadWindowState() =>
        ReadJson<CompanionWindowState>(WindowStatePath) ?? new CompanionWindowState();

    public static void SaveWindowState(CompanionWindowState state) => WriteJson(WindowStatePath, state);

    /// <summary>Есть ли у игры заметки или прохождения (для вопроса при удалении игры).</summary>
    public static bool HasData(int gameId)
    {
        try
        {
            var notes = NotesPath(gameId);
            if (File.Exists(notes) && new FileInfo(notes).Length > 0) return true;
            var guides = GuidesDir(gameId);
            return Directory.Exists(guides) && Directory.EnumerateFiles(guides).Any();
        }
        catch { return false; }
    }

    /// <summary>Удаляет всё, что компаньон хранил для игры.</summary>
    public static void Delete(int gameId)
    {
        try
        {
            var dir = DirFor(gameId);
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex)
        {
            AppLog.Write("WRN", "Companion", "Не удалось удалить заметки игры", ex);
        }
    }

    private static T? ReadJson<T>(string path) where T : class
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path, Encoding.UTF8)) : null;
        }
        catch
        {
            return null; // испорченный файл состояния — начинаем с настроек по умолчанию
        }
    }

    private static void WriteJson<T>(string path, T value)
    {
        try { WriteAtomic(path, JsonSerializer.Serialize(value, JsonOptions)); }
        catch (Exception ex) { AppLog.Write("WRN", "Companion", "Не удалось сохранить состояние компаньона", ex); }
    }

    private static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(tmp, path, overwrite: true);
    }
}
