namespace NovelLauncher.Models;

/// <summary>
/// Движок игры. Определяет способ запуска:
/// Unity / RPGM / RenPy_Bundled — запуск собственного exe;
/// RenPy_SDK — запуск через глобальный renpy.exe из настроек;
/// Other — запуск exe (запасной вариант).
/// </summary>
public enum EngineType
{
    Unity,
    RPGM,
    RenPy_SDK,
    RenPy_Bundled,
    Other
}
