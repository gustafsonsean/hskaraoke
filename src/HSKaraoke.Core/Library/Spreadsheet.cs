using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace HSKaraoke.Core.Library;

/// <summary>One worksheet to write: a header row, data rows and which columns are read-only (shaded).</summary>
public sealed record SheetData(string Name, IReadOnlyList<string> Header, IReadOnlyList<IReadOnlyList<object?>> Rows)
{
    /// <summary>Zero-based columns drawn grey to show they are ignored on import.</summary>
    public IReadOnlySet<int> ReadOnlyColumns { get; init; } = new HashSet<int>();

    /// <summary>Column widths in characters; missing entries use a default.</summary>
    public IReadOnlyList<double> Widths { get; init; } = [];
}

/// <summary>Problem with an uploaded spreadsheet that the user can fix (wrong file type, damaged file…).</summary>
public sealed class SpreadsheetException : Exception
{
    public SpreadsheetException() : base("The spreadsheet could not be read.") { }
    public SpreadsheetException(string message) : base(message) { }
    public SpreadsheetException(string message, Exception inner) : base(message, inner) { }
}

/// <summary>
/// Just enough of the .xlsx format (and CSV) for the library round trip, with no third-party package.
/// Writes plain inline-string and number cells; reads what Excel, LibreOffice, Google Sheets and
/// openpyxl save (shared strings, inline strings, numbers, booleans).
/// </summary>
public static class Spreadsheet
{
    /// <summary>Largest uncompressed part we will read, against zip bombs.</summary>
    private const long MaxPartBytes = 64L * 1024 * 1024;
    public const int MaxRows = 20_000;
    private const int MaxColumns = 200;
    private static readonly char[] CsvSeparators = [',', ';', '\t'];

    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    // ---- Writing ---------------------------------------------------------------------------------

    public static void WriteXlsx(Stream output, IReadOnlyList<SheetData> sheets)
    {
        ArgumentNullException.ThrowIfNull(sheets);
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);

