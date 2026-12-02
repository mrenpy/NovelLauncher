namespace NovelLauncher.Models;

/// <summary>
/// Личная оценка игры: None — без оценки.
/// Bad исключает игру из кандидатов «Похожих игр» у других игр.
/// </summary>
public enum UserRating
{
    None,
    Good,
    Neutral,
    Bad
}
