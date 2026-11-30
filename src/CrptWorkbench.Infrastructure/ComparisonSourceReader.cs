using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using Microsoft.Data.Sqlite;
using CrptWorkbench.Domain;

namespace CrptWorkbench.Infrastructure;

internal sealed class ComparisonSourceReader
{
    internal sealed record Row(long Number, string Value, int Columns);
    private const int MaxValue = 4096;
    private const string Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private long _expanded;
    private readonly char[] _textBuffer = new char[4096];

    internal static string Format(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".txt" => "txt", ".csv" => "csv", ".xlsx" => "xlsx",
        _ => throw new FormatException("Поддерживаются TXT, CSV и XLSX.")
    };

    internal static void Validate(ComparisonSource source, ComparisonSourceOptions options)
    {
        if (options.Format != source.Format || options.Column is < 1 or > 16384 || options.Delimiter is not (';' or ','))
            throw new FormatException("Неверные параметры источника.");
    }

    internal IReadOnlyList<(string Name, string Path)> Sheets(ZipArchive zip)
    {
        var relations = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var xml = OpenXml(zip, "xl/_rels/workbook.xml.rels"))
            while (xml.Read())
                if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "Relationship" && xml.GetAttribute("TargetMode") != "External")
                {
                    var id = xml.GetAttribute("Id"); var target = xml.GetAttribute("Target");
                    if (id is not null && target is not null)
                    {
                        if (relations.Count >= 16384) throw new FormatException("Слишком много частей XLSX.");
                        relations[id] = target;
                    }
                }
        var sheets = new List<(string Name, string Path)>();
        using var workbook = OpenXml(zip, "xl/workbook.xml");
        while (workbook.Read())
            if (workbook.NodeType == XmlNodeType.Element && workbook.LocalName == "sheet" && workbook.NamespaceURI == Main)
            {
                var name = workbook.GetAttribute("name") ?? "Лист";
                var id = workbook.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships");
                if (id is null || !relations.TryGetValue(id, out var target)) throw new FormatException("Не найден лист XLSX.");
                var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
                if (!path.StartsWith("xl/", StringComparison.Ordinal) || path.Contains("..", StringComparison.Ordinal) || path.Contains('\\'))
                    throw new FormatException("Неверный путь листа XLSX.");
                if (sheets.Count >= 1024) throw new FormatException("Слишком много листов XLSX.");
                sheets.Add((name, path));
            }
        if (sheets.Count == 0) throw new FormatException("В XLSX нет листов.");
        return sheets;
    }

    internal IEnumerable<Row> Read(string path, ComparisonSourceOptions options, string scratch, CancellationToken ct)
    {
        if (options.Format == "xlsx")
        {
            foreach (var row in ReadXlsx(path, options, scratch, ct)) yield return row;
            yield break;
        }
        using var input = File.OpenRead(path);
        using var reader = new StreamReader(input, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, bufferSize: 65536);
        foreach (var row in ReadText(reader, options, ct)) yield return row;
    }

    internal int InspectColumns(string path, string? sheetName, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(path);
        var sheets = Sheets(zip);
        var sheet = sheetName is null ? sheets[0] : sheets.FirstOrDefault(x => x.Name == sheetName);
        if (sheet.Path is null) throw new FormatException("Выбранный лист XLSX не найден.");
        using var xml = OpenXml(zip, sheet.Path);
        var rows = 0; var columns = 1; var previousColumn = 0;
        while (xml.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (xml.NodeType != XmlNodeType.Element || xml.NamespaceURI != Main) continue;
            if (xml.LocalName == "dimension" && xml.GetAttribute("ref") is { } dimension)
                columns = Math.Max(columns, ColumnNumber(dimension.Split(':')[^1]));
            if (xml.LocalName == "row")
            {
                previousColumn = 0;
                if (++rows > 20) break;
            }
            if (xml.LocalName == "c") columns = Math.Max(columns, CellColumn(xml.GetAttribute("r"), ref previousColumn));
        }
        return columns;
    }

    private static IEnumerable<Row> ReadText(TextReader reader, ComparisonSourceOptions options, CancellationToken ct)
    {
        var value = new StringBuilder();
        long row = 1; var column = 1; var quoted = false; var afterQuote = false; var fieldStart = true; var any = false; var first = true;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var raw = reader.Read();
            if (raw < 0)
            {
                if (quoted) throw new FormatException($"Строка {row}: незакрытые кавычки CSV.");
                if (any) yield return new(row, value.ToString(), column);
                yield break;
            }
            var c = (char)raw;
            if (first) { first = false; if (c == '\ufeff') continue; }
            any = true;
            if (options.Format == "csv")
            {
                if (quoted)
                {
                    if (c == '"')
                    {
                        if (reader.Peek() == '"') { reader.Read(); Append('"'); }
                        else { quoted = false; afterQuote = true; }
                    }
                    else Append(c);
                    continue;
                }
                if (c == '"' && fieldStart) { quoted = true; fieldStart = false; continue; }
                if (c == options.Delimiter)
                {
                    column++;
                    if (column > 16384) throw new FormatException($"Строка {row}: слишком много столбцов.");
                    fieldStart = true; afterQuote = false; continue;
                }
                if (c is not ('\r' or '\n') && (afterQuote || c == '"')) throw new FormatException($"Строка {row}: неверные кавычки CSV.");
            }
            if (c is '\r' or '\n')
            {
                if (c == '\r' && reader.Peek() == '\n') reader.Read();
                yield return new(row++, value.ToString(), column);
                value.Clear(); column = 1; any = false; fieldStart = true; afterQuote = false;
            }
            else { Append(c); fieldStart = false; }
        }
        void Append(char c)
        {
            if (options.Format == "txt" || column == options.Column)
            {
                if (value.Length >= MaxValue) throw new FormatException($"Строка {row}: значение длиннее {MaxValue} символов.");
                value.Append(c);
            }
        }
    }

    private IEnumerable<Row> ReadXlsx(string path, ComparisonSourceOptions options, string scratch, CancellationToken ct)
    {
        using var zip = ZipFile.OpenRead(path);
        var sheets = Sheets(zip);
        var sheet = options.Sheet is null ? sheets[0] : sheets.FirstOrDefault(x => x.Name == options.Sheet);
        if (sheet.Path is null) throw new FormatException("Выбранный лист XLSX не найден.");
        using var shared = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = scratch, Pooling = false }.ToString());
        shared.Open();
        using (var create = shared.CreateCommand()) { create.CommandText = "CREATE TABLE IF NOT EXISTS Shared(Id INTEGER PRIMARY KEY,Value TEXT NOT NULL); DELETE FROM Shared"; create.ExecuteNonQuery(); }
        if (zip.GetEntry("xl/sharedStrings.xml") is not null)
        {
            using var xml = OpenXml(zip, "xl/sharedStrings.xml");
            using var transaction = shared.BeginTransaction();
            using var insert = shared.CreateCommand(); insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO Shared VALUES($i,$v)";
            var pi = insert.Parameters.Add("$i", SqliteType.Integer); var pv = insert.Parameters.Add("$v", SqliteType.Text);
            long index = 0;
            while (xml.Read())
            {
                ct.ThrowIfCancellationRequested();
                if (xml.NodeType != XmlNodeType.Element || xml.LocalName != "si" || xml.NamespaceURI != Main) continue;
                using var subtree = xml.ReadSubtree();
                pi.Value = index++; pv.Value = ReadTexts(subtree, 4 * 1024 * 1024); insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }
        using var readTransaction = shared.BeginTransaction();
        using var lookup = shared.CreateCommand(); lookup.Transaction = readTransaction; lookup.CommandText = "SELECT Value FROM Shared WHERE Id=$i";
        var lookupId = lookup.Parameters.Add("$i", SqliteType.Integer);
        lookup.Prepare();
        using var sheetXml = OpenXml(zip, sheet.Path);
        long rowNumber = 0; var selected = ""; var columns = 0; var previousColumn = 0; var hasRow = false;
        while (sheetXml.Read())
        {
            ct.ThrowIfCancellationRequested();
            if (sheetXml.NamespaceURI != Main) continue;
            if (sheetXml.NodeType == XmlNodeType.Element && sheetXml.LocalName == "row")
            {
                rowNumber = long.TryParse(sheetXml.GetAttribute("r"), out var parsed) ? parsed : rowNumber + 1;
                selected = ""; columns = 0; previousColumn = 0; hasRow = true;
                if (sheetXml.IsEmptyElement) { yield return new(rowNumber, selected, columns); hasRow = false; }
            }
            else if (hasRow && sheetXml.NodeType == XmlNodeType.Element && sheetXml.LocalName == "c")
            {
                var col = CellColumn(sheetXml.GetAttribute("r"), ref previousColumn); columns = Math.Max(columns, col);
                if (col != options.Column) continue;
                var type = sheetXml.GetAttribute("t"); var formula = false; var rawValue = ""; var inline = new StringBuilder();
                using (var cell = sheetXml.ReadSubtree())
                    while (cell.Read())
                    {
                        if (cell.NodeType != XmlNodeType.Element || cell.NamespaceURI != Main) continue;
                        if (cell.LocalName == "f") formula = true;
                        else if (cell.LocalName is "v" or "t")
                        {
                            var isText = cell.LocalName == "t";
                            using var content = cell.ReadSubtree();
                            var text = ReadValue(content, MaxValue);
                            if (isText) inline.Append(text); else rawValue = text;
                            if (inline.Length > MaxValue) throw new FormatException($"Строка {rowNumber}: значение длиннее {MaxValue} символов.");
                        }
                    }
                if (options.SkipHeader && rowNumber == 1) { selected = ""; continue; }
                if (formula) throw new FormatException($"Строка {rowNumber}: формулы в выбранном столбце XLSX не поддерживаются.");
                if (type is null or "n" && rawValue.Length == 0 && inline.Length == 0) continue;
                selected = type switch
                {
                    "s" when long.TryParse(rawValue, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index >= 0 => Lookup(index),
                    "inlineStr" => Decode(inline.ToString()), "str" => Decode(rawValue),
                    _ => throw new FormatException($"Строка {rowNumber}: код в XLSX должен быть текстовой ячейкой.")
                };
                if (selected.Length > MaxValue) throw new FormatException($"Строка {rowNumber}: значение длиннее {MaxValue} символов.");
            }
            else if (hasRow && sheetXml.NodeType == XmlNodeType.EndElement && sheetXml.LocalName == "row")
            {
                yield return new(rowNumber, selected, columns); hasRow = false;
            }
        }
        string Lookup(long index)
        {
            lookupId.Value = index;
            return lookup.ExecuteScalar() as string ?? throw new FormatException($"Строка {rowNumber}: неверная общая строка XLSX.");
        }
    }

    internal static int ColumnNumber(string reference)
    {
        var result = 0;
        foreach (var c in reference)
        {
            if (c is < 'A' or > 'Z') break;
            result = result * 26 + c - 'A' + 1;
            if (result > 16384) throw new FormatException("Неверный столбец XLSX.");
        }
        return result;
    }
    private static int CellColumn(string? reference, ref int previousColumn)
    {
        var column = reference is null ? previousColumn + 1 : ColumnNumber(reference);
        if (column is < 1 or > 16384) throw new FormatException("Неверный столбец XLSX.");
        previousColumn = column;
        return column;
    }
    private XmlReader OpenXml(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new FormatException("В XLSX отсутствует обязательная часть.");
        var stream = new BudgetStream(entry.Open(), size => { _expanded += size; if (_expanded > 2L * 1024 * 1024 * 1024) throw new FormatException("Распакованные данные XLSX превышают 2 ГиБ."); });
        return XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, CloseInput = true, MaxCharactersInDocument = 2L * 1024 * 1024 * 1024, IgnoreComments = true });
    }
    private string ReadTexts(XmlReader xml, int max)
    {
        var value = new StringBuilder();
        while (xml.Read())
            if (xml.NodeType == XmlNodeType.Element && xml.LocalName == "t" && xml.NamespaceURI == Main)
            {
                using var subtree = xml.ReadSubtree(); value.Append(ReadValue(subtree, max - value.Length));
            }
        return Decode(value.ToString());
    }
    private string ReadValue(XmlReader xml, int max)
    {
        var value = new StringBuilder(); var buffer = _textBuffer;
        while (xml.Read())
            if (xml.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
            {
                int read;
                while ((read = xml.ReadValueChunk(buffer, 0, buffer.Length)) > 0)
                {
                    if (value.Length + read > max) throw new FormatException("Значение XLSX превышает допустимую длину.");
                    value.Append(buffer, 0, read);
                }
            }
        return value.ToString();
    }
    // Single replacement pass preserves escaped literal sequences (_x005F_x001D_).
    private static string Decode(string value) => Regex.Replace(value, "_x([0-9A-Fa-f]{4})_", m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString());

    private sealed class BudgetStream(Stream inner, Action<int> charge) : Stream
    {
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, count); charge(n); return n; }
        public override int Read(Span<byte> buffer) { var n = inner.Read(buffer); charge(n); return n; }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException(); public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); base.Dispose(disposing); }
    }
}
