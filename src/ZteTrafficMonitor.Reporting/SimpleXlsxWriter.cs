using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace ZteTrafficMonitor.Reporting;

/// <summary>
/// Minimal, dependency-free Office Open XML (.xlsx) writer: inline strings, numbers, bold
/// header rows, column widths and right-to-left sheets (for Arabic reports).
/// </summary>
public sealed class SimpleXlsxWriter
{
    public sealed class Sheet
    {
        internal Sheet(string name, bool rightToLeft)
        {
            Name = name;
            RightToLeft = rightToLeft;
        }

        public string Name { get; }

        public bool RightToLeft { get; }

        public List<object?[]> Rows { get; } = new();

        public HashSet<int> BoldRows { get; } = new();

        public List<double> ColumnWidths { get; } = new();

        public void AddHeader(params object?[] cells)
        {
            BoldRows.Add(Rows.Count);
            Rows.Add(cells);
        }

        public void AddRow(params object?[] cells) => Rows.Add(cells);

        public void AddBlank() => Rows.Add(Array.Empty<object?>());
    }

    private readonly List<Sheet> _sheets = new();

    public Sheet AddSheet(string name, bool rightToLeft = false)
    {
        var clean = new string(name.Where(c => c is not ('[' or ']' or ':' or '*' or '?' or '/' or '\\')).ToArray());
        if (clean.Length > 31)
        {
            clean = clean.Substring(0, 31);
        }

        if (clean.Length == 0)
        {
            clean = "Sheet" + (_sheets.Count + 1).ToString(CultureInfo.InvariantCulture);
        }

        var sheet = new Sheet(clean, rightToLeft);
        _sheets.Add(sheet);
        return sheet;
    }

    public void Save(string path)
    {
        if (_sheets.Count == 0)
        {
            AddSheet("Sheet1");
        }

        var dir = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        if (File.Exists(path))
        {
            File.Delete(path);
        }

        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        Write(zip, "[Content_Types].xml", ContentTypes());
        Write(zip, "_rels/.rels",
            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>"
            + "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">"
            + "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"xl/workbook.xml\"/>"
            + "</Relationships>");
        Write(zip, "xl/workbook.xml", Workbook());
        Write(zip, "xl/_rels/workbook.xml.rels", WorkbookRels());
        Write(zip, "xl/styles.xml", Styles());
        for (var i = 0; i < _sheets.Count; i++)
        {
            Write(zip, $"xl/worksheets/sheet{i + 1}.xml", SheetXml(_sheets[i]));
        }
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(content);
        stream.Write(bytes, 0, bytes.Length);
    }

