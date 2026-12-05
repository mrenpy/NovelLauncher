using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using NovelLauncher.Converters;
using NovelLauncher.Helpers;
using NovelLauncher.Models;

namespace NovelLauncher.ViewModels;

/// <summary>Карточка в hero-ряду: иконка + подпись + значение.</summary>
public sealed class HeroCard
{
    public required Geometry Icon { get; init; }
    public required string Label { get; init; }
    public required string Value { get; init; }
}

/// <summary>Строка игр / тегов: подпись, прогресс-бар, часы.</summary>
public sealed class BarRow
{
    public required string Title { get; init; }
    public string? CoverPath { get; init; }
    public required string TimeText { get; init; }
    public required double BarWidth { get; init; }
    public required string BarColor { get; init; }
    /// <summary>Позиция в рейтинге (1-based); 0 — без номера.</summary>
    public int Rank { get; init; }
    /// <summary>Игра для строк топа игр; null у строк тегов.</summary>
    public Game? Game { get; init; }
}

/// <summary>Сегмент полосы распределения.</summary>
public sealed class StatusSegment
{
    public required string Color { get; init; }
    public required double Width { get; init; }
}

/// <summary>Строка легенды: цветной квадрат + «Подпись — N (P%)».</summary>
public sealed class LegendRow
{
    public required string Color { get; init; }
    public required string Label { get; init; }
    public required string Detail { get; init; }
}

/// <summary>
/// Все числа вычисляются один раз в конструкторе по снапшоту списка игр —
/// окно статичное, живого обновления не требуется.
/// </summary>
public sealed class StatisticsViewModel : ObservableObject
{
    private const double BarTrack = 294;      // px — трек бара тегов (ячейка 410 − ранг 28 − 12 − 16 − время 60)
    private const double GameTrack = 274;     // px — трек бара игр (ячейка 410 − обложка 48 − 12 − 16 − время 60)
    // px — полоса в карточке: (852 − 2·14)/3 − padding 2·16 − border 2·1 = 240.7 → 240.
    // Больше нельзя: карточка шире своей колонки раздвигает всю строку на пиксель.
    private const double StatusTrack = 240;
    private const int TagTopCount = 10;       // тегов до кнопки «Показать все»

    public List<HeroCard> HeroCards { get; }
    public List<BarRow> TopGames { get; }
    public bool HasTopGames => TopGames.Count > 0;
    public List<BarRow> AllTags { get; }
    public bool HasAllTags => AllTags.Count > 0;

    /// <summary>Развёрнут ли список тегов за топ-10.</summary>
    private bool _showAllTags;
    public bool ShowAllTags
    {
        get => _showAllTags;
        private set
        {
            if (!SetProperty(ref _showAllTags, value)) return;
            OnPropertyChanged(nameof(VisibleTags));
            OnPropertyChanged(nameof(ShowTagsButtonText));
        }
    }

    /// <summary>Топ-10 или все теги в зависимости от ShowAllTags.</summary>
    public IEnumerable<BarRow> VisibleTags =>
        ShowAllTags ? AllTags : AllTags.Take(TagTopCount);

    public int HiddenTagCount => Math.Max(0, AllTags.Count - TagTopCount);
    public bool HasHiddenTags => HiddenTagCount > 0;
    public string ShowTagsButtonText =>
        ShowAllTags ? "Свернуть" : $"Показать все · ещё {HiddenTagCount}";

    public void ToggleTags() => ShowAllTags = !ShowAllTags;

    /// <summary>Развёрнут ли список игр за топ-10.</summary>
    private bool _showAllGames;
    public bool ShowAllGames
    {
        get => _showAllGames;
        private set
        {
            if (!SetProperty(ref _showAllGames, value)) return;
            OnPropertyChanged(nameof(VisibleTopGames));
            OnPropertyChanged(nameof(ShowGamesButtonText));
        }
    }

