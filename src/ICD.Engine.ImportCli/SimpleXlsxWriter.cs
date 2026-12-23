using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace ICD.Engine.ImportCli;

public enum XlsxCellStyle
{
    Default = 0,
    Header = 1,
    ExactClinical = 2,
    ExactSubcat = 3,
    TopNRecall = 4,
    Mismatch = 5,
    SummaryLabel = 6
}

public readonly record struct XlsxCell(
    string? Text,
    double? Number = null,
    XlsxCellStyle Style = XlsxCellStyle.Default);

public sealed record XlsxSheetSpec(
    string Name,
    IReadOnlyList<string> Headers,
    IReadOnlyList<double> ColumnWidths,
    IEnumerable<IReadOnlyList<XlsxCell>> Rows,
    bool FreezeHeader = true,
    bool AutoFilter = true);

/// <summary>
/// 零依赖流式 OOXML (.xlsx) 写入器，使用 inlineStr 避免大数据集 sharedStrings 内存膨胀。
/// </summary>
public static class SimpleXlsxWriter
{
    private const string NsMain = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string NsRel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string NsPkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private const string NsContentTypes = "http://schemas.openxmlformats.org/package/2006/content-types";
    private const int MaxCellChars = 32000;

    private static readonly XmlWriterSettings XmlSettings = new()
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = false,
        OmitXmlDeclaration = false,
        CheckCharacters = true
    };

    public static void WriteWorkbook(string outputPath, IReadOnlyList<XlsxSheetSpec> sheets)
    {
        if (sheets.Count == 0)
            throw new ArgumentException("至少需要一个工作表。", nameof(sheets));

        var fullPath = Path.GetFullPath(outputPath);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var safeNames = DeduplicateSheetNames(sheets);

        using var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        WriteContentTypes(zip, sheets.Count);
        WriteRootRels(zip);
        WriteWorkbookXml(zip, safeNames);
        WriteWorkbookRels(zip, sheets.Count);
        WriteStylesXml(zip);

        for (var i = 0; i < sheets.Count; i++)
        {
            WriteWorksheetXml(zip, $"xl/worksheets/sheet{i + 1}.xml", sheets[i]);
        }
    }

    private static string[] DeduplicateSheetNames(IReadOnlyList<XlsxSheetSpec> sheets)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new string[sheets.Count];
        for (var i = 0; i < sheets.Count; i++)
        {
            var cleaned = SanitizeSheetName(sheets[i].Name, i + 1);
            var candidate = cleaned;
            var suffix = 2;
            while (!used.Add(candidate))
            {
                var tail = $"_{suffix++}";
                var headLen = Math.Max(1, 31 - tail.Length);
                candidate = (cleaned.Length > headLen ? cleaned[..headLen] : cleaned) + tail;
            }
            result[i] = candidate;
        }
        return result;
    }

    private static string SanitizeSheetName(string? name, int fallbackIndex)
    {
        if (string.IsNullOrWhiteSpace(name))
            return $"Sheet{fallbackIndex}";

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch is '\\' or '/' or '?' or '*' or '[' or ']' or ':')
                continue;
            if (char.IsControl(ch))
                continue;
            sb.Append(ch);
        }

        var s = sb.ToString().Trim().Trim('\'');
        if (string.IsNullOrEmpty(s))
            s = $"Sheet{fallbackIndex}";

        return s.Length > 31 ? s[..31] : s;
    }

    private static void WriteContentTypes(ZipArchive zip, int sheetCount)
    {
        var entry = zip.CreateEntry("[Content_Types].xml", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, XmlSettings);

        writer.WriteStartDocument();
        writer.WriteStartElement("Types", NsContentTypes);

        WriteOverrideOrDefault(writer, "Default", "Extension", "rels", "application/vnd.openxmlformats-package.relationships+xml");
        WriteOverrideOrDefault(writer, "Default", "Extension", "xml", "application/xml");
        WriteOverrideOrDefault(writer, "Override", "PartName", "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml");
        WriteOverrideOrDefault(writer, "Override", "PartName", "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml");

        for (var i = 1; i <= sheetCount; i++)
        {
            WriteOverrideOrDefault(writer, "Override", "PartName", $"/xl/worksheets/sheet{i}.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml");
        }

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteOverrideOrDefault(XmlWriter writer, string element, string attr1, string val1, string contentType)
    {
        writer.WriteStartElement(element, NsContentTypes);
        writer.WriteAttributeString(attr1, val1);
        writer.WriteAttributeString("ContentType", contentType);
        writer.WriteEndElement();
    }

    private static void WriteRootRels(ZipArchive zip)
    {
        var entry = zip.CreateEntry("_rels/.rels", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, XmlSettings);

        writer.WriteStartDocument();
        writer.WriteStartElement("Relationships", NsPkgRel);
        writer.WriteStartElement("Relationship", NsPkgRel);
        writer.WriteAttributeString("Id", "rId1");
        writer.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument");
        writer.WriteAttributeString("Target", "xl/workbook.xml");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteWorkbookXml(ZipArchive zip, IReadOnlyList<string> sheetNames)
    {
        var entry = zip.CreateEntry("xl/workbook.xml", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, XmlSettings);

        writer.WriteStartDocument();
        writer.WriteStartElement("workbook", NsMain);
        writer.WriteAttributeString("xmlns", "r", null, NsRel);

        writer.WriteStartElement("sheets", NsMain);
        for (var i = 0; i < sheetNames.Count; i++)
        {
            writer.WriteStartElement("sheet", NsMain);
            writer.WriteAttributeString("name", sheetNames[i]);
            writer.WriteAttributeString("sheetId", (i + 1).ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("id", NsRel, $"rId{i + 1}");
            writer.WriteEndElement();
        }
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteWorkbookRels(ZipArchive zip, int sheetCount)
    {
        var entry = zip.CreateEntry("xl/_rels/workbook.xml.rels", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, XmlSettings);

        writer.WriteStartDocument();
        writer.WriteStartElement("Relationships", NsPkgRel);

        for (var i = 1; i <= sheetCount; i++)
        {
            writer.WriteStartElement("Relationship", NsPkgRel);
            writer.WriteAttributeString("Id", $"rId{i}");
            writer.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet");
            writer.WriteAttributeString("Target", $"worksheets/sheet{i}.xml");
            writer.WriteEndElement();
        }

        writer.WriteStartElement("Relationship", NsPkgRel);
        writer.WriteAttributeString("Id", $"rId{sheetCount + 1}");
        writer.WriteAttributeString("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles");
        writer.WriteAttributeString("Target", "styles.xml");
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteStylesXml(ZipArchive zip)
    {
        var entry = zip.CreateEntry("xl/styles.xml", CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, XmlSettings);

        writer.WriteStartDocument();
        writer.WriteStartElement("styleSheet", NsMain);

        // 1. fonts (3 fonts: 0=default, 1=bold white header, 2=bold dark summary label)
        writer.WriteStartElement("fonts", NsMain);
        writer.WriteAttributeString("count", "3");
        WriteFont(writer, bold: false, "FF1E293B");
        WriteFont(writer, bold: true, "FFFFFFFF");
        WriteFont(writer, bold: true, "FF0F172A");
        writer.WriteEndElement();

        // 2. fills (8 fills: 0=none, 1=gray125 保留, 2=Header, 3=ExactClinical, 4=ExactSubcat, 5=TopNRecall, 6=Mismatch, 7=SummaryLabel)
        writer.WriteStartElement("fills", NsMain);
        writer.WriteAttributeString("count", "8");
        WritePatternFill(writer, "none", null);
        WritePatternFill(writer, "gray125", null);
        WritePatternFill(writer, "solid", "FF0F766E");
        WritePatternFill(writer, "solid", "FFDCFCE7");
        WritePatternFill(writer, "solid", "FFCCFBF1");
        WritePatternFill(writer, "solid", "FFFEF3C7");
        WritePatternFill(writer, "solid", "FFFEE2E2");
        WritePatternFill(writer, "solid", "FFF1F5F9");
        writer.WriteEndElement();

        // 3. borders (2 borders: 0=none, 1=thin light gray)
        writer.WriteStartElement("borders", NsMain);
        writer.WriteAttributeString("count", "2");
        writer.WriteStartElement("border", NsMain);
        writer.WriteElementString("left", NsMain, string.Empty);
        writer.WriteElementString("right", NsMain, string.Empty);
        writer.WriteElementString("top", NsMain, string.Empty);
        writer.WriteElementString("bottom", NsMain, string.Empty);
        writer.WriteElementString("diagonal", NsMain, string.Empty);
        writer.WriteEndElement();

        writer.WriteStartElement("border", NsMain);
        WriteBorderSide(writer, "left", "FFE2E8F0");
        WriteBorderSide(writer, "right", "FFE2E8F0");
        WriteBorderSide(writer, "top", "FFE2E8F0");
        WriteBorderSide(writer, "bottom", "FFE2E8F0");
        writer.WriteElementString("diagonal", NsMain, string.Empty);
        writer.WriteEndElement();
        writer.WriteEndElement();

        // 4. cellStyleXfs
        writer.WriteStartElement("cellStyleXfs", NsMain);
        writer.WriteAttributeString("count", "1");
        writer.WriteStartElement("xf", NsMain);
        writer.WriteAttributeString("numFmtId", "0");
        writer.WriteAttributeString("fontId", "0");
        writer.WriteAttributeString("fillId", "0");
        writer.WriteAttributeString("borderId", "0");
        writer.WriteEndElement();
        writer.WriteEndElement();

        // 5. cellXfs (matches XlsxCellStyle enum 0..6)
        writer.WriteStartElement("cellXfs", NsMain);
        writer.WriteAttributeString("count", "7");
        WriteXf(writer, fontId: 0, fillId: 0, borderId: 1, vertical: "top", wrapText: false);   // 0: Default
        WriteXf(writer, fontId: 1, fillId: 2, borderId: 1, vertical: "center", wrapText: true); // 1: Header
        WriteXf(writer, fontId: 0, fillId: 3, borderId: 1, vertical: "top", wrapText: false);   // 2: ExactClinical
        WriteXf(writer, fontId: 0, fillId: 4, borderId: 1, vertical: "top", wrapText: false);   // 3: ExactSubcat
        WriteXf(writer, fontId: 0, fillId: 5, borderId: 1, vertical: "top", wrapText: false);   // 4: TopNRecall
        WriteXf(writer, fontId: 0, fillId: 6, borderId: 1, vertical: "top", wrapText: false);   // 5: Mismatch
        WriteXf(writer, fontId: 2, fillId: 7, borderId: 1, vertical: "center", wrapText: false);// 6: SummaryLabel
        writer.WriteEndElement();

        // 将内置 Normal 样式关联到已有的首个 cellStyleXfs，保持原有单元格样式编号不变。
        writer.WriteStartElement("cellStyles", NsMain);
        writer.WriteAttributeString("count", "1");
        writer.WriteStartElement("cellStyle", NsMain);
        writer.WriteAttributeString("name", "Normal");
        writer.WriteAttributeString("xfId", "0");
        writer.WriteAttributeString("builtinId", "0");
        writer.WriteEndElement();
        writer.WriteEndElement();

        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    private static void WriteFont(XmlWriter writer, bool bold, string rgb)
    {
        writer.WriteStartElement("font", NsMain);
        if (bold)
            writer.WriteElementString("b", NsMain, string.Empty);
        writer.WriteStartElement("sz", NsMain);
        writer.WriteAttributeString("val", "10");
        writer.WriteEndElement();
        writer.WriteStartElement("color", NsMain);
        writer.WriteAttributeString("rgb", rgb);
        writer.WriteEndElement();
        writer.WriteStartElement("name", NsMain);
        writer.WriteAttributeString("val", "Microsoft YaHei");
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WritePatternFill(XmlWriter writer, string patternType, string? fgRgb)
    {
        writer.WriteStartElement("fill", NsMain);
        writer.WriteStartElement("patternFill", NsMain);
        writer.WriteAttributeString("patternType", patternType);
        if (fgRgb is not null)
        {
            writer.WriteStartElement("fgColor", NsMain);
            writer.WriteAttributeString("rgb", fgRgb);
            writer.WriteEndElement();
            writer.WriteStartElement("bgColor", NsMain);
            writer.WriteAttributeString("indexed", "64");
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteBorderSide(XmlWriter writer, string side, string rgb)
    {
        writer.WriteStartElement(side, NsMain);
        writer.WriteAttributeString("style", "thin");
        writer.WriteStartElement("color", NsMain);
        writer.WriteAttributeString("rgb", rgb);
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static void WriteXf(XmlWriter writer, int fontId, int fillId, int borderId, string vertical, bool wrapText)
    {
        writer.WriteStartElement("xf", NsMain);
        writer.WriteAttributeString("numFmtId", "0");
        writer.WriteAttributeString("fontId", fontId.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("fillId", fillId.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("borderId", borderId.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("xfId", "0");
        writer.WriteAttributeString("applyFont", "1");
        writer.WriteAttributeString("applyFill", "1");
        writer.WriteAttributeString("applyBorder", "1");
        writer.WriteAttributeString("applyAlignment", "1");

        writer.WriteStartElement("alignment", NsMain);
        writer.WriteAttributeString("vertical", vertical);
        if (wrapText)
            writer.WriteAttributeString("wrapText", "1");
        writer.WriteEndElement();

        writer.WriteEndElement();
    }

    private static void WriteWorksheetXml(ZipArchive zip, string entryPath, XlsxSheetSpec spec)
    {
        var entry = zip.CreateEntry(entryPath, CompressionLevel.Fastest);
        using var stream = entry.Open();
        using var writer = XmlWriter.Create(stream, XmlSettings);

        writer.WriteStartDocument();
        writer.WriteStartElement("worksheet", NsMain);

        // 1. sheetViews
        writer.WriteStartElement("sheetViews", NsMain);
        writer.WriteStartElement("sheetView", NsMain);
        writer.WriteAttributeString("workbookViewId", "0");
        if (spec.FreezeHeader)
        {
            writer.WriteStartElement("pane", NsMain);
            writer.WriteAttributeString("ySplit", "1");
            writer.WriteAttributeString("topLeftCell", "A2");
            writer.WriteAttributeString("activePane", "bottomLeft");
            writer.WriteAttributeString("state", "frozen");
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        writer.WriteEndElement();

        // 2. cols
        if (spec.ColumnWidths.Count > 0)
        {
            writer.WriteStartElement("cols", NsMain);
            for (var c = 0; c < spec.ColumnWidths.Count; c++)
            {
                var idx = (c + 1).ToString(CultureInfo.InvariantCulture);
                writer.WriteStartElement("col", NsMain);
                writer.WriteAttributeString("min", idx);
                writer.WriteAttributeString("max", idx);
                writer.WriteAttributeString("width", spec.ColumnWidths[c].ToString("0.##", CultureInfo.InvariantCulture));
                writer.WriteAttributeString("customWidth", "1");
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }

        // 3. sheetData
        writer.WriteStartElement("sheetData", NsMain);

        var rowNum = 0;
        var hasHeader = spec.Headers.Count > 0;
        if (hasHeader)
        {
            rowNum++;
            writer.WriteStartElement("row", NsMain);
            writer.WriteAttributeString("r", rowNum.ToString(CultureInfo.InvariantCulture));
            writer.WriteAttributeString("ht", "24");
            writer.WriteAttributeString("customHeight", "1");
            for (var c = 0; c < spec.Headers.Count; c++)
            {
                WriteTextCell(writer, c, rowNum, spec.Headers[c], XlsxCellStyle.Header);
            }
            writer.WriteEndElement();
        }

        var maxCols = spec.Headers.Count;
        foreach (var row in spec.Rows)
        {
            rowNum++;
            if (row.Count > maxCols)
                maxCols = row.Count;

            writer.WriteStartElement("row", NsMain);
            writer.WriteAttributeString("r", rowNum.ToString(CultureInfo.InvariantCulture));
            for (var c = 0; c < row.Count; c++)
            {
                var cell = row[c];
                if (cell.Number is { } num && double.IsFinite(num))
                {
                    WriteNumberCell(writer, c, rowNum, num, cell.Style);
                }
                else
                {
                    WriteTextCell(writer, c, rowNum, cell.Text ?? string.Empty, cell.Style);
                }
            }
            writer.WriteEndElement();
        }

        writer.WriteEndElement(); // sheetData

        // 4. autoFilter (must appear after sheetData)
        if (spec.AutoFilter && hasHeader && rowNum >= 1 && maxCols >= 1)
        {
            var lastCol = GetExcelColumnName(maxCols - 1);
            writer.WriteStartElement("autoFilter", NsMain);
            writer.WriteAttributeString("ref", $"A1:{lastCol}{rowNum}");
            writer.WriteEndElement();
        }

        writer.WriteEndElement(); // worksheet
        writer.WriteEndDocument();
    }

    private static void WriteNumberCell(XmlWriter writer, int colIndex, int rowNum, double value, XlsxCellStyle style)
    {
        writer.WriteStartElement("c", NsMain);
        writer.WriteAttributeString("r", $"{GetExcelColumnName(colIndex)}{rowNum}");
        if (style != XlsxCellStyle.Default)
            writer.WriteAttributeString("s", ((int)style).ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("t", "n");
        writer.WriteElementString("v", NsMain, value.ToString("G15", CultureInfo.InvariantCulture));
        writer.WriteEndElement();
    }

    private static void WriteTextCell(XmlWriter writer, int colIndex, int rowNum, string rawText, XlsxCellStyle style)
    {
        var clean = SanitizeXmlText(rawText);
        writer.WriteStartElement("c", NsMain);
        writer.WriteAttributeString("r", $"{GetExcelColumnName(colIndex)}{rowNum}");
        if (style != XlsxCellStyle.Default)
            writer.WriteAttributeString("s", ((int)style).ToString(CultureInfo.InvariantCulture));

        if (clean.Length == 0)
        {
            writer.WriteEndElement();
            return;
        }

        writer.WriteAttributeString("t", "inlineStr");
        writer.WriteStartElement("is", NsMain);
        writer.WriteStartElement("t", NsMain);
        if (char.IsWhiteSpace(clean[0]) || char.IsWhiteSpace(clean[^1]))
            writer.WriteAttributeString("xml", "space", null, "preserve");
        writer.WriteString(clean);
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteEndElement();
    }

    private static string SanitizeXmlText(string input)
    {
        if (string.IsNullOrEmpty(input))
            return string.Empty;

        StringBuilder? sb = null;
        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
                {
                    if (sb is not null)
                    {
                        sb.Append(ch);
                        sb.Append(input[i + 1]);
                    }
                    i++;
                    continue;
                }

                sb ??= new StringBuilder(input.Length).Append(input, 0, i);
                continue;
            }

            if (char.IsLowSurrogate(ch) || (ch < 0x20 && ch != '\t' && ch != '\r' && ch != '\n'))
            {
                sb ??= new StringBuilder(input.Length).Append(input, 0, i);
                continue;
            }

            sb?.Append(ch);
        }

        var sanitized = sb is null ? input : sb.ToString();
        if (sanitized.Length > MaxCellChars)
            return sanitized[..MaxCellChars] + "...(截断)";

        return sanitized;
    }

    public static string GetExcelColumnName(int zeroBasedIndex)
    {
        var dividend = zeroBasedIndex + 1;
        var columnName = string.Empty;
        while (dividend > 0)
        {
            var modulo = (dividend - 1) % 26;
            columnName = (char)('A' + modulo) + columnName;
            dividend = (dividend - modulo) / 26;
        }
        return columnName;
    }
}
