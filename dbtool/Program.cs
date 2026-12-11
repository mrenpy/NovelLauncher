// Сидер тестовой базы: 10 выдуманных игр, 14 тегов, сгенерированные
// картинки в Images\. Запускать ИЗ папки лаунчера —
// PathHelper привязывается к AppContext.BaseDirectory.
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using NovelLauncher.Data;
using NovelLauncher.Helpers;
using NovelLauncher.Models;

var confirmWipe = false;
var showHelp = false;
string? sdkArg = null;
string? gamesArg = null;

for (var i = 0; i < args.Length; i++)
{
    var arg = args[i];
    if (arg is "--confirm-wipe" or "--reset")
    {
        confirmWipe = true;
    }
    else if (arg is "-h" or "--help" or "/?")
    {
        showHelp = true;
    }
    else if (arg.StartsWith("--sdk=", StringComparison.OrdinalIgnoreCase))
    {
        sdkArg = arg["--sdk=".Length..];
    }
    else if (arg.Equals("--sdk", StringComparison.OrdinalIgnoreCase))
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("Ошибка: для параметра --sdk требуется указать путь к renpy.exe.");
            PrintUsage();
            return 2;
        }
        sdkArg = args[++i];
    }
    else if (arg.StartsWith("--games=", StringComparison.OrdinalIgnoreCase))
    {
        gamesArg = arg["--games=".Length..];
    }
    else if (arg.Equals("--games", StringComparison.OrdinalIgnoreCase))
    {
        if (i + 1 >= args.Length)
        {
            Console.Error.WriteLine("Ошибка: для параметра --games требуется указать путь к папке игр.");
            PrintUsage();
            return 2;
        }
        gamesArg = args[++i];
    }
    else
    {
        Console.Error.WriteLine($"Неизвестный аргумент: {arg}");
        PrintUsage();
        return 2;
    }
}

if (showHelp)
{
    PrintUsage();
    return 0;
}

if (!confirmWipe)
{
    Console.Error.WriteLine("ВНИМАНИЕ: dbtool полностью очищает таблицы Games и Tags в launcher.db и заполняет базу тестовыми данными.");
    Console.Error.WriteLine($"Целевая БД: {PathHelper.DatabasePath}");
    Console.Error.WriteLine("Операция отменена. Для подтверждения перезаписи укажите флаг --confirm-wipe (или --reset).");
    Console.Error.WriteLine();
    PrintUsage();
    return 1;
}

var sdkPath = Path.GetFullPath(string.IsNullOrWhiteSpace(sdkArg)
    ? Path.Combine(PathHelper.BaseDirectory, "renpy-sdk", "renpy-8.5.3-sdk", "renpy.exe")
    : sdkArg);
var sdkDir = Path.GetDirectoryName(sdkPath) ?? PathHelper.BaseDirectory;
var gamesDir = Path.GetFullPath(string.IsNullOrWhiteSpace(gamesArg)
    ? Path.Combine(PathHelper.BaseDirectory, "Games")
    : gamesArg);

LauncherDbContext.Initialize();

using var db = new LauncherDbContext();

// Чистый лист: удаляем всё (GameTags/LaunchTargets — каскадом).
db.Games.RemoveRange(db.Games);
db.Tags.RemoveRange(db.Tags);
db.SaveChanges();

// renpy.exe из локального SDK — сохраняем относительным путём.
var sdkRelative = PathHelper.ToRelative(sdkPath);
var sdk = db.AppSettings.Find(SettingKeys.RenPySdkPath);
if (sdk is null)
    db.AppSettings.Add(new AppSetting { Key = SettingKeys.RenPySdkPath, Value = sdkRelative });
else
    sdk.Value = sdkRelative;

Tag Tag_(string name) => new() { Name = name };
var tags = new Dictionary<string, Tag>(StringComparer.OrdinalIgnoreCase)
{
    ["visual novel"] = Tag_("visual novel"),
    ["drama"] = Tag_("drama"),
    ["mystery"] = Tag_("mystery"),
    ["romance"] = Tag_("romance"),
    ["sci-fi"] = Tag_("sci-fi"),
    ["cyberpunk"] = Tag_("cyberpunk"),
    ["fantasy"] = Tag_("fantasy"),
    ["horror"] = Tag_("horror"),
    ["adventure"] = Tag_("adventure"),
    ["slice of life"] = Tag_("slice of life"),
    ["comedy"] = Tag_("comedy"),
    ["psychological"] = Tag_("psychological"),
    ["steampunk"] = Tag_("steampunk"),
    ["rpg"] = Tag_("rpg"),
};
db.Tags.AddRange(tags.Values);