    /// <summary>Топ-10 или все игры со временем в зависимости от ShowAllGames.</summary>
    public IEnumerable<BarRow> VisibleTopGames =>
        ShowAllGames ? TopGames : TopGames.Take(TagTopCount);

    public int HiddenGameCount => Math.Max(0, TopGames.Count - TagTopCount);
    public bool HasHiddenGames => HiddenGameCount > 0;
    public string ShowGamesButtonText =>
        ShowAllGames ? "Свернуть" : $"Показать все · ещё {HiddenGameCount}";

    public void ToggleGames() => ShowAllGames = !ShowAllGames;
    public List<StatusSegment> StatusSegments { get; }
    public List<LegendRow> StatusLegend { get; }
    public List<StatusSegment> EngineSegments { get; }
    public List<LegendRow> EngineLegend { get; }
    public List<StatusSegment> DevSegments { get; }
    public List<LegendRow> DevLegend { get; }

    private static readonly (GameStatus Status, string Label, string Color)[] StatusMeta =
    {
        (GameStatus.Completed, "Пройдено", "#5E9E2F"),
        (GameStatus.Playing, "Играю", "#E0A33A"),
        (GameStatus.NotStarted, "Не начато", "#6E7A86"),
        (GameStatus.Dropped, "Брошено", "#A33B3B"),
    };

    private static readonly (DevStatus Status, string Label, string Color)[] DevMeta =
    {
        (DevStatus.Finished, "Завершена", "#5E9E2F"),
        (DevStatus.InDevelopment, "В разработке", "#E0A33A"),
        (DevStatus.Abandoned, "Заброшена", "#A33B3B"),
    };

    private static readonly Dictionary<EngineType, (string Label, string Color)> EngineMeta = new()
    {
        // Подписи — те же, что в главном окне и редакторе.
        [EngineType.RenPy_SDK] = (EngineTextConverter.ToText(EngineType.RenPy_SDK), "#E0457F"),
        [EngineType.Unity] = (EngineTextConverter.ToText(EngineType.Unity), "#4C8BF5"),
        [EngineType.RPGM] = (EngineTextConverter.ToText(EngineType.RPGM), "#9B59B6"),
        [EngineType.RenPy_Bundled] = (EngineTextConverter.ToText(EngineType.RenPy_Bundled), "#E0457F"),
        [EngineType.Other] = (EngineTextConverter.ToText(EngineType.Other), "#7F8C8D"),
    };

    /// <summary>Сегментная полоса + легенда для произвольной разбивки.
    /// Ширины нормализуются так, чтобы сумма сегментов ровно равнялась
    /// StatusTrack — иначе справа «просвечивает» серый трек.</summary>
    private static void FillDistribution(
        IEnumerable<(string Label, string Color, int Count)> rows,
        int total, List<StatusSegment> segments, List<LegendRow> legend)
    {
        var data = rows.Where(r => r.Count > 0).ToList();
        // Целые пиксели (иначе округление раскладки растягивает сумму за трек и
        // хвост обрезается); минимум 5 — после 2-px зазора остаётся 3 px цвета.
        var widths = data.Select(r => Math.Max(5, Math.Floor(r.Count / (double)total * StatusTrack))).ToList();
        var diff = StatusTrack - widths.Sum();
        if (widths.Count > 0) widths[widths.IndexOf(widths.Max())] += diff;

        for (var i = 0; i < data.Count; i++)
        {
            segments.Add(new StatusSegment { Color = data[i].Color, Width = widths[i] });
            legend.Add(new LegendRow
            {
                Color = data[i].Color,
                Label = data[i].Label,
                Detail = $"{data[i].Count} · {Pct(data[i].Count, total)}",
            });
        }
    }

    /// <summary>Клик по строке игры — навигация к ней в главном окне.</summary>
    public Action<Game>? NavigateToGame { get; set; }

    /// <summary>Клик по строке тега — включить фильтр по имени тега.</summary>
    public Action<string>? NavigateToTag { get; set; }

