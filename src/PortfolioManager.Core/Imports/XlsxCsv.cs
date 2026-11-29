// COU addition (see cou/README.md): reads an Excel workbook's sheets as CSV text, so broker .xlsx exports go through
// the same CSV parsers. No package: an .xlsx is a zip of XML parts.
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace PortfolioManager.Core.Imports;

/// <summary>One sheet of a workbook, as CSV text (one line per row, cells in column order).</summary>
public sealed record XlsxSheet(string Name, string Csv);

public static class XlsxCsv
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    // Built-in number formats that are dates (ECMA-376 18.8.30)
    private static readonly HashSet<int> DateFormatIds = [14, 15, 16, 17, 18, 19, 20, 21, 22, 27, 30, 36, 45, 46, 47, 50, 57];

    /// <summary>True when the file name is an Excel workbook this reader takes.</summary>
    public static bool IsWorkbook(string? fileName) =>
        Path.GetExtension(fileName ?? "").Equals(".xlsx", StringComparison.OrdinalIgnoreCase);

    /// <summary>Every sheet in workbook order. Throws <see cref="InvalidDataException"/> when the file isn't an .xlsx.</summary>
    public static IReadOnlyList<XlsxSheet> Read(Stream stream)
    {
        using var zip = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
        var workbook = Load(zip, "xl/workbook.xml") ?? throw new InvalidDataException("The file isn't an Excel workbook (.xlsx).");
        var rels = (Load(zip, "xl/_rels/workbook.xml.rels")?.Root?.Elements(PackageRel + "Relationship") ?? [])
            .ToDictionary(r => (string?)r.Attribute("Id") ?? "", r => (string?)r.Attribute("Target") ?? "");
        var shared = (Load(zip, "xl/sharedStrings.xml")?.Root?.Elements(Main + "si") ?? []).Select(Text).ToList();
        var dateStyles = DateStyles(Load(zip, "xl/styles.xml"));

        var sheets = new List<XlsxSheet>();
        foreach (var s in workbook.Root?.Element(Main + "sheets")?.Elements(Main + "sheet") ?? [])
        {
            var name = (string?)s.Attribute("name") ?? "";
            if (!rels.TryGetValue((string?)s.Attribute(Rel + "id") ?? "", out var target))
                continue;
            var path = target.StartsWith('/') ? target.TrimStart('/') : "xl/" + target;
            if (Load(zip, path) is not { } sheet)
                continue;
            sheets.Add(new XlsxSheet(name, SheetCsv(sheet, shared, dateStyles)));
        }
        return sheets;
    }

    private static XDocument? Load(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path) ?? zip.Entries.FirstOrDefault(e => e.FullName.Equals(path, StringComparison.OrdinalIgnoreCase));
        if (entry is null)
            return null;
        using var s = entry.Open();
        return XDocument.Load(s);
    }

    /// <summary>A shared or inline string: its &lt;t&gt;, or its rich-text runs joined (phonetic runs left out).</summary>
    private static string Text(XElement si) =>
        si.Element(Main + "t") is { } t ? t.Value : string.Concat(si.Elements(Main + "r").Select(r => r.Element(Main + "t")?.Value));

    /// <summary>The cell style indexes whose number format is a date.</summary>
    private static HashSet<int> DateStyles(XDocument? styles)
    {
        var result = new HashSet<int>();
        if (styles?.Root is not { } root)
            return result;
        var custom = (root.Element(Main + "numFmts")?.Elements(Main + "numFmt") ?? [])
            .Where(f => LooksLikeDate((string?)f.Attribute("formatCode") ?? ""))
            .Select(f => (int?)f.Attribute("numFmtId") ?? -1).ToHashSet();
        var i = 0;
        foreach (var xf in root.Element(Main + "cellXfs")?.Elements(Main + "xf") ?? [])
        {
            var id = (int?)xf.Attribute("numFmtId") ?? 0;
            if (DateFormatIds.Contains(id) || custom.Contains(id))
                result.Add(i);
            i++;
        }
        return result;
    }

    private static bool LooksLikeDate(string code)
    {
        // Quoted text and [colour] sections aren't format letters
        var bare = new StringBuilder();
        var quoted = false;
        var bracket = false;
        foreach (var ch in code)
        {
            if (ch == '"') quoted = !quoted;
            else if (!quoted && ch == '[') bracket = true;
            else if (!quoted && ch == ']') bracket = false;
            else if (!quoted && !bracket) bare.Append(char.ToLowerInvariant(ch));
        }
        var b = bare.ToString();
        return b.Contains('d') || b.Contains('y') || (b.Contains('m') && !b.Contains('h') && !b.Contains('s') && !b.Contains('0'));
    }

    private static string SheetCsv(XDocument sheet, IReadOnlyList<string> shared, HashSet<int> dateStyles)
    {
        var sb = new StringBuilder();
        var expectedRow = 1;
        foreach (var row in sheet.Root?.Element(Main + "sheetData")?.Elements(Main + "row") ?? [])
        {
            // Rows left out of the XML are blank lines, so line numbers in the preview match Excel's row numbers
            var number = (int?)row.Attribute("r") ?? expectedRow;
            for (; expectedRow < number; expectedRow++)
                sb.Append('\n');
            expectedRow = number + 1;

            var cells = new List<string>();
            foreach (var c in row.Elements(Main + "c"))
            {
                var column = ColumnIndex((string?)c.Attribute("r")) ?? cells.Count;
                while (cells.Count < column)
                    cells.Add("");
                cells.Add(Value(c, shared, dateStyles));
            }
            while (cells.Count > 0 && cells[^1].Length == 0)
                cells.RemoveAt(cells.Count - 1);
            sb.Append(string.Join(',', cells.Select(Quote))).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>"C12" is column index 2.</summary>
    private static int? ColumnIndex(string? reference)
    {
        if (string.IsNullOrEmpty(reference))
            return null;
        var n = 0;
        foreach (var ch in reference)
        {
            if (!char.IsAsciiLetter(ch))
                break;
            n = n * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }
        return n == 0 ? null : n - 1;
    }

    private static string Value(XElement c, IReadOnlyList<string> shared, HashSet<int> dateStyles)
    {
        var type = (string?)c.Attribute("t") ?? "n";
        var v = c.Element(Main + "v")?.Value ?? "";
        switch (type)
        {
            case "s":
                return int.TryParse(v, out var i) && i >= 0 && i < shared.Count ? shared[i] : "";
            case "inlineStr":
                return c.Element(Main + "is") is { } inline ? Text(inline) : "";
            case "b":
                return v == "1" ? "TRUE" : v == "0" ? "FALSE" : v;
            case "n":
                if (!double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
                    return v;
                if (dateStyles.Contains((int?)c.Attribute("s") ?? -1) && d is > 0 and < 2958466)
                {
                    var date = DateTime.FromOADate(d);
                    return date.TimeOfDay == TimeSpan.Zero ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        : date.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }
                // Through decimal, so 106.23999999999999 (how Excel stores 106.24) comes back as 106.24
                try { return ((decimal)d).ToString(CultureInfo.InvariantCulture); }
                catch (OverflowException) { return v; }
            default: // "str" (a formula's text), "e" (an error)
                return v;
        }
    }

    private static string Quote(string s) =>
        s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
}