// Цвет по номеру игры — пастельно-тёмная палитра.
Color[] palette =
{
    Color.FromArgb(0x4C,0x8B,0xF5), Color.FromArgb(0xFD,0x29,0x7B),
    Color.FromArgb(0x5E,0x9E,0x2F), Color.FromArgb(0x9B,0x59,0xB6),
    Color.FromArgb(0xE8,0xA3,0x3D), Color.FromArgb(0x3B,0xA8,0xA0),
    Color.FromArgb(0x8E,0x3B,0x3B), Color.FromArgb(0x6E,0x7A,0x86),
    Color.FromArgb(0x7B,0x62,0xD9), Color.FromArgb(0xC0,0x50,0x46),
};

var games = new List<Game>();
int imgSeq = 0;

string DrawImage(string prefix, int w, int h, Color baseColor, string letter)
{
    imgSeq++;
    var name = $"{prefix}_{imgSeq}.png";
    var full = Path.Combine(PathHelper.ImagesDirectory, name);
    Directory.CreateDirectory(Path.GetDirectoryName(full)!);

    if (!OperatingSystem.IsWindows())
        throw new PlatformNotSupportedException("Генерация тестовых изображений поддерживается только на Windows.");

    using var bmp = new Bitmap(w, h);
    using (var g = Graphics.FromImage(bmp))
    {
        // Градиент сверху-вниз: цвет → затемнённый вариант.
        var dark = Color.FromArgb(
            Math.Max(0, baseColor.R - 70),
            Math.Max(0, baseColor.G - 70),
            Math.Max(0, baseColor.B - 70));
        using var lg = new System.Drawing.Drawing2D.LinearGradientBrush(
            new Rectangle(0, 0, w, h), baseColor, dark, 90f);
        g.FillRectangle(lg, 0, 0, w, h);

        using var font = new Font("Segoe UI", h * 0.45f, FontStyle.Bold);
        using var brush = new SolidBrush(Color.FromArgb(220, 255, 255, 255));
        using var fmt = new StringFormat
        {
            Alignment = StringAlignment.Center,
            LineAlignment = StringAlignment.Center,
        };
        g.DrawString(letter, font, brush, new RectangleF(0, 0, w, h), fmt);
    }
    bmp.Save(full, ImageFormat.Png);
    return name;
}

Game G(string title, string author, string version, EngineType engine,
       DevStatus dev, GameStatus status, UserRating rating,
       int hours, string genres, string[] tagNames,
       long sizeBytes, int addedDaysAgo, int? lastPlayedDaysAgo,
       string exePath = "", string folderPath = "",
       string description = "")
{
    var color = palette[games.Count % palette.Length];
    var letter = title[0].ToString().ToUpperInvariant();
    var g = new Game
    {
        Title = title,
        Author = author,
        Version = version,
        EngineType = engine,
        DevStatus = dev,
        Status = status,
        Rating = rating,
        PlayTimeSeconds = (int)(hours * 3600.0),
        Genres = genres,
        SizeBytes = sizeBytes,
        AddedAt = DateTime.Now.AddDays(-addedDaysAgo),
        LastPlayed = lastPlayedDaysAgo is { } d ? DateTime.Now.AddDays(-d) : null,
        ExecutablePath = PathHelper.ToRelative(exePath),
        GameFolderPath = PathHelper.ToRelative(folderPath),
        Description = description,
        CoverPath = DrawImage("cover", 256, 256, color, letter),
        CardPath = DrawImage("card", 270, 300, color, letter),
        BackgroundPath = DrawImage("bg", 640, 360, color, letter),
    };
    foreach (var t in tagNames) g.Tags.Add(tags[t]);
    games.Add(g);
    return g;
}

// 1. Установленная игра — реальный проект the_question из RenPy SDK.
G("Сёстры Эрлих", "Moonlit Works", "1.4", EngineType.RenPy_SDK,
    DevStatus.Finished, GameStatus.Completed, UserRating.Good, 15,
    "drama, mystery", new[] { "visual novel", "drama", "mystery" },
    2_100_000_000L, 120, 3,
    folderPath: Path.Combine(sdkDir, "the_question"),
    description: "Готическая новелла о двух сёстрах и доме на болотах.");

G("Neon Babel", "Voltbyte", "0.9.2", EngineType.Unity,
    DevStatus.Finished, GameStatus.Playing, UserRating.None, 7,
    "cyberpunk, sci-fi", new[] { "sci-fi", "cyberpunk", "visual novel" },
    4_400_000_000L, 60, 0,
    exePath: Path.Combine(gamesDir, "NeonBabel", "NeonBabel.exe"),
    description: "Киберпанк-эпизодник про город, где языки — валюта.");

