using System.Collections.Generic;

namespace NovelLauncher.Models;

public class Tag
{
    public int Id { get; set; }

    /// <summary>Уникальное имя тега (уникальный индекс в БД).</summary>
    public string Name { get; set; } = string.Empty;

    public ICollection<Game> Games { get; set; } = new List<Game>();
}
