using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Exceptions;

namespace NovelLauncher.Helpers;

// PDF. В окне показывается только текст: буквы достаёт библиотека PdfPig, а
// строки, абзацы, заголовки, списки и строки таблиц собираются здесь.
//
// PDF хранит не текст, а буквы с координатами, поэтому порядок чтения приходится
// восстанавливать. За основу берётся порядок, в котором буквы записаны в файле:
// программы (Word, браузеры, Google Docs) пишут их так, как текст читается —
// ячейку таблицы или колонку целиком, одну за другой. Если на странице этот
// порядок перепутан, строки просто сортируются сверху вниз и слева направо.
public static partial class GuideDocument
{
    /// <summary>Больше страниц не читаем: разбор идёт во время игры.</summary>
    private const int MaxPdfPages = 2000;

    /// <summary>Максимальный размер PDF-файла, открываемого встроенным парсером (100 МБ).</summary>
    private const long MaxPdfBytes = 100L * 1024 * 1024;

    private const string PdfBroken = "Не удалось прочитать PDF: файл повреждён или устроен необычно.";

    private static List<GuideLine> LoadPdf(string path, CancellationToken cancel, out bool truncated)
    {
        truncated = false;
        var reader = new PdfReader();
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length > MaxPdfBytes)
                throw new GuideReadException("PDF-файл слишком большой (максимум 100 МБ) — откройте его во внешней программе.");
            using var document = PdfDocument.Open(stream);
            var count = document.NumberOfPages;
            for (var number = 1; number <= count; number++)
            {
                cancel.ThrowIfCancellationRequested();
                if (number > MaxPdfPages || reader.Truncated || reader.Chars > MaxDocumentChars)
                {
                    truncated = true;
                    break;
                }
                try
                {
                    reader.AddPage(document.GetPage(number), cancel);
                    if (reader.Truncated || reader.Chars > MaxDocumentChars)
                    {
                        truncated = true;
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException
                                               and not RegexMatchTimeoutException)
                {
                    // Одна странная страница не должна лишать остального текста.
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (GuideReadException)
        {
            throw;
        }
        catch (RegexMatchTimeoutException)
        {
            throw;
        }
        catch (PdfDocumentEncryptedException ex)
        {
            throw new GuideReadException("Этот PDF защищён паролем — здесь его не прочитать.", ex);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new GuideReadException(PdfBroken, ex);
        }

        var lines = reader.Build();
        if (lines.Count == 0)
            throw new GuideReadException(
                "В этом PDF нет текста — похоже, это скан или страницы-картинки.");
        return lines;
    }

    [GeneratedRegex(@"^(?:[•◦▪▫■□●○◆◇‣⁃∙·➢➤►▶\uF0A7\uF0B7\uF0D8\uF076\uF0FC]|o(?=\s))\s*", RegexOptions.None, matchTimeoutMilliseconds: RegexTimeoutMs)]
    private static partial Regex PdfBulletRegex();

    /// <summary>Отточие оглавления: «Глава 1 . . . . . . 12».</summary>
    [GeneratedRegex(@"(?:\s*[.…·]){5,}\s*", RegexOptions.None, matchTimeoutMilliseconds: RegexTimeoutMs)]
    private static partial Regex PdfLeaderRegex();

    /// <summary>В строке пока только значок или номер пункта списка.</summary>
    [GeneratedRegex(@"^(?:[•◦▪▫■□●○◆◇‣⁃∙·➢➤►▶\uF0A7\uF0B7\uF0D8\uF076\uF0FC]|o|[-–—]|\(?\d{1,3}[.)]|\d{1,3}(?:\.\d{1,3}){1,4}\.?|\(?[A-Za-zА-Яа-я][.)])$", RegexOptions.None, matchTimeoutMilliseconds: RegexTimeoutMs)]
    private static partial Regex PdfMarkerOnlyRegex();

    [GeneratedRegex(@"^(?:[-–]\s|\(?\d{1,3}[.)]\s|\(?[A-Za-zА-Яа-я]\)\s)", RegexOptions.None, matchTimeoutMilliseconds: RegexTimeoutMs)]
    private static partial Regex PdfMarkerRegex();

    /// <summary>
    /// Чем браузер подписывает поля при «Сохранить как PDF»: дата со временем
    /// («05.12.2026, 09:04», «12/5/26, 9:04 AM») или адрес страницы.
    /// </summary>
    [GeneratedRegex(@"^(?:\d{1,4}[./-]\d{1,2}[./-]\d{1,4},?\s+\d{1,2}:\d{2}(?!\d)|(?:https?|file)://\S)", RegexOptions.None, matchTimeoutMilliseconds: RegexTimeoutMs)]
    private static partial Regex PdfBrowserStampRegex();

    private sealed class PdfLine
    {
        public readonly StringBuilder Text = new();
        public string Value = string.Empty;
        public double Base, Left, Right, SizeSum;
        public double FirstWordRight = double.NaN;
        public int Chars, Bold;
        public bool Space;
        /// <summary>
        /// Продолжение той же строки правее широкого просвета — соседняя ячейка
        /// таблицы (или следующая колонка, выровненная табуляцией).
        /// </summary>
        public bool Beside;
        /// <summary>
        /// Просвет перед ячейкой узкий: границей он считается, только если с того же
        /// места начинаются другие строки страницы.
        /// </summary>
        public bool Soft;
        /// <summary>Перед строкой нарисована точка списка (фигурой, не буквой).</summary>
        public bool Dot;
        /// <summary>Строка оглавления: название, отточие, номер страницы.</summary>
        public bool Leader;

        public double Size => Chars > 0 ? SizeSum / Chars : 0;
        public bool AllBold => Chars > 0 && Bold >= Chars * 0.9;
        public double FirstWordWidth => (double.IsNaN(FirstWordRight) ? Right : FirstWordRight) - Left;
    }

    private sealed class PdfPage
    {
        public readonly List<PdfLine> Lines = new();
        public double Top, Bottom, Left, Width;
    }

    private sealed class PdfPara
    {
        public readonly StringBuilder Text = new();
        public PdfLine First = null!;
        public PdfLine Last = null!;
        public int Lines;
        public bool Space;
        public bool Marker;
        public bool Bullet;
        public bool Row;
        public bool LastFull;
        public double RestLeft = double.NaN;
        public double SizeSum;
        public bool AllBold = true;
    }

    private sealed class PdfReader
    {
        /// <summary>Просвет между словами шире этого (в размерах шрифта) — граница ячеек.</summary>
        private const double CellGap = 2.5;

        /// <summary>
        /// Просвет поуже: в тесной таблице между текстом ячейки и соседней ячейкой остаётся
        /// около размера шрифта. Такой просвет считается границей только с подтверждением.
        /// </summary>
        private const double SoftCellGap = 0.8;

        /// <summary>В ячейке больше строк — это колонка текста, а не таблица.</summary>
        private const int MaxCellLines = 4;

        private const string CellSeparator = "  |  ";

        private readonly List<PdfPage> _pages = new();
        private readonly List<PdfPara> _paras = new();
        private PdfPara? _open;
        private double _bodySize;
        private double _bodyLead;
        private double _rightEdge;

        public int Chars { get; private set; }
        public bool Truncated { get; private set; }

        /// <summary>Ход разбора для отладки: есть только в сборке с символом GUIDE_TRACE.</summary>
        [Conditional("GUIDE_TRACE")]
        private static void Trace(FormattableString message) =>
            Console.Error.WriteLine(message.ToString(CultureInfo.InvariantCulture));

        // ---- страница → строки

        public void AddPage(Page source, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            var bounds = source.CropBox.Bounds;
            var page = new PdfPage
            {
                Top = Math.Max(bounds.Top, bounds.Bottom),
                Bottom = Math.Min(bounds.Top, bounds.Bottom),
                Left = Math.Min(bounds.Left, bounds.Right),
                Width = Math.Abs(bounds.Width)
            };
            _pages.Add(page);

            var letters = source.Letters;
            var spaced = WritesSpaces(letters);

            var raw = new List<PdfLine>();
            PdfLine? line = null;
            var pageChars = 0;
            var processed = 0;
            foreach (var letter in letters)
            {
                if ((++processed & 1023) == 0)
                    cancel.ThrowIfCancellationRequested();
                if (Chars + pageChars > MaxDocumentChars)
                {
                    Truncated = true;
                    break;
                }
                if (letter.TextOrientation != TextOrientation.Horizontal) continue;
                var value = letter.Value;
                if (string.IsNullOrEmpty(value)) continue;

                double x0 = letter.StartBaseLine.X, x1 = letter.EndBaseLine.X, y = letter.StartBaseLine.Y;
                if (x1 < x0) (x0, x1) = (x1, x0);
                var size = letter.PointSize;
                if (!(size > 0.5) || size > 400) size = Math.Max(letter.BoundingBox.Height, 1);
                var white = string.IsNullOrWhiteSpace(value);

                if (line is not null
                    && Math.Abs(y - line.Base) <= 0.45 * Math.Max(size, line.Size)
                    && x0 >= line.Right - 0.8 * Math.Max(size, line.Size))
                {
                    if (white)
                    {
                        line.Space = true;
                        if (double.IsNaN(line.FirstWordRight)) line.FirstWordRight = line.Right;
                        line.Right = Math.Max(line.Right, x1);
                        continue;
                    }

                    var gap = x0 - line.Right;
                    // Широкий просвет без пробела — граница ячеек. После пробела (выключка по
                    // ширине) просвет должен быть совсем большим. Номер пункта списка с
                    // табуляцией после него ячейкой не считаем.
                    var wide = gap > CellGap * size && (!line.Space || gap > 6 * size);
                    var soft = !wide && spaced && !line.Space && gap > SoftCellGap * size;
                    if ((wide || soft) && !PdfMarkerOnlyRegex().IsMatch(line.Text.ToString().Trim()))
                    {
                        var baseline = line.Base;
                        raw.Add(line);
                        line = new PdfLine { Base = baseline, Left = x0, Right = x0, Beside = true, Soft = soft };
                    }
                    else if (line.Space || gap > 0.2 * size)
                    {
                        if (double.IsNaN(line.FirstWordRight)) line.FirstWordRight = line.Right;
                        line.Text.Append(' ');
                    }
                    line.Space = false;
                }
                else
                {
                    if (line is not null) raw.Add(line);
                    line = null;
                    if (white) continue;
                    line = new PdfLine { Base = y, Left = x0, Right = x0 };
                }

                line.Text.Append(value);
                line.Right = Math.Max(line.Right, x1);
                line.Chars += value.Length;
                pageChars += value.Length;
                line.SizeSum += size * value.Length;
                if (IsBold(letter.FontName)) line.Bold += value.Length;
            }
            if (line is not null) raw.Add(line);

            // Узкий просвет — граница ячеек, только если с того же места начинаются и другие
            // строки страницы: у колонки таблицы общий левый край. Иначе это одна строка.
            var lines = new List<PdfLine>(raw.Count);
            foreach (var item in raw)
            {
                cancel.ThrowIfCancellationRequested();
                if (item.Soft && lines.Count > 0 && !Aligned(raw, item))
                    Merge(lines[^1], item);
                else
                    lines.Add(item);
            }
            foreach (var item in lines)
            {
                cancel.ThrowIfCancellationRequested();
                Finish(page, item);
                if (Chars > MaxDocumentChars)
                {
                    Truncated = true;
                    break;
                }
            }
            MarkDots(source, page);

            Trace($"page {_pages.Count}: {page.Lines.Count} lines, box {page.Left:0},{page.Bottom:0} {page.Width:0}x{page.Top - page.Bottom:0}");
            foreach (var l in page.Lines)
                Trace($"  y{l.Base:0.0} x{l.Left:0.0}-{l.Right:0.0} s{l.Size:0.0}{(l.AllBold ? " B" : "")}{(l.Beside ? " >" : "")}{(l.Soft ? " ~" : "")}{(l.Dot ? " *" : "")} w1={l.FirstWordWidth:0.0} | {l.Value}");
        }

        /// <summary>
        /// Пишет ли программа пробелы буквами. Если пишет, то просвет без пробела шире
        /// обычного — уже не промежуток между словами. Если слова просто расставлены
        /// по местам (TeX), узким просветам верить нельзя.
        /// </summary>
        private static bool WritesSpaces(IReadOnlyList<Letter> letters)
        {
            int spaces = 0, bare = 0;
            Letter? prev = null;
            foreach (var letter in letters)
            {
                if (string.IsNullOrWhiteSpace(letter.Value))
                {
                    spaces++;
                }
                else if (prev is not null && !string.IsNullOrWhiteSpace(prev.Value))
                {
                    var size = Math.Max(letter.PointSize, 1);
                    var gap = letter.StartBaseLine.X - prev.EndBaseLine.X;
                    if (Math.Abs(letter.StartBaseLine.Y - prev.StartBaseLine.Y) <= 0.3 * size
                        && gap > 0.25 * size && gap < 1.5 * size)
                        bare++;
                }
                prev = letter;
            }
            return spaces > 0 && bare <= spaces * 0.1;
        }

        private static bool Aligned(List<PdfLine> lines, PdfLine cell)
        {
            foreach (var other in lines)
            {
                if (ReferenceEquals(other, cell)) continue;
                if (Math.Abs(other.Left - cell.Left) <= 1.5 && Math.Abs(other.Base - cell.Base) > 0.5 * cell.Size)
                    return true;
            }
            return false;
        }

        private static void Merge(PdfLine line, PdfLine next)
        {
            if (double.IsNaN(line.FirstWordRight)) line.FirstWordRight = line.Right;
            line.Text.Append(' ').Append(next.Text);
            line.Right = Math.Max(line.Right, next.Right);
            line.Chars += next.Chars;
            line.SizeSum += next.SizeSum;
            line.Bold += next.Bold;
        }

        /// <summary>
        /// Точки списков, нарисованные фигурами, а не буквами: так печатают списки
        /// браузеры. Строка, перед которой стоит такая точка, — пункт списка.
        /// </summary>
        private static void MarkDots(Page source, PdfPage page)
        {
            if (page.Lines.Count == 0) return;
            var dots = new List<(double Right, double Middle, double Size)>();
            try
            {
                foreach (var path in source.Paths)
                {
                    if (path.IsClipping || !(path.IsFilled || path.IsStroked)) continue;
                    if (path.GetBoundingRectangle() is not { } box) continue;
                    double width = Math.Abs(box.Width), height = Math.Abs(box.Height);
                    if (width < 1 || height < 1 || width > 16 || height > 16) continue;
                    if (width > 1.6 * height || height > 1.6 * width) continue;
                    dots.Add((Math.Max(box.Left, box.Right), (box.Top + box.Bottom) / 2, Math.Max(width, height)));
                    if (dots.Count >= 2000) break;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return;
            }
            if (dots.Count == 0) return;

            foreach (var line in page.Lines)
            {
                if (line.Beside) continue;
                var size = line.Size;
                foreach (var dot in dots)
                {
                    if (dot.Size < 0.15 * size || dot.Size > 0.7 * size) continue;
                    if (dot.Right > line.Left - 0.15 * size || dot.Right < line.Left - 2.5 * size) continue;
                    if (dot.Middle < line.Base + 0.05 * size || dot.Middle > line.Base + 0.75 * size) continue;
                    line.Dot = true;
                    break;
                }
            }
        }

        private static bool IsBold(string? font) =>
            font is not null
            && (font.Contains("Bold", StringComparison.OrdinalIgnoreCase)
                || font.Contains("Black", StringComparison.OrdinalIgnoreCase)
                || font.Contains("Heavy", StringComparison.OrdinalIgnoreCase));

        private void Finish(PdfPage page, PdfLine? line)
        {
            if (line is null) return;
            line.Value = CleanText(line.Text.ToString());
            if (line.Value.Length == 0) return;
            if (PdfLeaderRegex().IsMatch(line.Value))
            {
                line.Value = PdfLeaderRegex().Replace(line.Value, " … ").Trim();
                line.Leader = true;
            }
            page.Lines.Add(line);
            Chars += line.Value.Length;
        }

        /// <summary>Лигатуры — буквами, невидимые знаки и мусор из шрифтов без таблицы символов — прочь.</summary>
        private static string CleanText(string text)
        {
            var sb = new StringBuilder(text.Length);
            var junk = 0;
            var space = true;
            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];
                switch (ch)
                {
                    case '\uFB00': sb.Append("ff"); space = false; continue;
                    case '\uFB01': sb.Append("fi"); space = false; continue;
                    case '\uFB02': sb.Append("fl"); space = false; continue;
                    case '\uFB03': sb.Append("ffi"); space = false; continue;
                    case '\uFB04': sb.Append("ffl"); space = false; continue;
                    case '\u200B' or '\u200C' or '\u200D' or '\uFEFF' or '\u2060': continue;
                }
                if (ch == '\uFFFD' || (char.IsControl(ch) && ch != '\t'))
                {
                    junk++;
                    continue;
                }
                // Значки символьных шрифтов (точки списков Word) оставляем только в начале строки.
                if (ch is >= '\uE000' and <= '\uF8FF' && sb.Length > 0)
                {
                    junk++;
                    continue;
                }
                if (char.IsWhiteSpace(ch) || ch == '\u00A0')
                {
                    if (!space) sb.Append(' ');
                    space = true;
                    continue;
                }
                sb.Append(ch);
                space = false;
            }
            var result = sb.ToString().Trim();
            return junk > result.Length ? string.Empty : result;
        }

        // ---- документ → абзацы

        public List<GuideLine> Build()
        {
            _bodySize = BodySize();
            DropRunningTitles();
            foreach (var page in _pages) Reorder(page);
            _bodyLead = BodyLead();
            _rightEdge = TextRightEdge();

            Trace($"body size {_bodySize:0.0}, lead {_bodyLead:0.0}, right edge {_rightEdge:0.0}");
            foreach (var page in _pages)
            {
                foreach (var row in Rows(Flows(page)))
                {
                    Trace($"row of {row.Count}: {string.Join(" + ", row.Select(f => f.Count + " lines from '" + f[0].Value + "'"))}");
                    if (row.Count > 1 && row.All(f => f.Count <= MaxCellLines))
                    {
                        TableRow(row);
                    }
                    else
                    {
                        foreach (var flow in row) Prose(flow);
                    }
                }
            }
            Close();

            var result = new List<GuideLine>(_paras.Count);
            PdfPara? previous = null;
            foreach (var para in _paras)
            {
                var text = para.Text.ToString();
                var block = GuideBlock.Text;
                if (para.Row) block = GuideBlock.Text;
                else if (IsHeading(para, text)) block = GuideBlock.Heading;
                else if (para.Marker) block = GuideBlock.Bullet;

                var space = previous is not null
                            && (para.Space || block == GuideBlock.Heading || previous.Row != para.Row);
                result.Add(MakeLine(text, block, space, new List<GuideLink>()));
                previous = para;
            }
            return result;
        }

        private bool IsHeading(PdfPara para, string text)
        {
            if (para.Marker || text.Length > 200) return false;
            var size = para.SizeSum / Math.Max(para.Lines, 1);
            if (size >= _bodySize * 1.15) return true;
            // Короткая строка жирным на отдельной строке — подзаголовок.
            return para.AllBold && para.Lines == 1 && text.Length <= 70 && size >= _bodySize * 0.95
                   && !text.EndsWith('.') && !text.EndsWith(',');
        }

        /// <summary>
        /// Колонтитулы и номера страниц: одно и то же у самого края на соседних страницах.
        /// Потерять строку прохождения хуже, чем оставить лишний колонтитул, поэтому
        /// сомнения решаются в пользу текста.
        /// </summary>
        private void DropRunningTitles()
        {
            static bool IsDigit(char ch) => ch is >= '0' and <= '9';

            // Числа заменяются знаком: «Стр. 9» и «Стр. 10» — один и тот же колонтитул.
            static string Key(string text)
            {
                var sb = new StringBuilder(text.Length);
                var number = false;
                foreach (var ch in text)
                {
                    if (IsDigit(ch))
                    {
                        if (!number) sb.Append('#');
                        number = true;
                        continue;
                    }
                    number = false;
                    sb.Append(char.ToLowerInvariant(ch));
                }
                return sb.ToString();
            }

            // Полоса у края, куда основной текст при обычных полях (от 2 см) не заходит.
            static bool IsEdge(PdfPage page, PdfLine line)
            {
                var zone = (page.Top - page.Bottom) * 0.065;
                return line.Base > page.Top - zone || line.Base < page.Bottom + zone;
            }

            static bool IsPageNumber(string key)
            {
                // «12», «- 12 -», «12 / 40», «стр. 12 из 40», «page 12 of 40»
                var rest = key.Replace("#", string.Empty)
                    .Replace("стр.", string.Empty).Replace("страница", string.Empty).Replace("стр", string.Empty)
                    .Replace("page", string.Empty).Replace("из", string.Empty).Replace("of", string.Empty);
                return key.Contains('#') && rest.All(c => c is ' ' or '-' or '–' or '—' or '/' or '|');
            }

            // Та же строка на странице, отстоящей на distance: дословно или с числом,
            // которое выросло ровно на столько же («Глава 2 — 15» и «Глава 2 — 16»).
            // «Выбор 3» и «Выбор 7» у края соседних страниц — текст, а не колонтитул.
            static bool SameTitle(string a, string b, int distance)
            {
                if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
                if (Key(a) != Key(b)) return false;
                int i = 0, j = 0;
                var moved = false;
                while (i < a.Length && j < b.Length)
                {
                    if (!IsDigit(a[i]))
                    {
                        i++;
                        j++;
                        continue;
                    }
                    int startA = i, startB = j;
                    while (i < a.Length && IsDigit(a[i])) i++;
                    while (j < b.Length && IsDigit(b[j])) j++;
                    var numberA = a.AsSpan(startA, i - startA);
                    var numberB = b.AsSpan(startB, j - startB);
                    if (numberA.SequenceEqual(numberB)) continue;
                    if (numberA.Length > 9 || numberB.Length > 9
                        || int.Parse(numberB, NumberStyles.None, CultureInfo.InvariantCulture)
                        - int.Parse(numberA, NumberStyles.None, CultureInfo.InvariantCulture) != distance)
                        return false;
                    moved = true;
                }
                return moved;
            }

            var texts = new List<List<string>>(_pages.Count);
            foreach (var page in _pages)
            {
                var list = new List<string>();
                foreach (var line in page.Lines)
                    if (IsEdge(page, line)) list.Add(line.Value);
                texts.Add(list);
            }

            bool IsRunning(int index, PdfLine line)
            {
                var page = _pages[index];
                var large = line.Size >= _bodySize * 1.15;
                if (IsPageNumber(Key(line.Value))) return !large;
                // Заголовок у верха страницы («День 2» после «День 1» на прошлой) — не
                // колонтитул. Поэтому вверху страницы, а крупное и жирное — везде, убираем
                // только то, что повторяется дословно; растущее число допускаем лишь внизу.
                var heading = large || (line.AllBold && line.Size >= _bodySize * 0.95)
                              || line.Base > (page.Top + page.Bottom) / 2;
                // Колонтитул повторяется на соседних страницах (или через одну, если чётные
                // и нечётные оформлены по-разному).
                for (var d = -2; d <= 2; d++)
                {
                    if (d == 0 || index + d < 0 || index + d >= texts.Count) continue;
                    foreach (var other in texts[index + d])
                    {
                        if (heading
                                ? string.Equals(other, line.Value, StringComparison.OrdinalIgnoreCase)
                                : SameTitle(line.Value, other, d))
                            return true;
                    }
                }
                return false;
            }

            // Страница одна — сравнивать не с чем. Тогда узнаём хотя бы колонтитулы браузера
            // (так сохраняют прохождение с сайта): мелкая строка у края, в которой есть дата
            // со временем или адрес, — вместе с заголовком страницы и «1/1» рядом с ними.
            bool IsBrowserStamp(List<PdfLine> level)
                => _pages.Count == 1
                   && level.All(o => o.Size < _bodySize * 0.9)
                   && level.Any(o => PdfBrowserStampRegex().IsMatch(o.Value));

            for (var index = 0; index < _pages.Count; index++)
            {
                var page = _pages[index];
                var middle = (page.Top + page.Bottom) / 2;
                var edge = page.Lines.Where(l => IsEdge(page, l)).ToList();
                var drop = new HashSet<PdfLine>();
                double headerLow = double.NaN, footerHigh = double.NaN, size = 0;
                foreach (var line in edge)
                {
                    if (drop.Contains(line)) continue;
                    // Колонтитул — вся строка целиком. Если рядом на той же строке стоит
                    // неповторяющийся текст, это первая строка таблицы на странице: её «0»
                    // или «+1» в последней ячейке — не номер страницы.
                    var level = edge
                        .Where(o => Math.Abs(o.Base - line.Base) <= 0.3 * Math.Max(o.Size, line.Size))
                        .ToList();
                    if (!level.All(o => IsRunning(index, o)) && !IsBrowserStamp(level)) continue;
                    foreach (var o in level)
                    {
                        drop.Add(o);
                        size = Math.Max(size, o.Size);
                    }
                    if (line.Base > middle) headerLow = double.IsNaN(headerLow) ? line.Base : Math.Min(headerLow, line.Base);
                    else footerHigh = double.IsNaN(footerHigh) ? line.Base : Math.Max(footerHigh, line.Base);
                }
                if (drop.Count == 0) continue;

                // Остальные строки того же колонтитула (название раздела под названием главы).
                // Только мелкий шрифт: строка основного текста рядом с номером страницы остаётся.
                foreach (var line in edge)
                {
                    if (line.Size >= _bodySize * 0.9) continue;
                    if (line.Base > middle ? line.Base >= headerLow - 1.8 * size : line.Base <= footerHigh + 1.8 * size)
                        drop.Add(line);
                }
                foreach (var line in drop) Trace($"running title, page {index + 1}: {line.Value}");
                page.Lines.RemoveAll(drop.Contains);
            }
        }

        /// <summary>
        /// Если строки на странице записаны вперемешку (то и дело возврат вверх, и
        /// не в соседнюю колонку), порядку файла не верим: сверху вниз, слева направо.
        /// </summary>
        private static void Reorder(PdfPage page)
        {
            var lines = page.Lines;
            if (lines.Count < 4) return;
            var back = 0;
            for (var i = 1; i < lines.Count; i++)
            {
                var size = Math.Max(lines[i].Size, lines[i - 1].Size);
                if (lines[i].Base > lines[i - 1].Base + 0.5 * size && lines[i].Left < lines[i - 1].Right - size)
                    back++;
            }
            if (back < 3 || back < lines.Count * 0.2) return;

            var sorted = lines.OrderByDescending(l => l.Base).ThenBy(l => l.Left).ToList();
            lines.Clear();
            foreach (var line in sorted)
            {
                var last = lines.Count > 0 ? lines[^1] : null;
                // Правее на той же строке — соседняя ячейка.
                line.Beside = last is not null
                              && Math.Abs(last.Base - line.Base) <= 0.3 * Math.Max(last.Size, line.Size)
                              && line.Left >= last.Right - 0.5 * line.Size;
                lines.Add(line);
            }
        }

        /// <summary>Размер шрифта основного текста: тот, которым набрано больше всего букв.</summary>
        private double BodySize()
        {
            var sizes = new Dictionary<int, int>();
            foreach (var page in _pages)
            {
                foreach (var line in page.Lines)
                {
                    var key = (int)Math.Round(line.Size * 2);
                    sizes[key] = sizes.GetValueOrDefault(key) + line.Chars;
                }
            }
            return sizes.Count == 0 ? 11 : sizes.MaxBy(p => p.Value).Key / 2.0;
        }

        /// <summary>Обычный шаг между строками основного текста — по всему документу.</summary>
        private double BodyLead()
        {
            var steps = new Dictionary<int, int>();
            foreach (var page in _pages)
            {
                for (var i = 1; i < page.Lines.Count; i++)
                {
                    PdfLine above = page.Lines[i - 1], line = page.Lines[i];
                    if (line.Beside || SizeDiffers(above, line)) continue;
                    if (Math.Abs(line.Size - _bodySize) > 0.08 * _bodySize) continue;
                    var step = above.Base - line.Base;
                    if (step < 0.9 * line.Size || step > 3 * line.Size) continue;
                    var key = (int)Math.Round(step * 2);
                    steps[key] = steps.GetValueOrDefault(key) + 1;
                }
            }
            return steps.Count == 0 ? 0 : steps.MaxBy(p => p.Value).Key / 2.0;
        }

        /// <summary>Правый край набора — по всему документу.</summary>
        private double TextRightEdge()
        {
            var rights = new List<double>();
            var maxRight = 0.0;
            var pageRight = 0.0;
            foreach (var page in _pages)
            {
                pageRight = Math.Max(pageRight, page.Left + page.Width * 0.8);
                foreach (var line in page.Lines)
                {
                    maxRight = Math.Max(maxRight, line.Right);
                    if (line.Value.Length >= 45) rights.Add(line.Right);
                }
            }
            if (rights.Count >= 8)
            {
                rights.Sort();
                return rights[(int)(rights.Count * 0.9)];
            }
            // Длинных строк мало (одни списки выборов): край набора оцениваем по странице.
            return Math.Max(maxRight, pageRight);
        }

        /// <summary>Поток — строки, идущие подряд сверху вниз в одной колонке или ячейке.</summary>
        private static List<List<PdfLine>> Flows(PdfPage page)
        {
            var flows = new List<List<PdfLine>>();
            List<PdfLine>? flow = null;
            double left = 0, right = 0;
            foreach (var line in page.Lines)
            {
                var size = line.Size;
                var prev = flow?[^1];
                var same = prev is not null && !line.Beside
                           && line.Base < prev.Base - 0.3 * size                 // ниже предыдущей
                           && line.Left >= left - 1.5 * size                      // не левее потока
                           && line.Left < right && line.Right > left;             // и в его полосе
                if (!same)
                {
                    // Строка встала правее предыдущей, на её уровне или выше: значит, конец
                    // прежнего потока, оказавшийся слева от неё, — первая ячейка той же строки
                    // таблицы (или левая колонка), а не продолжение текста над ней.
                    if (prev is not null && line.Left > prev.Right && (line.Beside || line.Base > prev.Base))
                    {
                        var from = flow!.Count;
                        while (from > 0
                               && flow[from - 1].Base <= line.Base + 0.5 * size
                               && flow[from - 1].Right <= line.Left - 0.5 * size)
                            from--;
                        if (from > 0 && from < flow.Count)
                        {
                            flows.Add(flow.GetRange(from, flow.Count - from));
                            flow.RemoveRange(from, flow.Count - from);
                        }
                    }

                    flow = new List<PdfLine>();
                    flows.Add(flow);
                    left = line.Left;
                    right = line.Right;
                }
                flow!.Add(line);
                left = Math.Min(left, line.Left);
                right = Math.Max(right, line.Right);
            }
            return flows;
        }

        /// <summary>Потоки, стоящие бок о бок, — ячейки одной строки таблицы или колонки текста.</summary>
        private static List<List<List<PdfLine>>> Rows(List<List<PdfLine>> flows)
        {
            var rows = new List<List<List<PdfLine>>>();
            List<List<PdfLine>>? row = null;
            double top = 0, bottom = 0, right = 0;
            foreach (var flow in flows)
            {
                var size = flow[0].Size;
                var flowLeft = flow.Min(l => l.Left);
                var beside = row is not null
                             && flowLeft >= right - 0.5 * size
                             && flow[0].Base <= top + size
                             && flow[0].Base >= bottom - 0.5 * size;
                if (!beside)
                {
                    row = new List<List<PdfLine>>();
                    rows.Add(row);
                    top = flow[0].Base;
                    bottom = flow[^1].Base;
                    right = 0;
                }
                row!.Add(flow);
                top = Math.Max(top, flow[0].Base);
                bottom = Math.Min(bottom, flow[^1].Base);
                right = Math.Max(right, flow.Max(l => l.Right));
            }
            return rows;
        }

        // ---- абзацы

        private static bool EndsSentence(string text)
        {
            for (var i = text.Length - 1; i >= 0; i--)
            {
                var ch = text[i];
                if (ch is '»' or '"' or '”' or ')' or ']' or '\'' or ' ') continue;
                return ch is '.' or '!' or '?' or '…' or ':' or ';';
            }
            return false;
        }

        private static bool SizeDiffers(PdfLine a, PdfLine b) =>
            Math.Abs(a.Size - b.Size) > 0.08 * Math.Max(a.Size, b.Size);

        /// <summary>Обычный шаг между строками потока и размер шрифта, для которого он измерен.</summary>
        private double Lead(List<PdfLine> flow, out double size)
        {
            size = 0;
            var steps = new List<(double Step, double Size)>();
            for (var i = 1; i < flow.Count; i++)
                if (!SizeDiffers(flow[i - 1], flow[i])) steps.Add((flow[i - 1].Base - flow[i].Base, flow[i].Size));
            if (steps.Count < 4 && _bodyLead > 0)
            {
                // Строк слишком мало, чтобы судить по ним самим: берём шаг всего документа.
                size = _bodySize;
                return _bodyLead;
            }
            if (steps.Count == 0) return 0;
            steps.Sort((a, b) => a.Step.CompareTo(b.Step));
            // Нижняя треть: шаг внутри абзаца, а не между абзацами.
            var usual = steps[(steps.Count - 1) / 3];
            size = usual.Size;
            return usual.Step;
        }

        /// <summary>Правый край, у которого текст потока переносится на новую строку.</summary>
        private double RightEdge(List<PdfLine> flow)
        {
            if (flow.Count < 6) return _rightEdge;
            var size = flow[0].Size;
            var max = flow.Max(l => l.Right);
            // Узкая колонка: большинство строк доходит до её собственного края.
            var near = flow.Count(l => l.Right >= max - 2.5 * size);
            return near >= flow.Count * 0.6 && max < _rightEdge - 4 * size ? max : Math.Max(max, _rightEdge);
        }

        private void Prose(List<PdfLine> flow)
        {
            var lead = Lead(flow, out var leadSize);
            var edge = RightEdge(flow);
            PdfPara? para = null;
            for (var i = 0; i < flow.Count; i++)
            {
                var line = flow[i];
                var size = line.Size;
                var marker = line.Dot || PdfBulletRegex().IsMatch(line.Value) || PdfMarkerRegex().IsMatch(line.Value);

                if (i == 0)
                {
                    // Поток начался: это продолжение абзаца с прошлой страницы или колонки?
                    if (_open is { } open && !marker && open.LastFull
                        && !EndsSentence(open.Text.ToString())
                        && !SizeDiffers(open.Last, line) && open.Last.AllBold == line.AllBold)
                    {
                        para = open;
                        Append(para, line);
                        // В новой колонке (на новой странице) левый край у абзаца свой.
                        para.RestLeft = line.Left;
                    }
                    else
                    {
                        para = Start(line, space: true, marker);
                    }
                    continue;
                }

                var prev = flow[i - 1];
                var step = prev.Base - line.Base;
                // Шаг заметно больше обычного — между абзацами. Обычный шаг меняется вместе
                // со шрифтом: у крупного заголовка в две строки он больше, у сноски меньше.
                var larger = Math.Max(size, prev.Size);
                var scale = leadSize > 0 ? larger / leadSize : 1;
                var gap = lead > 0 ? step > lead * scale * 1.25 + 0.5 : step > 1.9 * larger;
                var style = SizeDiffers(prev, line) || prev.AllBold != line.AllBold;
                // Первое слово строки поместилось бы в конце предыдущей — значит, перенос сделал автор.
                // У крупного заголовка, перенесённого на вторую строку, правый край свой — его не проверяем.
                var title = size >= _bodySize * 1.15 && step <= 1.6 * size;
                var forced = !title && prev.Right + 0.3 * size + line.FirstWordWidth < edge - 0.3 * size;
                var indent = para!.Lines == 1
                    ? !para.Marker && line.Left > para.First.Left + 0.9 * size
                    : Math.Abs(line.Left - para.RestLeft) > 0.9 * size;

                Trace($"    step {step:0.0} lead {lead:0.0} edge {edge:0.0}:{(gap ? " gap" : "")}{(style ? " style" : "")}{(marker ? " marker" : "")}{(forced ? " forced" : "")}{(indent ? " indent" : "")} | {line.Value}");
                if (gap || style || marker || forced || indent || line.Leader || prev.Leader)
                    para = Start(line, space: gap || style, marker);
                else
                    Append(para, line);
            }

            if (para is not null)
            {
                var last = flow[^1];
                para.LastFull = last.Right >= edge - 2.5 * last.Size;
                _open = para;
            }
        }

        private PdfPara Start(PdfLine line, bool space, bool marker)
        {
            var para = new PdfPara { First = line, Last = line, Lines = 1, Space = space, Marker = marker };
            var text = line.Value;
            var bullet = PdfBulletRegex().Match(text);
            if (bullet.Success && bullet.Length < text.Length)
            {
                para.Bullet = true;
                text = "•  " + text[bullet.Length..];
            }
            else if (line.Dot)
            {
                para.Bullet = true;
                text = "•  " + text;
            }
            para.Text.Append(text);
            para.SizeSum = line.Size;
            para.AllBold = line.AllBold;
            _paras.Add(para);
            return para;
        }

        private static void Append(PdfPara para, PdfLine line)
        {
            Join(para.Text, line.Value);
            if (para.Lines == 1) para.RestLeft = line.Left;
            para.Lines++;
            para.Last = line;
            para.SizeSum += line.Size;
            para.AllBold &= line.AllBold;
        }

        /// <summary>Склеивает строки абзаца: перенос слова по слогам убирается.</summary>
        private static void Join(StringBuilder text, string next)
        {
            if (text.Length == 0)
            {
                text.Append(next);
                return;
            }
            var last = text[^1];
            if (last == '\u00AD')
            {
                text.Length--;
                text.Append(next);
                return;
            }
            if (last == '-' && text.Length >= 2 && char.IsLetter(text[^2]) && next.Length > 0 && char.IsLower(next[0]))
            {
                // «кто-\nто», «из-\nза», «по-\nрусски» — дефис настоящий, его оставляем.
                var tail = next.Split(' ', 2)[0].TrimEnd('.', ',', '!', '?', ':', ';', ')', '»');
                var start = text.Length - 2;
                while (start > 0 && char.IsLetter(text[start - 1])) start--;
                var head = text.ToString(start, text.Length - 1 - start).ToLowerInvariant();
                var keep = tail is "то" or "либо" or "нибудь" or "таки" or "ка" or "за" or "под" or "де"
                           || head is "по" or "кое" or "во" or "в" or "из";
                if (!keep) text.Length--;
                text.Append(next);
                return;
            }
            text.Append(' ').Append(next);
        }

        private void TableRow(List<List<PdfLine>> row)
        {
            var para = new PdfPara { First = row[0][0], Last = row[^1][^1], Lines = 1, Row = true, AllBold = false };
            var cell = new StringBuilder();
            for (var i = 0; i < row.Count; i++)
            {
                cell.Clear();
                foreach (var line in row[i]) Join(cell, line.Value);
                if (i > 0) para.Text.Append(CellSeparator);
                para.Text.Append(cell);
            }
            para.SizeSum = row[0][0].Size;
            // Первая строка таблицы отделяется от текста, остальные идут плотно.
            para.Space = _paras.Count > 0 && !_paras[^1].Row;
            _paras.Add(para);
            _open = null;
        }

        private void Close() => _open = null;
    }
}
