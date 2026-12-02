namespace NovelLauncher.Models;

/// <summary>Стадия разработки игры (не путать с GameStatus — прогрессом прохождения).</summary>
public enum DevStatus
{
    /// <summary>Игра ещё разрабатывается (ранний доступ, демо, WIP).</summary>
    InDevelopment,

    /// <summary>Разработка завершена — финальный релиз.</summary>
    Finished,

    /// <summary>Разработка заброшена автором.</summary>
    Abandoned
}
