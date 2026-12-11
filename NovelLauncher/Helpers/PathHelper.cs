using System;
using System.IO;

namespace NovelLauncher.Helpers;

/// <summary>
/// Portable-режим: всё хранится в папке приложения.
/// Пути к играм в БД — относительные (Games\MyNovel\game.exe),
/// чтобы лаунчер переживал перенос папки на другой диск.
/// </summary>
public static class PathHelper
{
    /// <summary>Корень приложения (папка с .exe / .dll).</summary>
    public static string BaseDirectory { get; } =
        AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Папка для обложек и фонов. В БД хранится только имя файла.</summary>
    public static string ImagesDirectory => Path.Combine(BaseDirectory, "Images");

    /// <summary>Путь к файлу БД в корне приложения.</summary>
    public static string DatabasePath => Path.Combine(BaseDirectory, "launcher.db");

    public static void EnsureDirectories() => Directory.CreateDirectory(ImagesDirectory);

    /// <summary>
    /// Абсолютный путь -> относительный (для сохранения в БД).
    /// Если путь не внутри папки приложения, вернёт путь с ".." либо абсолютный
    /// (при другой букве диска).
    /// </summary>
    public static string ToRelative(string? absolutePath)
    {
        if (string.IsNullOrWhiteSpace(absolutePath)) return string.Empty;
        return Path.GetRelativePath(BaseDirectory, Path.GetFullPath(absolutePath));
    }

    /// <summary>
    /// Относительный путь из БД -> абсолютный (для запуска и отображения).
    /// Абсолютные пути возвращаются как есть.
    /// </summary>
    public static string ToAbsolute(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        if (Path.IsPathFullyQualified(path)) return path;
        return Path.GetFullPath(Path.Combine(BaseDirectory, path));
    }

    /// <summary>
    /// Копирует выбранную картинку в Images\ под уникальным именем
    /// и возвращает имя файла для сохранения в БД.
    /// </summary>
    public static string CopyImageToStore(string absolutePath)
    {
        EnsureDirectories();
        var fileName = $"{Guid.NewGuid():N}{Path.GetExtension(absolutePath)}";
        File.Copy(absolutePath, Path.Combine(ImagesDirectory, fileName));
        return fileName;
    }

    /// <summary>
    /// Проверяет, что нормализованный путь <paramref name="path"/> лежит строго внутри
    /// каталога <paramref name="directory"/> (защита от Path Traversal вида ..\ ).
    /// </summary>
    public static bool IsPathInsideDirectory(string? path, string? directory)
    {
        if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(directory)) return false;
        try
        {
            var root = Path.GetFullPath(directory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(path);
            return full.Length > root.Length
                && full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Удаляет картинку из Images\ по имени файла.
    /// Абсолютные/внешние пути и попытки выхода за пределы Images\ не трогает.
    /// </summary>
    public static void DeleteImageFile(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || Path.IsPathFullyQualified(fileName)) return;
        try
        {
            var candidate = Path.GetFullPath(Path.Combine(ImagesDirectory, fileName));
            if (!IsPathInsideDirectory(candidate, ImagesDirectory)) return;
            if (File.Exists(candidate)) File.Delete(candidate);
        }
        catch { /* файл мог быть удалён вручную */ }
    }

    /// <summary>Байты -> читаемый размер: "12.4 ГБ" / "350 МБ" / "820 КБ" / "512 Б".</summary>
    public static string FormatSize(long bytes) => bytes switch
    {
        >= 1L << 30 => $"{bytes / (double)(1L << 30):0.#} ГБ",
        >= 1L << 20 => $"{bytes / (double)(1L << 20):0} МБ",
        >= 1L << 10 => $"{bytes / (double)(1L << 10):0} КБ",
        _ => $"{bytes} Б"
    };

    /// <summary>
    /// Удаляет временный файл, скачанный нами (префикс nl_ в %TEMP%).
    /// Чужие файлы не трогает.
    /// </summary>
    public static void DeleteIfTempDownload(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            var full = Path.GetFullPath(path);
            if (IsPathInsideDirectory(full, Path.GetTempPath())
                && Path.GetFileName(full).StartsWith("nl_", StringComparison.Ordinal))
            {
                if (File.Exists(full)) File.Delete(full);
            }
        }
        catch { /* мусор в temp — не критично */ }
    }
}
