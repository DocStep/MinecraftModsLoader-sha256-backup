using System.IO.Compression;
using System.Xml.Linq;

namespace ModLoader.Core;

public sealed class XlsxRow
{
    public int Number { get; set; }
    public Dictionary<int, string> Cells { get; } = new();
    public Dictionary<int, string> Links { get; } = new();

    public string GetCell(int? col, bool preferLink = false)
    {
        if (col == null) return "";
        if (preferLink && Links.TryGetValue(col.Value, out var link)) return link;
        return Cells.TryGetValue(col.Value, out var value) ? value : "";
    }
}

public static class XlsxReader
{
    private static readonly XNamespace Main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRel = "http://schemas.openxmlformats.org/package/2006/relationships";

    public static List<XlsxRow> ReadSheet(string path, string? sheetName = null)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Read);

        var strings = new List<string>();
        var sst = LoadXml(zip, "xl/sharedStrings.xml");
        if (sst?.Root != null)
        {
            foreach (var si in sst.Root.Elements(Main + "si"))
            {
                var parts = si.Descendants(Main + "t")
                    .Where(t => !t.Ancestors(Main + "rPh").Any())
                    .Select(t => t.Value);
                strings.Add(string.Concat(parts));
            }
        }

        var sheetPath = "xl/worksheets/sheet1.xml";
        var wb = LoadXml(zip, "xl/workbook.xml");
        var rels = LoadXml(zip, "xl/_rels/workbook.xml.rels");
        if (wb?.Root != null && rels?.Root != null)
        {
            var sheets = wb.Root.Descendants(Main + "sheet").ToList();
            var sheet = string.IsNullOrEmpty(sheetName)
                ? sheets.FirstOrDefault()
                : sheets.FirstOrDefault(s => (string?)s.Attribute("name") == sheetName);
            if (sheet == null && !string.IsNullOrEmpty(sheetName))
                throw new InvalidOperationException($"no tab named '{sheetName}'");
            var rid = (string?)sheet?.Attribute(Rel + "id");
            var rel = rels.Root.Elements(PkgRel + "Relationship")
                .FirstOrDefault(r => (string?)r.Attribute("Id") == rid);
            if (rel != null)
            {
                var target = (string?)rel.Attribute("Target") ?? sheetPath;
                sheetPath = target.StartsWith("/") ? target.TrimStart('/') : "xl/" + target;
            }
        }

        var ws = LoadXml(zip, sheetPath)
            ?? throw new InvalidOperationException("cannot find worksheet");
        if (ws.Root == null) throw new InvalidOperationException("empty worksheet");
        var links = new Dictionary<string, string>();
        var cut = sheetPath.LastIndexOf('/') + 1;
        var srels = LoadXml(zip, sheetPath[..cut] + "_rels/" + sheetPath[cut..] + ".rels");
        if (srels?.Root != null)
        {
            foreach (var h in ws.Root.Descendants(Main + "hyperlink"))
            {
                var hid = (string?)h.Attribute(Rel + "id");
                var cellRef = ((string?)h.Attribute("ref") ?? "").Split(':')[0].ToUpperInvariant();
                if (string.IsNullOrEmpty(hid) || cellRef.Length == 0) continue;
                var rel = srels.Root.Elements(PkgRel + "Relationship")
                    .FirstOrDefault(r => (string?)r.Attribute("Id") == hid);
                if (rel != null && rel.Attribute("Target") is { } targetAttr)
                    links[cellRef] = targetAttr.Value;
            }
        }

        var rows = new List<XlsxRow>();
        var sheetData = ws.Root.Element(Main + "sheetData");
        if (sheetData == null) return rows;
        foreach (var row in sheetData.Elements(Main + "row"))
        {
            var parsed = new XlsxRow { Number = int.TryParse((string?)row.Attribute("r"), out var rn) ? rn : rows.Count + 1 };
            var next = 1;
            foreach (var c in row.Elements(Main + "c"))
            {
                var cellRef = (string?)c.Attribute("r") ?? "";
                var col = cellRef.Length > 0 ? ColumnIndex(cellRef) : next;
                next = col + 1;
                var type = (string?)c.Attribute("t") ?? "";
                var v = c.Element(Main + "v");
                var val = type switch
                {
                    "s" when v != null && int.TryParse(v.Value, out var idx) && idx < strings.Count => strings[idx],
                    "inlineStr" => string.Concat(c.Descendants(Main + "t").Select(t => t.Value)),
                    _ => v?.Value ?? ""
                };
                parsed.Cells[col] = val.Trim();
                if (cellRef.Length > 0 && links.TryGetValue(cellRef.ToUpperInvariant(), out var link))
                    parsed.Links[col] = link;
                var f = c.Element(Main + "f")?.Value;
                if (!string.IsNullOrEmpty(f) && f.Contains("HYPERLINK("))
                {
                    var m = System.Text.RegularExpressions.Regex.Match(f, "HYPERLINK\\(\\s*\"([^\"]+)\"");
                    if (m.Success) parsed.Links[col] = m.Groups[1].Value;
                }
            }
            if (parsed.Cells.Values.Any(v => !string.IsNullOrEmpty(v))) rows.Add(parsed);
        }
        return rows;
    }

    private static XDocument? LoadXml(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name);
        if (entry == null) return null;
        using var stream = entry.Open();
        return XDocument.Load(stream);
    }

    private static int ColumnIndex(string cellRef)
    {
        var n = 0;
        foreach (var ch in cellRef.ToUpperInvariant())
        {
            if (ch < 'A' || ch > 'Z') break;
            n = n * 26 + (ch - 'A' + 1);
        }
        return n;
    }

    public static bool VersionHeaderMatches(string header, string mc)
    {
        if (header == mc) return true;
        return double.TryParse(header, System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out var a) &&
               double.TryParse(mc, System.Globalization.NumberStyles.Float,
                   System.Globalization.CultureInfo.InvariantCulture, out var b) &&
               a == b;
    }
}

public enum ExcelCellKind
{
    Empty,
    Skip,
    DirectUrl,
    ModrinthUrl,
    Slug
}

public static class ExcelRules
{
    public static ExcelCellKind Classify(string cell)
    {
        cell = cell.Trim();
        if (cell.Length == 0) return ExcelCellKind.Empty;
        if (System.Text.RegularExpressions.Regex.IsMatch(cell, "^(x|-|no|skip)$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return ExcelCellKind.Skip;
        if (System.Text.RegularExpressions.Regex.IsMatch(cell, @"^https?://(www\.)?modrinth\.com/[a-z]+/", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return ExcelCellKind.ModrinthUrl;
        if (System.Text.RegularExpressions.Regex.IsMatch(cell, @"^https?://", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return ExcelCellKind.DirectUrl;
        return ExcelCellKind.Slug;
    }

    public static string? ExtractModrinthSlug(string input)
    {
        var m = System.Text.RegularExpressions.Regex.Match(input, @"modrinth\.com/[a-z]+/([^/?#\s]+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return m.Success ? m.Groups[1].Value : null;
    }
}