    private string ContentTypes()
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">");
        sb.Append("<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>");
        sb.Append("<Default Extension=\"xml\" ContentType=\"application/xml\"/>");
        sb.Append("<Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/>");
        sb.Append("<Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/>");
        for (var i = 0; i < _sheets.Count; i++)
        {
            sb.Append($"<Override PartName=\"/xl/worksheets/sheet{i + 1}.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/>");
        }

        sb.Append("</Types>");
        return sb.ToString();
    }

    private string Workbook()
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets>");
        for (var i = 0; i < _sheets.Count; i++)
        {
            sb.Append($"<sheet name=\"{Escape(_sheets[i].Name)}\" sheetId=\"{i + 1}\" r:id=\"rId{i + 1}\"/>");
        }

        sb.Append("</sheets></workbook>");
        return sb.ToString();
    }

    private string WorkbookRels()
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">");
        for (var i = 0; i < _sheets.Count; i++)
        {
            sb.Append($"<Relationship Id=\"rId{i + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet\" Target=\"worksheets/sheet{i + 1}.xml\"/>");
        }

        sb.Append($"<Relationship Id=\"rId{_sheets.Count + 1}\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles\" Target=\"styles.xml\"/>");
        sb.Append("</Relationships>");
        return sb.ToString();
    }

    private static string Styles() =>
        "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>"
        + "<styleSheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"
        + "<numFmts count=\"1\"><numFmt numFmtId=\"164\" formatCode=\"#,##0.000\"/></numFmts>"
        + "<fonts count=\"2\"><font><sz val=\"11\"/><name val=\"Calibri\"/></font><font><b/><sz val=\"11\"/><name val=\"Calibri\"/></font></fonts>"
        + "<fills count=\"2\"><fill><patternFill patternType=\"none\"/></fill><fill><patternFill patternType=\"gray125\"/></fill></fills>"
        + "<borders count=\"1\"><border><left/><right/><top/><bottom/><diagonal/></border></borders>"
        + "<cellStyleXfs count=\"1\"><xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\"/></cellStyleXfs>"
        + "<cellXfs count=\"4\">"
        + "<xf numFmtId=\"0\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\"/>"
        + "<xf numFmtId=\"0\" fontId=\"1\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyFont=\"1\"/>"
        + "<xf numFmtId=\"164\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>"
        + "<xf numFmtId=\"3\" fontId=\"0\" fillId=\"0\" borderId=\"0\" xfId=\"0\" applyNumberFormat=\"1\"/>"
        + "</cellXfs>"
        + "<cellStyles count=\"1\"><cellStyle name=\"Normal\" xfId=\"0\" builtinId=\"0\"/></cellStyles>"
        + "</styleSheet>";

    private static string SheetXml(Sheet sheet)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>");
        sb.Append("<worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">");
        sb.Append("<sheetViews><sheetView workbookViewId=\"0\"");
        if (sheet.RightToLeft)
        {
            sb.Append(" rightToLeft=\"1\"");
        }

        sb.Append("/></sheetViews>");

        var maxCols = sheet.Rows.Count == 0 ? 0 : sheet.Rows.Max(r => r.Length);
        if (maxCols > 0)
        {
            sb.Append("<cols>");
            for (var c = 0; c < maxCols; c++)
            {
                var width = c < sheet.ColumnWidths.Count ? sheet.ColumnWidths[c] : 18;
                sb.Append($"<col min=\"{c + 1}\" max=\"{c + 1}\" width=\"{width.ToString("0.##", CultureInfo.InvariantCulture)}\" customWidth=\"1\"/>");
            }

            sb.Append("</cols>");
        }

        sb.Append("<sheetData>");
        for (var r = 0; r < sheet.Rows.Count; r++)
        {
            var row = sheet.Rows[r];
            sb.Append($"<row r=\"{r + 1}\">");
            var bold = sheet.BoldRows.Contains(r);
            for (var c = 0; c < row.Length; c++)
            {
                var value = row[c];
                if (value is null)
                {
                    continue;
                }

                var reference = ColumnName(c) + (r + 1).ToString(CultureInfo.InvariantCulture);
                switch (value)
                {
                    case int or long or short:
                        sb.Append($"<c r=\"{reference}\" s=\"{(bold ? 1 : 3)}\"><v>{Convert.ToInt64(value, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)}</v></c>");
                        break;
                    case double or float or decimal:
                        var d = Convert.ToDouble(value, CultureInfo.InvariantCulture);
                        if (double.IsNaN(d) || double.IsInfinity(d))
                        {
                            d = 0;
                        }

                        sb.Append($"<c r=\"{reference}\" s=\"{(bold ? 1 : 2)}\"><v>{d.ToString("R", CultureInfo.InvariantCulture)}</v></c>");
                        break;
                    default:
                        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                        sb.Append($"<c r=\"{reference}\" t=\"inlineStr\" s=\"{(bold ? 1 : 0)}\"><is><t xml:space=\"preserve\">{Escape(text)}</t></is></c>");
                        break;
                }
            }

            sb.Append("</row>");
        }

        sb.Append("</sheetData></worksheet>");
        return sb.ToString();
    }

    public static string ColumnName(int index)
    {
        var name = string.Empty;
        var i = index + 1;
        while (i > 0)
        {
            var m = (i - 1) % 26;
            name = (char)('A' + m) + name;
            i = (i - 1) / 26;
        }

        return name;
    }

    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            switch (ch)
            {
                case '&':
                    sb.Append("&amp;");
                    break;
                case '<':
                    sb.Append("&lt;");
                    break;
                case '>':
                    sb.Append("&gt;");
                    break;
                case '"':
                    sb.Append("&quot;");
                    break;
                default:
                    if (ch == '\t' || ch == '\n' || ch == '\r' || ch >= 0x20)
                    {
                        sb.Append(ch);
                    }

                    break;
            }
        }

        return sb.ToString();
    }
}
