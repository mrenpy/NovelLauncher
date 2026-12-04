using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace NovelLauncher.Helpers;

/// <summary>Как показывать файл прохождения.</summary>
public enum GuideKind
{
    /// <summary>Текст (txt, md, html) — читается прямо в окне.</summary>
    Text,
    /// <summary>Картинка (карта, схема развилок).</summary>
    Image,
    /// <summary>Документ, который открывает внешняя программа (pdf, docx…).</summary>
    Other
}

/// <summary>Вид абзаца прохождения.</summary>
public enum GuideBlock { Text, Heading, Bullet, Rule }

/// <summary>Ссылка, найденная в абзаце.</summary>
public sealed record GuideLink(string Title, string Url);

/// <summary>Абзац прохождения после разбора.</summary>
public sealed record GuideLine(string Text, GuideBlock Block, bool SpaceBefore, IReadOnlyList<GuideLink> Links);

/// <summary>
/// Чтение прохождений: определение вида файла, кодировки и разбор текста на
/// абзацы. Разметка Markdown понимается по минимуму (заголовки, списки,
/// ссылки) — этого хватает, чтобы текст читался, а встроенный браузер
/// лаунчеру не нужен.
/// </summary>
public static partial class GuideDocument
{
    /// <summary>Больше этого из текстового файла не читаем (слабый ноутбук).</summary>
    private const int MaxTextBytes = 4 * 1024 * 1024;

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".md", ".markdown", ".log", ".nfo", ".csv", ".htm", ".html", "" };

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif" };

    /// <summary>Документы, которые безопасно отдать системе на открытие.</summary>
    private static readonly HashSet<string> ExternalExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".pdf", ".doc", ".docx", ".rtf", ".odt", ".xls", ".xlsx", ".ods", ".epub", ".djvu" };

    /// <summary>Маски для окна выбора файла.</summary>
    public static IReadOnlyList<string> PickerPatterns { get; } = new[]
    {
        "*.txt", "*.md", "*.markdown", "*.log", "*.nfo", "*.csv", "*.htm", "*.html",
        "*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp", "*.gif",
        "*.pdf", "*.doc", "*.docx", "*.rtf", "*.odt", "*.xls", "*.xlsx", "*.ods", "*.epub", "*.djvu"
    };

    public static GuideKind KindOf(string path)
    {
        var ext = Path.GetExtension(path);
        if (ImageExtensions.Contains(ext)) return GuideKind.Image;
        return TextExtensions.Contains(ext) ? GuideKind.Text : GuideKind.Other;
    }

    /// <summary>Можно ли прикрепить файл как прохождение (программы и ярлыки — нельзя).</summary>
    public static bool IsSupported(string path)
    {
        var ext = Path.GetExtension(path);
        return TextExtensions.Contains(ext) || ImageExtensions.Contains(ext) || ExternalExtensions.Contains(ext);
    }

    /// <summary>Можно ли открыть файл внешней программой: только документы из списка.</summary>
    public static bool CanOpenExternally(string path)
    {
        var ext = Path.GetExtension(path);
        return ExternalExtensions.Contains(ext) || ImageExtensions.Contains(ext)
            || (TextExtensions.Contains(ext) && ext.Length > 0);
    }

    /// <summary>Читает текстовое прохождение и разбирает его на абзацы.</summary>
    public static List<GuideLine> Load(string path)
    {
        var text = ReadText(path, out var truncated);
        var ext = Path.GetExtension(path);
        if (ext.Equals(".htm", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".html", StringComparison.OrdinalIgnoreCase))
            text = HtmlToText(text);

        var lines = Parse(text);
        if (truncated)
            lines.Add(new GuideLine("Файл слишком большой — показано только начало.",
                GuideBlock.Text, true, Array.Empty<GuideLink>()));
        return lines;
    }

    // ---- кодировка

    private static string ReadText(string path, out bool truncated)
    {
        byte[] bytes;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            truncated = stream.Length > MaxTextBytes;
            bytes = new byte[(int)Math.Min(stream.Length, MaxTextBytes)];
            var read = 0;
            while (read < bytes.Length)
            {
                var n = stream.Read(bytes, read, bytes.Length - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < bytes.Length) Array.Resize(ref bytes, read);
        }
        return Decode(bytes, truncated);
    }

    /// <summary>
    /// UTF-8/UTF-16 по метке, иначе строгая проверка на UTF-8, иначе Windows-1251:
    /// старые русские прохождения из «Блокнота» лежат именно в ней.
    /// </summary>
    internal static string Decode(byte[] bytes, bool truncated = false)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        if (LooksLikeUtf16(bytes))
            return Encoding.Unicode.GetString(bytes);

        try
        {
            var length = bytes.Length;
            if (truncated)
            {
                // Обрезанный файл мог закончиться посреди символа — отступаем к его началу.
                var back = 0;
                while (length > 0 && back < 4 && (bytes[length - 1] & 0xC0) == 0x80) { length--; back++; }
                if (length > 0 && (bytes[length - 1] & 0x80) != 0) length--;
            }
            return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes, 0, length);
        }
        catch (DecoderFallbackException)
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                return Encoding.GetEncoding(1251).GetString(bytes);
            }
            catch
            {
                return Encoding.Latin1.GetString(bytes);
            }
        }
    }

    private static bool LooksLikeUtf16(byte[] bytes)
    {
        var n = Math.Min(bytes.Length & ~1, 2000);
        if (n < 8) return false;
        var zeros = 0;
        for (var i = 1; i < n; i += 2)
            if (bytes[i] == 0) zeros++;
        return zeros > n / 4; // в UTF-16 латиница и знаки дают нулевой старший байт
    }

    // ---- разбор

    [GeneratedRegex(@"https?://[^\s<>""'\)\]]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"!?\[([^\]\r\n]*)\]\(([^)\s]+)(?:\s+""[^""]*"")?\)")]
    private static partial Regex MdLinkRegex();

    [GeneratedRegex(@"^(#{1,6})\s+(.*?)\s*#*\s*$")]
    private static partial Regex HeadingRegex();

    [GeneratedRegex(@"^\s*([-=*_~])(\s*\1){2,}\s*$")]
    private static partial Regex RuleRegex();

    [GeneratedRegex(@"^(\s*)[-*+•]\s+(.*)$")]
    private static partial Regex BulletRegex();

    [GeneratedRegex(@"(\*\*|__|`)(.+?)\1")]
    private static partial Regex EmphasisRegex();

    internal static List<GuideLine> Parse(string text)
    {
        var result = new List<GuideLine>();
        var blank = false;
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r', ' ', '\t').Replace("\t", "    ");
            if (line.Trim().Length == 0)
            {
                blank = true;
                continue;
            }

            var space = blank && result.Count > 0;
            blank = false;

            if (RuleRegex().IsMatch(line))
            {
                result.Add(new GuideLine(string.Empty, GuideBlock.Rule, space, Array.Empty<GuideLink>()));
                continue;
            }

            var block = GuideBlock.Text;
            var body = line;
            var heading = HeadingRegex().Match(line);
            if (heading.Success)
            {
                block = GuideBlock.Heading;
                body = heading.Groups[2].Value;
            }
            else
            {
                var bullet = BulletRegex().Match(line);
                if (bullet.Success)
                {
                    block = GuideBlock.Bullet;
                    // Вложенность списка сохраняем отступом.
                    body = new string(' ', Math.Min(bullet.Groups[1].Length, 12)) + "•  " + bullet.Groups[2].Value;
                }
            }

            var links = new List<GuideLink>();
            body = MdLinkRegex().Replace(body, m =>
            {
                var title = m.Groups[1].Value.Trim();
                var url = m.Groups[2].Value;
                if (m.Value[0] == '!') return title; // картинка из разметки: оставляем подпись
                if (IsWebUrl(url)) links.Add(new GuideLink(title.Length > 0 ? Shorten(title, 48) : LinkTitle(url), url));
                return title.Length > 0 ? title : url;
            });
            body = EmphasisRegex().Replace(body, "$2");

            foreach (Match m in UrlRegex().Matches(body))
            {
                var url = m.Value.TrimEnd('.', ',', ';', ':', '!', '?');
                if (IsWebUrl(url) && !links.Exists(l => l.Url == url))
                    links.Add(new GuideLink(LinkTitle(url), url));
            }

            if (body.Trim().Length == 0 && links.Count == 0) continue;
            result.Add(new GuideLine(body, block, space, links));
        }
        return result;
    }

    /// <summary>Открывать в браузере разрешаем только обычные веб-адреса.</summary>
    public static bool IsWebUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private static string LinkTitle(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return Shorten(url, 48);
        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        var path = uri.AbsolutePath.TrimEnd('/');
        return Shorten(path.Length > 1 ? host + path : host, 48);
    }

    private static string Shorten(string text, int max) =>
        text.Length <= max ? text : text[..(max - 1)] + "…";

    // ---- HTML → текст

    [GeneratedRegex(@"<(script|style|head|noscript)\b.*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlDropRegex();

    [GeneratedRegex(@"<!--.*?-->", RegexOptions.Singleline)]
    private static partial Regex HtmlCommentRegex();

    [GeneratedRegex(@"<a\b[^>]*?href\s*=\s*[""']?([^""'\s>]+)[""']?[^>]*>(.*?)</a\s*>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex HtmlLinkRegex();

    [GeneratedRegex(@"<h([1-6])\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlHeadingRegex();

    [GeneratedRegex(@"<li\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlItemRegex();

    [GeneratedRegex(@"<hr\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlRuleRegex();

    [GeneratedRegex(@"<br\b[^>]*>|</(p|div|li|tr|h[1-6]|ul|ol|table|blockquote|pre|section|article|dd|dt)\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"<(p|div|tr|ul|ol|table|blockquote|pre|section|article)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex HtmlOpenBlockRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"[ \t\xA0]+")]
    private static partial Regex SpacesRegex();

    /// <summary>Страница, сохранённая из браузера, превращается в читаемый текст.</summary>
    internal static string HtmlToText(string html)
    {
        var s = HtmlDropRegex().Replace(html, " ");
        s = HtmlCommentRegex().Replace(s, " ");
        // В исходнике переводы строк ничего не значат — абзацы задают теги.
        s = s.Replace('\r', ' ').Replace('\n', ' ');
        s = HtmlLinkRegex().Replace(s, m =>
        {
            var url = WebUtility.HtmlDecode(m.Groups[1].Value);
            var title = HtmlTagRegex().Replace(m.Groups[2].Value, string.Empty).Trim();
            if (!IsWebUrl(url)) return title;
            return title.Length > 0 ? $"[{title.Replace("[", "(").Replace("]", ")")}]({url})" : url;
        });
        s = HtmlHeadingRegex().Replace(s, m => "\n\n" + new string('#', int.Parse(m.Groups[1].Value)) + " ");
        s = HtmlItemRegex().Replace(s, "\n- ");
        s = HtmlRuleRegex().Replace(s, "\n---\n");
        s = HtmlBreakRegex().Replace(s, "\n");
        s = HtmlOpenBlockRegex().Replace(s, "\n");
        s = HtmlTagRegex().Replace(s, string.Empty);
        s = WebUtility.HtmlDecode(s);
        s = SpacesRegex().Replace(s, " ");

        var sb = new StringBuilder(s.Length);
        foreach (var line in s.Split('\n'))
            sb.Append(line.Trim()).Append('\n');
        return sb.ToString();
    }
}
