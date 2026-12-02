namespace NovelLauncher.Models;

/// <summary>
/// Дополнительный вариант запуска игры (сезон, эпизод, DLC).
/// Path хранится относительным, как у Game.ExecutablePath/GameFolderPath.
/// </summary>
public class LaunchTarget
{
    public int Id { get; set; }

    public int GameId { get; set; }

    /// <summary>Подпись в меню запуска: «Season 1», «Эпилог». Может быть пустой.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Путь к .exe или папке игры — семантика как у основного пути (по EngineType).</summary>
    public string Path { get; set; } = string.Empty;

    public Game? Game { get; set; }
}
