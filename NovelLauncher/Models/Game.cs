using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using NovelLauncher.Helpers;

namespace NovelLauncher.Models;

public class Game
{
    public int Id { get; set; }

    public string Title { get; set; } = string.Empty;

    public string Description { get; set; } = string.Empty;

    /// <summary>Путь к вертикальной обложке (иконка в списке / карточка).</summary>
    public string CoverPath { get; set; } = string.Empty;

    /// <summary>Путь к широкому арту для фона главного окна.</summary>
    public string BackgroundPath { get; set; } = string.Empty;

    /// <summary>Путь к карточке 9:10 — плитки в блоке «Похожие игры».</summary>
    public string CardPath { get; set; } = string.Empty;

    /// <summary>Карточка для плиток, запасной вариант — обложка. Не колонка БД.</summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string EffectiveCardPath =>
        !string.IsNullOrWhiteSpace(CardPath) ? CardPath : CoverPath;

    public string Author { get; set; } = string.Empty;

    /// <summary>Жанры через запятую: "point and click, visual novel".</summary>
    public string Genres { get; set; } = string.Empty;

    /// <summary>Версия игры, например "1.2.3" или "Final".</summary>
    public string Version { get; set; } = string.Empty;

    /// <summary>Стадия разработки игры (по умолчанию — завершённый продукт).</summary>
    public DevStatus DevStatus { get; set; } = DevStatus.Finished;

    /// <summary>Личная оценка: понравилась / нейтрально / не зашло. None — не выставлена.</summary>
    public UserRating Rating { get; set; } = UserRating.None;

    /// <summary>Размер файлов игры в байтах. Считается вручную из редактора, 0 = не вычислено.</summary>
    public long SizeBytes { get; set; }

    /// <summary>Дополнительные варианты запуска (сезоны/эпизоды).</summary>
    public ICollection<LaunchTarget> LaunchTargets { get; set; } = new List<LaunchTarget>();

    /// <summary>
    /// Есть ли файлы игры на диске. Не колонка БД — проверяется
    /// при загрузке библиотеки и после сохранения в редакторе.
    /// </summary>
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool IsInstalled { get; set; }

    /// <summary>«Основной» путь: exe, папка игры или корневая папка сезонов — по движку.</summary>
    public string PrimaryPath =>
        EngineType == EngineType.RenPy_SDK ? GameFolderPath : ExecutablePath;

    /// <summary>
    /// Запускабелен ли вариант: существующий .exe для обычных движков,
    /// папка с game/ внутри для RenPy_SDK.
    /// </summary>
    public bool TargetExists(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var abs = PathHelper.ToAbsolute(path);
        return EngineType == EngineType.RenPy_SDK
            ? Directory.Exists(Path.Combine(abs, "game"))
            : File.Exists(abs);
    }

    /// <summary>
    /// Основной путь существует, но не запускаем — это корневая папка,
    /// внутри которой лежат сезоны (или просто файлы игры).
    /// </summary>
    public bool PrimaryIsContainer =>
        !string.IsNullOrWhiteSpace(PrimaryPath)
        && Directory.Exists(PathHelper.ToAbsolute(PrimaryPath))
        && !TargetExists(PrimaryPath);

    /// <summary>Пересчитывает IsInstalled: жив вариант запуска или корневая папка.</summary>
    public void RefreshInstalled() =>
        IsInstalled = TargetExists(PrimaryPath)
                      || PrimaryIsContainer
                      || LaunchTargets.Any(t => TargetExists(t.Path));

    public EngineType EngineType { get; set; } = EngineType.Other;

    /// <summary>Путь к .exe для Unity, RPGM, RenPy_Bundled, Other.</summary>
    public string ExecutablePath { get; set; } = string.Empty;

    /// <summary>
    /// Только для RenPy_SDK: папка проекта, внутри которой лежит папка "game".
    /// Передаётся аргументом в renpy.exe.
    /// </summary>
    public string GameFolderPath { get; set; } = string.Empty;

    public GameStatus Status { get; set; } = GameStatus.NotStarted;

    public int PlayTimeSeconds { get; set; }

    public DateTime? LastPlayed { get; set; }

    /// <summary>Когда игра добавлена в библиотеку (для сортировки «сначала новые»).</summary>
    public DateTime? AddedAt { get; set; }

    public ICollection<Tag> Tags { get; set; } = new List<Tag>();
}