    /// <summary>Роутинг клика по BarRow: игра или тег.</summary>
    public void OnRowClicked(BarRow row)
    {
        if (row.Game is { } g) NavigateToGame?.Invoke(g);
        else NavigateToTag?.Invoke(row.Title);
    }

    public StatisticsViewModel(IReadOnlyList<Game> games)
    {
        var total = games.Count;
        var completed = games.Count(g => g.Status == GameStatus.Completed);
        var totalSeconds = games.Sum(g => g.PlayTimeSeconds);
        var totalHours = totalSeconds / 3600.0;

        HeroCards =
        [
            new HeroCard { Icon = IconPack.Apps, Label = "Всего игр", Value = total.ToString() },
            new HeroCard
            {
                Icon = IconPack.Check, Label = "Пройдено",
                Value = $"{completed}  ·  {Pct(completed, total)}"
            },
            new HeroCard { Icon = IconPack.Clock, Label = "Всего часов", Value = Hours(totalHours) },
        ];

        // --- Игры по времени (топ-10 видны, остальные за кнопкой) ---
        var topGames = games
            .Where(g => g.PlayTimeSeconds > 0)
            .OrderByDescending(g => g.PlayTimeSeconds)
            .ToList();
        var maxGameTime = topGames.Count > 0 ? topGames[0].PlayTimeSeconds : 1;
        TopGames = topGames.Select(g => new BarRow
        {
            Game = g,
            Title = g.Title,
            CoverPath = g.CoverPath,
            TimeText = Hours(g.PlayTimeSeconds / 3600.0),
            BarWidth = Math.Max(4, g.PlayTimeSeconds / (double)maxGameTime * GameTrack),
            BarColor = "#7B55D9",
        }).ToList();

        // --- Полоса статусов + легенда ---
        StatusSegments = [];
        StatusLegend = [];
        FillDistribution(
            StatusMeta.Select(m => (m.Label, m.Color,
                games.Count(g => g.Status == m.Status))),
            total, StatusSegments, StatusLegend);

        // --- Полоса движков + легенда ---
        var engineCounts = games
            .GroupBy(g => EngineTextConverter.Normalize(g.EngineType))
            .ToDictionary(g => g.Key, g => g.Count());
        EngineSegments = [];
        EngineLegend = [];
        FillDistribution(
            EngineMeta
                .Where(kv => engineCounts.ContainsKey(kv.Key))
                .OrderByDescending(kv => engineCounts[kv.Key])
                .Select(kv => (kv.Value.Label, kv.Value.Color, engineCounts[kv.Key])),
            total, EngineSegments, EngineLegend);

        // --- Полоса статусов разработки + легенда ---
        DevSegments = [];
        DevLegend = [];
        FillDistribution(
            DevMeta.Select(m => (m.Label, m.Color,
                games.Count(g => g.DevStatus == m.Status))),
            total, DevSegments, DevLegend);

        // --- Все теги по суммарному времени (не только топ-10) ---
        var allTags = games
            .SelectMany(g => g.Tags.Select(t => (t.Name, g.PlayTimeSeconds)))
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { Name = g.Key, Seconds = g.Sum(x => x.PlayTimeSeconds) })
            .OrderByDescending(x => x.Seconds)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var maxTagTime = allTags.Count > 0 && allTags[0].Seconds > 0 ? allTags[0].Seconds : 1;
        AllTags = allTags.Select((x, i) => new BarRow
        {
            Rank = i + 1,
            Title = x.Name,
            TimeText = Hours(x.Seconds / 3600.0),
            BarWidth = Math.Max(4, x.Seconds / (double)maxTagTime * BarTrack),
            BarColor = "#4C8BF5",
        }).ToList();
    }

    /// <summary>Для дизайнера.</summary>
    public StatisticsViewModel() : this([]) { }

    private static string Pct(int part, int total) =>
        total == 0 ? "0%" : $"{Math.Round(part * 100.0 / total):0}%";

    private static string Hours(double h) =>
        h < 1 ? $"{Math.Round(h * 60):0} мин" : $"{h:0.#} ч";
}