        var types = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>""");
        var workbook = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>""");
        var rels = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">""");
        for (var i = 1; i <= sheets.Count; i++)
        {
            types.Append(CultureInfo.InvariantCulture, $"""<Override PartName="/xl/worksheets/sheet{i}.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>""");
            workbook.Append(CultureInfo.InvariantCulture, $"""<sheet name="{Attr(sheets[i - 1].Name)}" sheetId="{i}" r:id="rId{i}"/>""");
            rels.Append(CultureInfo.InvariantCulture, $"""<Relationship Id="rId{i}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet{i}.xml"/>""");
        }
        rels.Append(CultureInfo.InvariantCulture, $"""<Relationship Id="rId{sheets.Count + 1}" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");

        Put(zip, "[Content_Types].xml", types.Append("</Types>").ToString());
        Put(zip, "_rels/.rels", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
        Put(zip, "xl/workbook.xml", workbook.Append("</sheets></workbook>").ToString());
        Put(zip, "xl/_rels/workbook.xml.rels", rels.ToString());
        // Styles: 0 normal, 1 bold header, 2 grey read-only, 3 wrapped text.
        Put(zip, "xl/styles.xml", """<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts><fills count="4"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFE7E9EE"/><bgColor indexed="64"/></patternFill></fill><fill><patternFill patternType="solid"><fgColor rgb="FFD9E7FF"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="4"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="0" fontId="1" fillId="3" borderId="0" xfId="0" applyFont="1" applyFill="1"/><xf numFmtId="0" fontId="0" fillId="2" borderId="0" xfId="0" applyFill="1"/><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment wrapText="1" vertical="top"/></xf></cellXfs></styleSheet>""");

        for (var i = 0; i < sheets.Count; i++) Put(zip, $"xl/worksheets/sheet{i + 1}.xml", SheetXml(sheets[i]));
    }

    private static string SheetXml(SheetData sheet)
    {
        var sb = new StringBuilder("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""");
        sb.Append("""<sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews><cols>""");
        for (var c = 0; c < sheet.Header.Count; c++)
        {
            var width = c < sheet.Widths.Count ? sheet.Widths[c] : 16;
            sb.Append(CultureInfo.InvariantCulture, $"""<col min="{c + 1}" max="{c + 1}" width="{width}" customWidth="1"/>""");
        }
        sb.Append("</cols><sheetData>");
        AppendRow(sb, 1, sheet.Header.Cast<object?>().ToList(), _ => 1);
        for (var r = 0; r < sheet.Rows.Count; r++)
            AppendRow(sb, r + 2, sheet.Rows[r], c => sheet.ReadOnlyColumns.Contains(c) ? 2 : sheet.Widths.Count > c && sheet.Widths[c] >= 60 ? 3 : 0);
        sb.Append("</sheetData>");
        if (sheet.Rows.Count > 0 && sheet.Header.Count > 1)
            sb.Append(CultureInfo.InvariantCulture, $"""<autoFilter ref="A1:{ColumnName(sheet.Header.Count - 1)}{sheet.Rows.Count + 1}"/>""");
        return sb.Append("</worksheet>").ToString();
    }

    private static void AppendRow(StringBuilder sb, int row, IReadOnlyList<object?> cells, Func<int, int> style)
    {
        sb.Append(CultureInfo.InvariantCulture, $"""<row r="{row}">""");
        for (var c = 0; c < cells.Count; c++)
        {
            var reference = ColumnName(c) + row.ToString(CultureInfo.InvariantCulture);
            var s = style(c);
            var styleAttr = s == 0 ? "" : $" s=\"{s}\"";
            switch (cells[c])
            {
                case null:
                    if (s != 0) sb.Append(CultureInfo.InvariantCulture, $"""<c r="{reference}"{styleAttr}/>""");
                    break;
                case int or long or double or decimal:
                    sb.Append(CultureInfo.InvariantCulture, $"""<c r="{reference}"{styleAttr}><v>{Convert.ToString(cells[c], CultureInfo.InvariantCulture)}</v></c>""");
                    break;
                default:
                    var text = Convert.ToString(cells[c], CultureInfo.InvariantCulture) ?? "";
                    sb.Append(CultureInfo.InvariantCulture, $"""<c r="{reference}" t="inlineStr"{styleAttr}><is><t xml:space="preserve">{Text(text)}</t></is></c>""");
                    break;
            }
        }
        sb.Append("</row>");
    }

    private static void Put(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        w.Write(content);
    }

    private static string ColumnName(int index)
    {
        var name = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }

    /// <summary>XML-escapes and drops characters XML 1.0 can't carry.</summary>
    private static string Text(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
        {
            if (ch < 0x20 && ch is not ('\t' or '\n' or '\r')) continue;
            if (ch is '\uFFFE' or '\uFFFF') continue;
            sb.Append(ch switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", _ => ch.ToString() });
        }
        return sb.ToString();
    }

    private static string Attr(string s) => Text(s).Replace("\"", "&quot;", StringComparison.Ordinal);

    // ---- Reading ---------------------------------------------------------------------------------

    /// <summary>
    /// Reads the sheet called <paramref name="sheetName"/> (else the first sheet) of an .xlsx file, or a CSV file.
    /// Returns rows of cell text; row 0 is the header. Trailing empty rows are dropped.
    /// </summary>
    public static IReadOnlyList<string[]> Read(Stream input, string sheetName)
    {
        ArgumentNullException.ThrowIfNull(input);
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        var bytes = buffer.ToArray();
        if (bytes.Length >= 2 && bytes[0] == 'P' && bytes[1] == 'K') return ReadXlsx(bytes, sheetName);
        if (bytes.Length >= 8 && bytes[0] == 0xD0 && bytes[1] == 0xCF)
            throw new SpreadsheetException("That is an old .xls file. Save it as .xlsx (Excel Workbook) or .csv and try again.");
        return ReadCsv(Encoding.UTF8.GetString(bytes));
    }

    private static List<string[]> ReadXlsx(byte[] bytes, string sheetName)
    {
        try
        {
            using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            var workbook = Load(zip, "xl/workbook.xml") ?? throw new SpreadsheetException("That file is not an Excel workbook.");
            var wbRels = Load(zip, "xl/_rels/workbook.xml.rels");
            var sheets = workbook.Descendants(Main + "sheet").ToList();
            if (sheets.Count == 0) throw new SpreadsheetException("The workbook has no sheets.");
            var sheet = sheets.FirstOrDefault(s => string.Equals((string?)s.Attribute("name"), sheetName, StringComparison.OrdinalIgnoreCase)) ?? sheets[0];
            var relId = (string?)sheet.Attribute(Rel + "id");
            var target = wbRels?.Descendants(PkgRel + "Relationship").FirstOrDefault(r => (string?)r.Attribute("Id") == relId)?.Attribute("Target")?.Value
                         ?? "worksheets/sheet1.xml";
            var path = target.StartsWith('/') ? target[1..] : "xl/" + target;
            var sheetXml = Load(zip, path) ?? throw new SpreadsheetException("The workbook's sheet is missing.");

            var shared = Load(zip, "xl/sharedStrings.xml")?.Root?.Elements(Main + "si").Select(InlineText).ToList() ?? [];
            var rows = new List<string[]>();
            foreach (var row in sheetXml.Descendants(Main + "row"))
            {
                var index = int.TryParse((string?)row.Attribute("r"), NumberStyles.None, CultureInfo.InvariantCulture, out var r) ? r - 1 : rows.Count;
                if (index >= MaxRows + 1) throw new SpreadsheetException($"The sheet has more than {MaxRows} rows.");
                while (rows.Count < index) rows.Add([]);
                var cells = new List<string>();
                foreach (var c in row.Elements(Main + "c"))
                {
                    var col = CellColumn((string?)c.Attribute("r")) ?? cells.Count;
                    if (col >= MaxColumns) continue;
                    while (cells.Count < col) cells.Add("");
                    var value = (string?)c.Element(Main + "v") ?? "";
                    cells.Add((string?)c.Attribute("t") switch
                    {
                        "s" => int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var si) && si < shared.Count ? shared[si] : "",
                        "inlineStr" => c.Element(Main + "is") is { } inline ? InlineText(inline) : "",
                        "b" => value == "1" ? "TRUE" : "FALSE",
                        "e" => "",
                        _ => value,
                    });
                }
                if (rows.Count == index) rows.Add([.. cells]);
                else rows[index] = [.. cells];
            }
            return Trim(rows);
        }
        catch (InvalidDataException ex) { throw new SpreadsheetException("That file is damaged or not an Excel workbook.", ex); }
        catch (XmlException ex) { throw new SpreadsheetException("That file is damaged or not an Excel workbook.", ex); }
    }

    private static XDocument? Load(ZipArchive zip, string name)
    {
        var entry = zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase));
        if (entry is null) return null;
        if (entry.Length > MaxPartBytes) throw new SpreadsheetException("The workbook is too large.");
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader);
    }

    /// <summary>Text of a shared string or inline string: either one &lt;t&gt; or rich-text runs.</summary>
    private static string InlineText(XElement e) =>
        string.Concat(e.Elements(Main + "t").Select(t => t.Value)
            .Concat(e.Elements(Main + "r").SelectMany(r => r.Elements(Main + "t")).Select(t => t.Value)));

    private static int? CellColumn(string? reference)
    {
        if (string.IsNullOrEmpty(reference)) return null;
        var col = 0;
        var i = 0;
        for (; i < reference.Length && char.IsAsciiLetter(reference[i]); i++) col = col * 26 + (char.ToUpperInvariant(reference[i]) - 'A' + 1);
        return i == 0 ? null : col - 1;
    }

    /// <summary>RFC 4180 CSV; also accepts ';' or tab separated files (picked from the header line).</summary>
    public static List<string[]> ReadCsv(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length > 0 && text[0] == '\uFEFF') text = text[1..];
        var firstLine = text.Split('\n', 2)[0];
        var sep = CsvSeparators.MaxBy(c => firstLine.Count(x => x == c));
        var rows = new List<string[]>();
        var row = new List<string>();
        var cell = new StringBuilder();
        var quoted = false;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quoted)
            {
                if (ch == '"' && i + 1 < text.Length && text[i + 1] == '"') { cell.Append('"'); i++; }
                else if (ch == '"') quoted = false;
                else cell.Append(ch);
            }
            else if (ch == '"' && cell.Length == 0) quoted = true;
            else if (ch == sep) { row.Add(cell.ToString()); cell.Clear(); }
            else if (ch is '\n' or '\r')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(cell.ToString()); cell.Clear();
                rows.Add([.. row]); row.Clear();
                if (rows.Count > MaxRows + 1) throw new SpreadsheetException($"The file has more than {MaxRows} rows.");
            }
            else cell.Append(ch);
        }
        if (cell.Length > 0 || row.Count > 0) { row.Add(cell.ToString()); rows.Add([.. row]); }
        return Trim(rows);
    }

    private static List<string[]> Trim(List<string[]> rows)
    {
        while (rows.Count > 0 && rows[^1].All(string.IsNullOrWhiteSpace)) rows.RemoveAt(rows.Count - 1);
        return rows;
    }
}