G("Тень над Астером", "Grimm & Co", "2.0", EngineType.RenPy_Bundled,
    DevStatus.InDevelopment, GameStatus.Playing, UserRating.None, 3,
    "fantasy, adventure", new[] { "fantasy", "adventure", "visual novel" },
    1_500_000_000L, 45, 2,
    exePath: Path.Combine(gamesDir, "Aster", "aster.exe"));

G("Whispering Pines", "Coldhouse", "1.0", EngineType.Other,
    DevStatus.Abandoned, GameStatus.Dropped, UserRating.Bad, 2,
    "horror", new[] { "horror", "mystery" },
    800_000_000L, 200, 90,
    exePath: Path.Combine(gamesDir, "WhisperingPines", "pines.exe"));

G("Лето в Синёре", "Yuyake Soft", "Final", EngineType.RenPy_SDK,
    DevStatus.Finished, GameStatus.Completed, UserRating.Good, 21,
    "romance, drama", new[] { "romance", "drama", "slice of life", "visual novel" },
    3_300_000_000L, 300, 30,
    folderPath: Path.Combine(gamesDir, "SummerInSinyor"));

G("Clockwork Reverie", "Brass Lily", "demo", EngineType.Unity,
    DevStatus.InDevelopment, GameStatus.NotStarted, UserRating.None, 0,
    "steampunk", new[] { "steampunk", "adventure" },
    0, 10, null,
    exePath: Path.Combine(gamesDir, "ClockworkReverie", "reverie.exe"));

G("Путь домой", "Sever Games", "1.1", EngineType.RPGM,
    DevStatus.Finished, GameStatus.Completed, UserRating.Neutral, 9,
    "rpg, adventure", new[] { "rpg", "adventure", "fantasy" },
    1_100_000_000L, 400, 100,
    exePath: Path.Combine(gamesDir, "WayHome", "Game.exe"));

G("Glass Heart", "Coldhouse", "0.7", EngineType.RenPy_Bundled,
    DevStatus.Abandoned, GameStatus.Dropped, UserRating.None, 1,
    "psychological", new[] { "drama", "psychological" },
    600_000_000L, 150, 120,
    exePath: Path.Combine(gamesDir, "GlassHeart", "glass.exe"));

G("Starfall Academy", "Prism Route", "1.3", EngineType.Unity,
    DevStatus.Finished, GameStatus.Playing, UserRating.Good, 5,
    "comedy, romance", new[] { "romance", "comedy", "sci-fi" },
    2_800_000_000L, 80, 1,
    exePath: Path.Combine(gamesDir, "Starfall", "academy.exe"));

G("Тихая гавань", "Yuyake Soft", "1.0", EngineType.RenPy_SDK,
    DevStatus.Finished, GameStatus.NotStarted, UserRating.None, 0,
    "slice of life", new[] { "slice of life", "drama" },
    0, 5, null,
    folderPath: Path.Combine(gamesDir, "QuietHarbor"));

// Дополнительные варианты запуска (также в относительном виде).
games[0].LaunchTargets.Add(new LaunchTarget
    { Label = "Эпилог", Path = PathHelper.ToRelative(Path.Combine(sdkDir, "tutorial")) });
games[1].LaunchTargets.Add(new LaunchTarget
    { Label = "Пролог", Path = PathHelper.ToRelative(Path.Combine(gamesDir, "NeonBabel", "prologue.exe")) });

db.Games.AddRange(games);
db.SaveChanges();

Console.WriteLine($"Seeded: {games.Count} games, {tags.Count} tags, images in {PathHelper.ImagesDirectory}");
return 0;

static void PrintUsage()
{
    Console.WriteLine("Использование: dbtool --confirm-wipe [--sdk <путь_к_renpy.exe>] [--games <папка_игр>]");
    Console.WriteLine();
    Console.WriteLine("Параметры:");
    Console.WriteLine("  --confirm-wipe, --reset  Подтвердить очистку launcher.db и заполнение тестовыми данными");
    Console.WriteLine("  --sdk <путь>             Путь к renpy.exe (по умолчанию: <папка_лаунчера>\\renpy-sdk\\renpy-8.5.3-sdk\\renpy.exe)");
    Console.WriteLine("  --games <папка>          Корневая папка с играми (по умолчанию: <папка_лаунчера>\\Games)");
    Console.WriteLine("  -h, --help               Показать эту справку");
}
