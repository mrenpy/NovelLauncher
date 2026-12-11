using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace NovelLauncher.Helpers;

// Документы Word (.docx). Это архив zip с разметкой XML, поэтому читается
// средствами .NET: ни Word, ни сторонние библиотеки не нужны. Из документа
// берётся текст: абзацы, заголовки, списки с их номерами, ссылки и таблицы
// (строка таблицы — одна строка текста). Картинки и оформление не переносятся.
public static partial class GuideDocument
{
    /// <summary>Разметка документа крупнее этого не разбирается (слабый ноутбук).</summary>
    private const long MaxDocxXmlBytes = 24L * 1024 * 1024;

    /// <summary>Больше этого текста из документа не показываем.</summary>
    private const int MaxDocumentChars = 4 * 1024 * 1024;

    private const string DocxBroken = "Не удалось прочитать документ: файл повреждён или это не DOCX.";

    private static List<GuideLine> LoadDocx(string path, out bool truncated)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            var reader = new DocxReader(zip);
            var lines = reader.Read();
            truncated = reader.Truncated;
            return lines;
        }
        catch (GuideReadException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or NotSupportedException
                                       or FormatException or InvalidOperationException)
        {
            throw new GuideReadException(DocxBroken, ex);
        }
    }

    private sealed class DocxReader
    {
        private const string TypeDocument = "/officeDocument";
        private const string TypeStyles = "/styles";
        private const string TypeNumbering = "/numbering";

        /// <summary>В ячейке больше строк — это не таблица, а вёрстка страницы в таблице.</summary>
        private const int MaxCellLines = 3;

        /// <summary>Максимальная глубина вложенности XML при обходе (защита от StackOverflowException).</summary>
        private const int MaxXmlDepth = 64;

        private readonly ZipArchive _zip;
        private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DocxStyle> _styles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, DocxNum> _nums = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<int, DocxLevel>> _abstractNums = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int[]> _counters = new(StringComparer.Ordinal);
        private readonly HashSet<string> _startedNums = new(StringComparer.Ordinal);
        private readonly List<DocxField> _fields = new();
        private string? _defaultStyle;
        private int _defaultBefore;
        private int _defaultAfter;
        private int _chars;

        public DocxReader(ZipArchive zip) => _zip = zip;

        public bool Truncated { get; private set; }

        public List<GuideLine> Read()
        {
            var documentPath = FindPart(string.Empty, TypeDocument) ?? "word/document.xml";
            var document = LoadXml(documentPath) ?? throw new GuideReadException(DocxBroken);

            var rels = LoadXml(RelsPath(documentPath));
            if (rels?.Root is not null)
            {
                foreach (var rel in rels.Root.Elements())
                {
                    var id = Attr(rel, "Id");
                    var target = Attr(rel, "Target");
                    if (id is null || target is null) continue;
                    if (string.Equals(Attr(rel, "TargetMode"), "External", StringComparison.OrdinalIgnoreCase))
                        _links[id] = target;
                }
            }

            LoadStyles(LoadXml(FindPart(documentPath, TypeStyles) ?? "word/styles.xml"));
            LoadNumbering(LoadXml(FindPart(documentPath, TypeNumbering) ?? "word/numbering.xml"));

            var body = document.Root?.Elements().FirstOrDefault(e => e.Name.LocalName == "body")
                       ?? throw new GuideReadException(DocxBroken);
            var blocks = new List<DocxBlock>();
            Body(body, blocks);
            return ToLines(blocks);
        }

        // ---- части архива

        private static string RelsPath(string part)
        {
            var slash = part.LastIndexOf('/');
            return slash < 0 ? "_rels/" + part + ".rels" : part[..slash] + "/_rels/" + part[(slash + 1)..] + ".rels";
        }

        /// <summary>Путь части, на которую ссылается <paramref name="from"/> связью нужного вида.</summary>
        private string? FindPart(string from, string typeSuffix)
        {
            var rels = LoadXml(from.Length == 0 ? "_rels/.rels" : RelsPath(from));
            if (rels?.Root is null) return null;
            foreach (var rel in rels.Root.Elements())
            {
                var type = Attr(rel, "Type");
                var target = Attr(rel, "Target");
                if (type is null || target is null || !type.EndsWith(typeSuffix, StringComparison.Ordinal)) continue;
                if (target.StartsWith('/')) return target.TrimStart('/');
                var slash = from.LastIndexOf('/');
                return Normalize(slash < 0 ? target : from[..slash] + "/" + target);
            }
            return null;
        }

        private static string Normalize(string path)
        {
            var parts = new List<string>();
            foreach (var part in path.Split('/'))
            {
                if (part.Length == 0 || part == ".") continue;
                if (part == "..")
                {
                    if (parts.Count > 0) parts.RemoveAt(parts.Count - 1);
                }
                else parts.Add(part);
            }
            return string.Join('/', parts);
        }

        private XDocument? LoadXml(string path)
        {
            var entry = _zip.GetEntry(path)
                        ?? _zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, path, StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            if (entry.Length > MaxDocxXmlBytes)
                throw new GuideReadException("Документ слишком большой, чтобы показать его здесь.");

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                // Заявленному в архиве размеру не верим: распаковка ограничена и здесь.
                MaxCharactersInDocument = MaxDocxXmlBytes
            };
            using var stream = entry.Open();
            using var reader = XmlReader.Create(stream, settings);
            return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }

        // Имена сравниваются без пространства имён: у «строгого» варианта формата оно другое.
        private static string? Attr(XElement element, string name)
        {
            foreach (var attribute in element.Attributes())
                if (attribute.Name.LocalName == name) return attribute.Value;
            return null;
        }

        private static XElement? Child(XElement? element, string name)
        {
            if (element is null) return null;
            foreach (var child in element.Elements())
                if (child.Name.LocalName == name) return child;
            return null;
        }

        private static int? IntAttr(XElement? element, string name) =>
            element is not null && int.TryParse(Attr(element, name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                ? value
                : null;

        /// <summary>Включён ли признак вида &lt;w:b/&gt; или &lt;w:b w:val="0"/&gt;.</summary>
        private static bool IsOn(XElement? element)
        {
            if (element is null) return false;
            var value = Attr(element, "val");
            return value is null || (value != "0" && !value.Equals("false", StringComparison.OrdinalIgnoreCase));
        }

        // ---- стили

        private sealed class DocxStyle
        {
            public string Name = string.Empty;
            public string? BasedOn;
            public int? Outline;
            public string? NumId;
            public int? Level;
            public int? Before;
            public int? After;
            public bool Contextual;
        }

        private void LoadStyles(XDocument? styles)
        {
            if (styles?.Root is null) return;
            foreach (var element in styles.Root.Elements())
            {
                switch (element.Name.LocalName)
                {
                    case "docDefaults":
                    {
                        var spacing = Child(Child(Child(element, "pPrDefault"), "pPr"), "spacing");
                        _defaultBefore = IntAttr(spacing, "before") ?? 0;
                        _defaultAfter = IntAttr(spacing, "after") ?? 0;
                        break;
                    }
                    case "style":
                    {
                        var id = Attr(element, "styleId");
                        if (id is null || Attr(element, "type") is not (null or "paragraph")) break;
                        var pPr = Child(element, "pPr");
                        var numPr = Child(pPr, "numPr");
                        var spacing = Child(pPr, "spacing");
                        _styles[id] = new DocxStyle
                        {
                            Name = (Child(element, "name") is { } name ? Attr(name, "val") ?? string.Empty : string.Empty)
                                .Trim().ToLowerInvariant(),
                            BasedOn = Child(element, "basedOn") is { } based ? Attr(based, "val") : null,
                            Outline = IntAttr(Child(pPr, "outlineLvl"), "val"),
                            NumId = numPr is null ? null : Attr(Child(numPr, "numId") ?? numPr, "val"),
                            Level = IntAttr(Child(numPr, "ilvl"), "val"),
                            Before = IntAttr(spacing, "before"),
                            After = IntAttr(spacing, "after"),
                            Contextual = IsOn(Child(pPr, "contextualSpacing"))
                        };
                        // Стиль по умолчанию: его получают абзацы без своего стиля.
                        if (Attr(element, "default") is "1" or "true" or "on") _defaultStyle = id;
                        break;
                    }
                }
            }
        }

        /// <summary>Стиль и те, на которых он основан (от частного к общему).</summary>
        private IEnumerable<DocxStyle> StyleChain(string? id)
        {
            for (var depth = 0; id is not null && depth < 12 && _styles.TryGetValue(id, out var style); depth++)
            {
                yield return style;
                id = style.BasedOn;
            }
        }

        private static bool IsHeadingName(string name) =>
            name is "title" or "subtitle"
            || name.StartsWith("heading ", StringComparison.Ordinal)
            || name.StartsWith("заголовок ", StringComparison.Ordinal);

        // ---- нумерация списков

        private sealed class DocxLevel
        {
            public int Start = 1;
            public string Format = "decimal";
            public string Text = string.Empty;
            public bool Legal;
        }

        private sealed class DocxNum
        {
            public string Abstract = string.Empty;
            public Dictionary<int, int> StartOverrides = new();
            public Dictionary<int, DocxLevel> LevelOverrides = new();
        }

        private static DocxLevel ReadLevel(XElement lvl) => new()
        {
            Start = IntAttr(Child(lvl, "start"), "val") ?? 1,
            Format = Child(lvl, "numFmt") is { } fmt ? Attr(fmt, "val") ?? "decimal" : "decimal",
            Text = Child(lvl, "lvlText") is { } text ? Attr(text, "val") ?? string.Empty : string.Empty,
            Legal = IsOn(Child(lvl, "isLgl"))
        };

        private void LoadNumbering(XDocument? numbering)
        {
            if (numbering?.Root is null) return;
            foreach (var element in numbering.Root.Elements())
            {
                if (element.Name.LocalName == "abstractNum")
                {
                    var id = Attr(element, "abstractNumId");
                    if (id is null) continue;
                    var levels = new Dictionary<int, DocxLevel>();
                    foreach (var lvl in element.Elements().Where(e => e.Name.LocalName == "lvl"))
                        if (IntAttr(lvl, "ilvl") is { } index) levels[index] = ReadLevel(lvl);
                    _abstractNums[id] = levels;
                }
                else if (element.Name.LocalName == "num")
                {
                    var id = Attr(element, "numId");
                    var abstractId = Child(element, "abstractNumId") is { } a ? Attr(a, "val") : null;
                    if (id is null || abstractId is null) continue;
                    var num = new DocxNum { Abstract = abstractId };
                    foreach (var over in element.Elements().Where(e => e.Name.LocalName == "lvlOverride"))
                    {
                        if (IntAttr(over, "ilvl") is not { } index) continue;
                        if (IntAttr(Child(over, "startOverride"), "val") is { } start) num.StartOverrides[index] = start;
                        if (Child(over, "lvl") is { } lvl) num.LevelOverrides[index] = ReadLevel(lvl);
                    }
                    _nums[id] = num;
                }
            }
        }

        /// <summary>Метка пункта списка («•», «3.», «2.1») и сдвиг его счётчика.</summary>
        private string? ListLabel(string numId, int level, out bool bullet)
        {
            bullet = true;
            if (numId == "0") return null;          // «без списка»
            level = Math.Clamp(level, 0, 8);
            if (!_nums.TryGetValue(numId, out var num) || !_abstractNums.TryGetValue(num.Abstract, out var levels))
                return "•";

            DocxLevel LevelAt(int index) =>
                num.LevelOverrides.TryGetValue(index, out var over) ? over
                : levels.TryGetValue(index, out var own) ? own
                : new DocxLevel();

            // Списки с одним описанием продолжают общий счёт; новый список начинается
            // с переопределения начального номера.
            if (!_counters.TryGetValue(num.Abstract, out var counters))
            {
                counters = new int[9];
                for (var i = 0; i < counters.Length; i++) counters[i] = LevelAt(i).Start - 1;
                _counters[num.Abstract] = counters;
            }
            if (_startedNums.Add(numId))
                foreach (var (index, start) in num.StartOverrides)
                    if (index is >= 0 and < 9) counters[index] = start - 1;

            counters[level]++;
            for (var i = level + 1; i < counters.Length; i++) counters[i] = LevelAt(i).Start - 1;

            var current = LevelAt(level);
            if (current.Format == "bullet") return "•";
            bullet = false;
            if (current.Format == "none" && current.Text.Length == 0) return string.Empty;

            var sb = new StringBuilder();
            var pattern = current.Text.Length > 0 ? current.Text : "%" + (level + 1) + ".";
            for (var i = 0; i < pattern.Length; i++)
            {
                if (pattern[i] == '%' && i + 1 < pattern.Length && pattern[i + 1] is >= '1' and <= '9')
                {
                    var index = pattern[i + 1] - '1';
                    var source = LevelAt(index);
                    var value = Math.Max(counters[index], source.Start);
                    sb.Append(FormatNumber(value, current.Legal && index != level ? "decimal" : source.Format));
                    i++;
                }
                else sb.Append(pattern[i]);
            }
            return sb.ToString().Trim();
        }

        private static string FormatNumber(int value, string format)
        {
            switch (format)
            {
                case "decimalZero": return value.ToString("00", CultureInfo.InvariantCulture);
                case "lowerLetter": return Letters(value, "abcdefghijklmnopqrstuvwxyz");
                case "upperLetter": return Letters(value, "ABCDEFGHIJKLMNOPQRSTUVWXYZ");
                case "russianLower": return Letters(value, "абвгдежзиклмнопрстуфхцчшщэюя");
                case "russianUpper": return Letters(value, "АБВГДЕЖЗИКЛМНОПРСТУФХЦЧШЩЭЮЯ");
                case "lowerRoman": return Roman(value).ToLowerInvariant();
                case "upperRoman": return Roman(value);
                case "bullet": return "•";
                case "none": return string.Empty;
                default: return value.ToString(CultureInfo.InvariantCulture);
            }
        }

        /// <summary>a, b, … z, aa, bb, … — так считает Word.</summary>
        private static string Letters(int value, string alphabet)
        {
            if (value < 1) return value.ToString(CultureInfo.InvariantCulture);
            var letter = alphabet[(value - 1) % alphabet.Length];
            return new string(letter, Math.Min((value - 1) / alphabet.Length + 1, 8));
        }

        private static string Roman(int value)
        {
            if (value is < 1 or > 3999) return value.ToString(CultureInfo.InvariantCulture);
            var sb = new StringBuilder();
            ReadOnlySpan<int> numbers = [1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1];
            string[] signs = ["M", "CM", "D", "CD", "C", "XC", "L", "XL", "X", "IX", "V", "IV", "I"];
            for (var i = 0; i < numbers.Length; i++)
                while (value >= numbers[i])
                {
                    sb.Append(signs[i]);
                    value -= numbers[i];
                }
            return sb.ToString();
        }

        // ---- содержимое

        private enum DocxKind { Text, Heading, Item, Row, Image, Blank }

        private sealed class DocxBlock
        {
            public DocxKind Kind;
            public string Text = string.Empty;
            public List<GuideLink> Links = new();
            public string? Style;
            public int Before;
            public int After;
            public bool Contextual;
            /// <summary>Первая строка таблицы или первый абзац её ячейки: перед ним нужен отступ.</summary>
            public bool Break;
        }

        private sealed class DocxField
        {
            public readonly StringBuilder Instruction = new();
            public bool InResult;
            public int ResultStart;
        }

        private sealed class DocxParagraph
        {
            public readonly StringBuilder Text = new();
            public readonly List<GuideLink> Links = new();
            public readonly List<XElement> Boxes = new();
            public bool HasImage;
        }

        /// <summary>Содержимое тела документа, ячейки таблицы или надписи.</summary>
        private void Body(XElement container, List<DocxBlock> blocks, int depth = 0)
        {
            if (depth > MaxXmlDepth || Truncated) return;
            foreach (var element in container.Elements())
            {
                if (Truncated) return;
                switch (element.Name.LocalName)
                {
                    case "p":
                        Paragraph(element, blocks, depth + 1);
                        break;
                    case "tbl":
                        Table(element, blocks, depth + 1);
                        break;
                    case "sdt":
                        if (Child(element, "sdtContent") is { } content) Body(content, blocks, depth + 1);
                        break;
                    case "customXml":
                    case "ins":
                    case "moveTo":
                        Body(element, blocks, depth + 1);
                        break;
                    case "AlternateContent":
                        if ((Child(element, "Choice") ?? Child(element, "Fallback")) is { } branch) Body(branch, blocks, depth + 1);
                        break;
                }
            }
        }

        private void Paragraph(XElement p, List<DocxBlock> blocks, int depth = 0)
        {
            if (depth > MaxXmlDepth || Truncated) return;
            var pPr = Child(p, "pPr");
            var styleId = Child(pPr, "pStyle") is { } ps ? Attr(ps, "val") : _defaultStyle;
            var chain = StyleChain(styleId).ToList();

            var para = new DocxParagraph();
            Inline(p, para, depth + 1);
            var text = Clean(para.Text.ToString());

            var block = new DocxBlock { Style = styleId, Links = para.Links };
            var spacing = Child(pPr, "spacing");
            block.Before = IntAttr(spacing, "before") ?? chain.Select(s => s.Before).FirstOrDefault(v => v is not null) ?? _defaultBefore;
            block.After = IntAttr(spacing, "after") ?? chain.Select(s => s.After).FirstOrDefault(v => v is not null) ?? _defaultAfter;
            block.Contextual = Child(pPr, "contextualSpacing") is { } ctx ? IsOn(ctx) : chain.Any(s => s.Contextual);

            if (text.Length == 0)
            {
                block.Kind = para.HasImage ? DocxKind.Image : DocxKind.Blank;
                blocks.Add(block);
            }
            else
            {
                // Номер списка: у абзаца или у его стиля.
                var numPr = Child(pPr, "numPr");
                var numId = numPr is not null
                    ? (Child(numPr, "numId") is { } n ? Attr(n, "val") : null)
                    : chain.Select(s => s.NumId).FirstOrDefault(v => v is not null);
                var level = IntAttr(Child(numPr, "ilvl"), "val")
                            ?? chain.Select(s => s.Level).FirstOrDefault(v => v is not null) ?? 0;
                string? label = null;
                var bullet = false;
                if (numId is not null) label = ListLabel(numId, level, out bullet);

                var outline = IntAttr(Child(pPr, "outlineLvl"), "val")
                              ?? chain.Select(s => s.Outline).FirstOrDefault(v => v is not null);
                var heading = outline is >= 0 and < 9 || chain.Any(s => IsHeadingName(s.Name));

                if (heading)
                {
                    block.Kind = DocxKind.Heading;
                    block.Text = string.IsNullOrEmpty(label) || bullet ? text : label + " " + text;
                }
                else if (label is not null)
                {
                    block.Kind = DocxKind.Item;
                    var indent = new string(' ', Math.Min(level * 3, 12));
                    block.Text = label.Length == 0 ? indent + text
                        : bullet ? indent + "•  " + text
                        : indent + label + " " + text;
                }
                else
                {
                    block.Kind = DocxKind.Text;
                    block.Text = text;
                }
                blocks.Add(block);

                _chars += block.Text.Length;
                if (_chars > MaxDocumentChars) Truncated = true;
            }

            // Надписи и фигуры с текстом, привязанные к абзацу, идут сразу после него —
            // отдельным куском, с отступами до и после.
            foreach (var box in para.Boxes)
            {
                var start = blocks.Count;
                Body(box, blocks, depth + 1);
                if (blocks.Count == start) continue;
                blocks[start].Break = true;
                blocks.Add(new DocxBlock { Kind = DocxKind.Blank });
            }
        }

        /// <summary>Текст абзаца: прогоны, ссылки, поля.</summary>
        private void Inline(XElement container, DocxParagraph para, int depth = 0)
        {
            if (depth > MaxXmlDepth) return;
            foreach (var element in container.Elements())
            {
                switch (element.Name.LocalName)
                {
                    case "r":
                        Run(element, para, depth + 1);
                        break;
                    case "hyperlink":
                    {
                        var start = para.Text.Length;
                        Inline(element, para, depth + 1);
                        if (Attr(element, "id") is { } id && _links.TryGetValue(id, out var url))
                            AddLink(para, url, start);
                        break;
                    }
                    case "fldSimple":
                    {
                        var start = para.Text.Length;
                        Inline(element, para, depth + 1);
                        if (FieldUrl(Attr(element, "instr")) is { } url) AddLink(para, url, start);
                        break;
                    }
                    case "ins":
                    case "moveTo":
                    case "smartTag":
                    case "customXml":
                    case "sdt":
                    case "sdtContent":
                    case "dir":
                    case "bdo":
                    case "oMath":
                    case "oMathPara":
                        Inline(element, para, depth + 1);
                        break;
                    case "AlternateContent":
                        if ((Child(element, "Choice") ?? Child(element, "Fallback")) is { } branch) Inline(branch, para, depth + 1);
                        break;
                }
            }
        }

        private void Run(XElement run, DocxParagraph para, int depth = 0)
        {
            if (depth > MaxXmlDepth) return;
            foreach (var element in run.Elements())
            {
                switch (element.Name.LocalName)
                {
                    case "t":
                        para.Text.Append(element.Value);
                        break;
                    case "tab":
                        para.Text.Append('\t');
                        break;
                    case "br":
                        if (Attr(element, "type") is null or "textWrapping") para.Text.Append('\n');
                        break;
                    case "cr":
                        para.Text.Append('\n');
                        break;
                    case "noBreakHyphen":
                        para.Text.Append('-');
                        break;
                    case "sym":
                        // Значок из символьного шрифта: текста в нём нет, кроме привычной точки списка.
                        if (Attr(element, "char") is { } code && code.EndsWith("B7", StringComparison.OrdinalIgnoreCase))
                            para.Text.Append('•');
                        break;
                    case "drawing":
                    case "pict":
                    case "object":
                        para.HasImage = true;
                        foreach (var box in element.Descendants().Where(e => e.Name.LocalName == "txbxContent"))
                            if (!box.Ancestors().Any(a => a.Name.LocalName == "Fallback"
                                                         && Child(a.Parent, "Choice") is not null))
                                para.Boxes.Add(box);
                        break;
                    case "AlternateContent":
                        if ((Child(element, "Choice") ?? Child(element, "Fallback")) is { } branch) Run(branch, para, depth + 1);
                        break;
                    case "fldChar":
                        FieldChar(Attr(element, "fldCharType"), para);
                        break;
                    case "instrText":
                        if (_fields.Count > 0 && !_fields[^1].InResult) _fields[^1].Instruction.Append(element.Value);
                        break;
                }
            }
        }

        /// <summary>Составное поле: «начало — инструкция — разделитель — результат — конец».</summary>
        private void FieldChar(string? type, DocxParagraph para)
        {
            switch (type)
            {
                case "begin":
                    _fields.Add(new DocxField());
                    break;
                case "separate":
                    if (_fields.Count > 0)
                    {
                        _fields[^1].InResult = true;
                        _fields[^1].ResultStart = para.Text.Length;
                    }
                    break;
                case "end":
                    if (_fields.Count == 0) break;
                    var field = _fields[^1];
                    _fields.RemoveAt(_fields.Count - 1);
                    if (field.InResult && FieldUrl(field.Instruction.ToString()) is { } url)
                        AddLink(para, url, Math.Min(field.ResultStart, para.Text.Length));
                    break;
            }
        }

        /// <summary>Адрес из инструкции поля: HYPERLINK "https://…".</summary>
        private static string? FieldUrl(string? instruction)
        {
            if (instruction is null) return null;
            var text = instruction.TrimStart();
            if (!text.StartsWith("HYPERLINK", StringComparison.OrdinalIgnoreCase)) return null;
            var open = text.IndexOf('"');
            var close = open < 0 ? -1 : text.IndexOf('"', open + 1);
            return close > open ? text[(open + 1)..close] : null;
        }

        private static void AddLink(DocxParagraph para, string url, int start)
        {
            if (!IsWebUrl(url) || para.Links.Exists(l => l.Url == url)) return;
            var title = Clean(para.Text.ToString(start, para.Text.Length - start));
            para.Links.Add(new GuideLink(title.Length > 0 && title != url ? Shorten(title, 48) : LinkTitle(url), url));
        }

        /// <summary>Пробелы и переносы в порядок: лишние убраны, табуляция — четыре пробела.</summary>
        private static string Clean(string text)
        {
            if (text.Length == 0) return text;
            var sb = new StringBuilder(text.Length);
            foreach (var line in text.Replace("\r", string.Empty).Replace('\u00A0', ' ').Replace("\u00AD", string.Empty).Split('\n'))
            {
                var trimmed = line.Trim(' ', '\t').Replace("\t", "    ");
                if (trimmed.Length == 0) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(trimmed);
            }
            return sb.ToString();
        }

        private void Table(XElement table, List<DocxBlock> blocks, int depth = 0)
        {
            if (depth > MaxXmlDepth || Truncated) return;
            var first = true;
            foreach (var row in table.Elements())
            {
                if (Truncated) return;
                var rowElement = row.Name.LocalName switch
                {
                    "tr" => row,
                    "sdt" => Child(Child(row, "sdtContent"), "tr"),
                    _ => null
                };
                if (rowElement is null) continue;

                var cells = new List<List<DocxBlock>>();
                foreach (var cell in rowElement.Elements())
                {
                    var cellElement = cell.Name.LocalName switch
                    {
                        "tc" => cell,
                        "sdt" => Child(Child(cell, "sdtContent"), "tc"),
                        _ => null
                    };
                    if (cellElement is null) continue;
                    var content = new List<DocxBlock>();
                    Body(cellElement, content, depth + 1);
                    content.RemoveAll(b => b.Kind == DocxKind.Blank);
                    cells.Add(content);
                }
                while (cells.Count > 0 && cells[^1].Count == 0) cells.RemoveAt(cells.Count - 1);
                if (cells.Count == 0 || cells.All(c => c.Count == 0)) continue;

                // Одна ячейка или длинное содержимое — это вёрстка, а не таблица: читаем подряд.
                if (cells.Count == 1 || cells.Any(c => c.Count > MaxCellLines || c.Any(b => b.Kind == DocxKind.Heading)))
                {
                    foreach (var cell in cells)
                    {
                        if (cell.Count == 0) continue;
                        cell[0].Break = true;
                        blocks.AddRange(cell);
                    }
                    first = false;
                    continue;
                }

                var line = new DocxBlock { Kind = DocxKind.Row, Break = first };
                var sb = new StringBuilder();
                for (var i = 0; i < cells.Count; i++)
                {
                    if (i > 0) sb.Append("  |  ");
                    var length = sb.Length;
                    foreach (var part in cells[i])
                    {
                        var text = part.Kind == DocxKind.Image ? string.Empty : part.Text.Trim().Replace('\n', ' ');
                        if (text.Length == 0) continue;
                        // Абзацы одной ячейки: если первый не кончается знаком, ставим «;».
                        if (sb.Length > length)
                            sb.Append(sb[^1] is '.' or ',' or ';' or ':' or '!' or '?' or '…' ? " " : "; ");
                        sb.Append(text);
                    }
                    if (sb.Length == length) sb.Append('—');
                    foreach (var link in cells[i].SelectMany(b => b.Links))
                        if (!line.Links.Exists(l => l.Url == link.Url)) line.Links.Add(link);
                }
                line.Text = sb.ToString();
                blocks.Add(line);
                first = false;
            }
            // После таблицы обычный текст отделяется отступом.
            if (!first) blocks.Add(new DocxBlock { Kind = DocxKind.Blank });
        }

        // ---- абзацы для окна

        /// <summary>Отступы между абзацами повторяют документ: где автор их не делал, текст идёт плотно.</summary>
        private static List<GuideLine> ToLines(List<DocxBlock> blocks)
        {
            const int GapTwips = 100; // 5 пт: меньше — строки стоят вплотную

            var result = new List<GuideLine>(blocks.Count);
            DocxBlock? previous = null;
            var blank = false;
            foreach (var block in blocks)
            {
                if (block.Kind == DocxKind.Blank)
                {
                    blank = true;
                    continue;
                }
                if (block.Kind == DocxKind.Image)
                {
                    // Несколько картинок подряд — одна пометка.
                    if (previous is { Kind: DocxKind.Image }) continue;
                    block.Text = "[картинка]";
                }

                bool space;
                if (previous is null) space = false;
                else if (blank || block.Break || block.Kind == DocxKind.Heading) space = true;
                else if (block.Kind == DocxKind.Row && previous.Kind == DocxKind.Row) space = false;
                else if (block.Kind == DocxKind.Item && previous.Kind == DocxKind.Item) space = false;
                else if (block.Kind != previous.Kind) space = true;
                else if (block.Contextual && previous.Contextual && block.Style == previous.Style) space = false;
                else space = Math.Max(previous.After, block.Before) >= GapTwips;
                blank = false;

                var kind = block.Kind switch
                {
                    DocxKind.Heading => GuideBlock.Heading,
                    DocxKind.Item => GuideBlock.Bullet,
                    _ => GuideBlock.Text
                };
                result.Add(MakeLine(block.Text, kind, space, block.Links));
                previous = block;
            }
            return result;
        }
    }
}
