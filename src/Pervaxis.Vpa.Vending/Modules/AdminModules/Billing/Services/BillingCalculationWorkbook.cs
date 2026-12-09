using System.Globalization;
using System.IO.Compression;
using System.Xml;
using System.Xml.Linq;
using Ambeeka.Calculation;
using Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Models;

namespace Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Services;

/// <summary>
/// Writes the saved snapshot as an Excel workbook with one "Wk N" sheet per week. Columns A–G are copied from the
/// original uploaded POS workbook; H–L and the totals come from the saved snapshot without recalculating billing.
/// </summary>
public static class BillingCalculationWorkbook
{
    public const string ContentType = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private static readonly XNamespace Spreadsheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace OfficeRelationships = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";

    private const int DefaultStyle = 0;
    private const int CurrencyStyle = 1;
    private const int DateTimeStyle = 2;
    private const int BoldStyle = 3;
    /// <summary>
    /// The uploaded POS header names that fill client columns A–G, in that order. The monitor export names them
    /// as shown here; the columns are found by header text, not by position.
    /// </summary>
    public static readonly string[] SourceColumnHeaders =
    [
        "Machine Name", "Payment Method (Source)", "Card Number", "Brand",
        "Settlement Value (Vend Price)", "Machine Settlement Time", "Product Selection Info",
    ];
    private const int SettlementAmountColumn = 4;
    private const int SettlementTimeColumn = 5;
    private const int ProductNameColumn = 7;
    private const int PriceColumn = 8;
    private const int FreeItemColumn = 9;
    private const int NetPriceColumn = 10;
    private const int ReviewColumn = 11;
    private const string ReviewFlag = "Review";

    private static readonly string[] WeekHeaders =
    [
        "Machine Name", "Payments(Source)", "Card Number", "Brand", "Settlement Amount", "Settlement Time",
        "Product Name (Item # / Price)", "Product Name", "Price", "Free Item", "Net Price", "Review",
    ];

    /// <summary>Builds the workbook. Throws <see cref="InvalidOperationException"/> when a row's original workbook is missing.</summary>
    /// <param name="snapshot">The saved calculation snapshot, used as-is.</param>
    /// <param name="sourceWorkbooks">The original POS cells (columns A–G) keyed by import ID, then by sheet row number.</param>
    public static byte[] Create(
        BillingCalculationResponse snapshot,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<int, IReadOnlyList<PosSourceCell?>>> sourceWorkbooks)
    {
        var sheets = new List<WorkbookSheet>();
        for (var index = 0; index < snapshot.Result.Weeks.Count; index++)
            sheets.Add(BuildWeekSheet(index + 1, snapshot.Result.Weeks[index], sourceWorkbooks));
        sheets.Add(BuildUnmatchedSheet(snapshot.Result.Weeks));

        XNamespace types = "http://schemas.openxmlformats.org/package/2006/content-types";
        using var output = new MemoryStream();
        using (var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            Write(archive, "[Content_Types].xml", new XElement(types + "Types",
                new XElement(types + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
                new XElement(types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
                Override(types, "/xl/workbook.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"),
                Override(types, "/xl/styles.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"),
                sheets.Select((_, index) => Override(types, $"/xl/worksheets/sheet{index + 1}.xml", "application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"))));
            Write(archive, "_rels/.rels", new XElement(Relationships + "Relationships",
                Relationship("rId1", "officeDocument", "xl/workbook.xml")));
            Write(archive, "xl/workbook.xml", new XElement(Spreadsheet + "workbook",
                new XElement(Spreadsheet + "sheets",
                    sheets.Select((sheet, index) => Sheet(sheet.Name, index + 1)))));
            Write(archive, "xl/_rels/workbook.xml.rels", new XElement(Relationships + "Relationships",
                sheets.Select((_, index) => Relationship($"rId{index + 1}", "worksheet", $"worksheets/sheet{index + 1}.xml")),
                Relationship($"rId{sheets.Count + 1}", "styles", "styles.xml")));
            Write(archive, "xl/styles.xml", Styles());

            for (var index = 0; index < sheets.Count; index++)
                WriteSheet(archive, index + 1, sheets[index]);
        }
        return output.ToArray();
    }

    private static WorkbookSheet BuildWeekSheet(
        int weekNumber,
        WeeklyBillingResult week,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<int, IReadOnlyList<PosSourceCell?>>> sourceWorkbooks)
    {
        var rows = new List<Cell[]> { WeekHeaders.Select(header => new Cell(header, BoldStyle)).ToArray() };
        var priceTotal = 0m;
        var freeItemTotal = 0m;
        var netPriceTotal = 0m;
        var settlementAmountTotal = 0d;

        foreach (var row in week.Rows)
        {
            var source = SourceCells(row, sourceWorkbooks);
            var cells = new Cell[WeekHeaders.Length];
            for (var column = 0; column < SourceColumnHeaders.Length; column++)
                cells[column] = SourceCell(source[column], column);

            cells[ProductNameColumn] = new Cell(row.ProductName);
            cells[PriceColumn] = new Cell(row.Price, CurrencyStyle);
            cells[FreeItemColumn] = new Cell(row.FreeItem, CurrencyStyle);
            cells[NetPriceColumn] = new Cell(row.NetPrice, CurrencyStyle);
            // Mirrors the Weekly results grid: rows the snapshot flagged for review say "Review"; others stay blank.
            cells[ReviewColumn] = new Cell(row.HighlightForReview ? ReviewFlag : null);
            rows.Add(cells);

            priceTotal += row.Price;
            freeItemTotal += row.FreeItem;
            netPriceTotal += row.NetPrice;
            if (source[SettlementAmountColumn]?.Number is { } amount)
                settlementAmountTotal += amount;
        }

        // Totals sit directly under the data, using formulas over the rows above so the sheet stays live in Excel.
        var lastDataRow = rows.Count;
        var hasRows = lastDataRow > 1;
        var totals = Enumerable.Range(0, WeekHeaders.Length).Select(_ => new Cell(null)).ToArray();
        totals[0] = new Cell("Total", BoldStyle);
        totals[SettlementAmountColumn] = SumCell('E', settlementAmountTotal, DefaultStyle, lastDataRow, hasRows);
        totals[PriceColumn] = SumCell('I', priceTotal, CurrencyStyle, lastDataRow, hasRows);
        totals[FreeItemColumn] = SumCell('J', freeItemTotal, CurrencyStyle, lastDataRow, hasRows);
        totals[NetPriceColumn] = SumCell('K', netPriceTotal, CurrencyStyle, lastDataRow, hasRows);
        rows.Add(totals);

        // The summary block mirrors the client's "Wk1" sheet, using the totals already stored on the snapshot.
        rows.Add([]);
        rows.Add([new Cell($"Summary for Week {weekNumber} ({week.StartDate:MM/dd} - {week.EndDate:MM/dd}):", BoldStyle)]);
        rows.Add(LabelValue($"Total vends for Week {weekNumber}", week.Totals.TotalVends));
        rows.Add(LabelValue($"Total items cost Week {weekNumber}", week.Totals.Price, CurrencyStyle));
        rows.Add(LabelValue("Amount paid by employees", week.Totals.EmployeeSettlement, CurrencyStyle));
        if (week.Totals.AmountDue is { } amountDue)
            rows.Add(LabelValue("Amount to be paid by Employer", amountDue, CurrencyStyle));

        return new WorkbookSheet($"Wk {weekNumber}", rows);
    }

    private static WorkbookSheet BuildUnmatchedSheet(IReadOnlyList<WeeklyBillingResult> weeks)
    {
        var rows = new List<Cell[]>
        {
            new[] { "Week start", "Week end", "Settlement time", "Source product", "Settlement", "Reason" }
                .Select(header => new Cell(header, BoldStyle)).ToArray(),
        };
        foreach (var week in weeks)
        {
            foreach (var row in week.UnmatchedRows)
            {
                rows.Add(
                [
                    new Cell(week.StartDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    new Cell(week.EndDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                    new Cell(row.MachineSettlementTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)),
                    new Cell(row.SourceProductName),
                    new Cell(row.Settlement),
                    new Cell(row.Reason.ToString()),
                ]);
            }
        }
        return new WorkbookSheet("Unmatched Products", rows);
    }

    private static IReadOnlyList<PosSourceCell?> SourceCells(
        CalculatedBillingRow row,
        IReadOnlyDictionary<Guid, IReadOnlyDictionary<int, IReadOnlyList<PosSourceCell?>>> sourceWorkbooks)
    {
        if (row.SourceImportId is not { } importId || row.SourceRowNumber is not { } rowNumber)
            throw new InvalidOperationException("A calculated row has no source workbook reference, so the export cannot be built.");
        if (!sourceWorkbooks.TryGetValue(importId, out var workbook) || !workbook.TryGetValue(rowNumber, out var cells))
            throw new InvalidOperationException($"Row {rowNumber} of the original workbook for import {importId} was not found. Attach the original workbook to this import.");

        return cells;
    }

    private static Cell SourceCell(PosSourceCell? cell, int column)
    {
        if (cell?.Text is { } text)
            return new Cell(text);
        if (cell?.Number is { } number)
            return new Cell(number, column == SettlementTimeColumn ? DateTimeStyle : DefaultStyle);
        return new Cell(null);
    }

    private static Cell SumCell(char column, decimal total, int style, int lastRow, bool hasRows) =>
        hasRows ? new Cell(total, style, $"SUM({column}2:{column}{lastRow})") : new Cell(total, style);

    private static Cell SumCell(char column, double total, int style, int lastRow, bool hasRows) =>
        hasRows ? new Cell(total, style, $"SUM({column}2:{column}{lastRow})") : new Cell(total, style);

    private static Cell[] LabelValue(string label, object value, int style = DefaultStyle) =>
        [new Cell(label), new Cell(value, style)];

    private static XElement Override(XNamespace types, string part, string contentType) => new(types + "Override",
        new XAttribute("PartName", part), new XAttribute("ContentType", contentType));

    private static XElement Sheet(string name, int id) => new(Spreadsheet + "sheet",
        new XAttribute("name", name), new XAttribute("sheetId", id), new XAttribute(OfficeRelationships + "id", $"rId{id}"));

    private static XElement Relationship(string id, string type, string target) => new(Relationships + "Relationship",
        new XAttribute("Id", id), new XAttribute("Type", OfficeRelationships.NamespaceName + "/" + type), new XAttribute("Target", target));

    private static XElement Styles() => new(Spreadsheet + "styleSheet",
        new XElement(Spreadsheet + "numFmts", new XAttribute("count", 2),
            new XElement(Spreadsheet + "numFmt", new XAttribute("numFmtId", 164), new XAttribute("formatCode", "\"$\"#,##0.00")),
            new XElement(Spreadsheet + "numFmt", new XAttribute("numFmtId", 165), new XAttribute("formatCode", "m/d/yyyy h:mm:ss AM/PM"))),
        new XElement(Spreadsheet + "fonts", new XAttribute("count", 2),
            new XElement(Spreadsheet + "font"),
            new XElement(Spreadsheet + "font", new XElement(Spreadsheet + "b"))),
        new XElement(Spreadsheet + "fills", new XAttribute("count", 2),
            new XElement(Spreadsheet + "fill", new XElement(Spreadsheet + "patternFill", new XAttribute("patternType", "none"))),
            new XElement(Spreadsheet + "fill", new XElement(Spreadsheet + "patternFill", new XAttribute("patternType", "gray125")))),
        new XElement(Spreadsheet + "borders", new XAttribute("count", 1), new XElement(Spreadsheet + "border")),
        new XElement(Spreadsheet + "cellStyleXfs", new XAttribute("count", 1), Format(0)),
        new XElement(Spreadsheet + "cellXfs", new XAttribute("count", 4),
            Format(0), Format(164), Format(165), Format(0, fontId: 1)));

    private static XElement Format(int numberFormat, int fontId = 0) => new(Spreadsheet + "xf",
        new XAttribute("numFmtId", numberFormat), new XAttribute("fontId", fontId),
        new XAttribute("fillId", 0), new XAttribute("borderId", 0),
        new XAttribute("applyNumberFormat", 1), new XAttribute("applyFont", 1));

    private static void WriteSheet(ZipArchive archive, int id, WorkbookSheet sheet)
    {
        var columnCount = sheet.Rows.Count == 0 ? 1 : sheet.Rows.Max(row => Math.Max(row.Length, 1));
        using var stream = archive.CreateEntry($"xl/worksheets/sheet{id}.xml").Open();
        using var writer = XmlWriter.Create(stream);
        writer.WriteStartElement("worksheet", Spreadsheet.NamespaceName);
        writer.WriteStartElement("cols");
        writer.WriteStartElement("col");
        writer.WriteAttributeString("min", "1");
        writer.WriteAttributeString("max", columnCount.ToString(CultureInfo.InvariantCulture));
        writer.WriteAttributeString("width", "24");
        writer.WriteAttributeString("customWidth", "1");
        writer.WriteEndElement();
        writer.WriteEndElement();
        writer.WriteStartElement("sheetData");
        for (var rowIndex = 0; rowIndex < sheet.Rows.Count; rowIndex++)
            WriteRow(rowIndex + 1, sheet.Rows[rowIndex]);
        writer.WriteEndElement();
        writer.WriteEndElement();

        void WriteRow(int rowNumber, Cell[] cells)
        {
            writer.WriteStartElement("row");
            writer.WriteAttributeString("r", rowNumber.ToString(CultureInfo.InvariantCulture));
            for (var column = 0; column < cells.Length; column++)
                WriteCell(ColumnName(column) + rowNumber.ToString(CultureInfo.InvariantCulture), cells[column]);
            writer.WriteEndElement();
        }

        void WriteCell(string reference, Cell cell)
        {
            writer.WriteStartElement("c");
            writer.WriteAttributeString("r", reference);
            if (cell.Style != DefaultStyle)
                writer.WriteAttributeString("s", cell.Style.ToString(CultureInfo.InvariantCulture));

            if (cell.Formula is not null)
            {
                writer.WriteElementString("f", cell.Formula);
                writer.WriteElementString("v", ToNumberText(cell.Value));
            }
            else if (cell.Value is string text)
            {
                // Inline strings keep product names literal, including names starting with '='.
                writer.WriteAttributeString("t", "inlineStr");
                writer.WriteStartElement("is");
                writer.WriteStartElement("t");
                writer.WriteAttributeString("xml", "space", null, "preserve");
                writer.WriteString(SanitizeXmlText(text));
                writer.WriteEndElement();
                writer.WriteEndElement();
            }
            else if (cell.Value is not null)
            {
                writer.WriteElementString("v", ToNumberText(cell.Value));
            }
            writer.WriteEndElement();
        }
    }

    private static string ToNumberText(object? value) => value switch
    {
        decimal amount => amount.ToString(CultureInfo.InvariantCulture),
        double amount => amount.ToString("R", CultureInfo.InvariantCulture),
        int count => count.ToString(CultureInfo.InvariantCulture),
        _ => throw new InvalidOperationException("Only numeric values can be written as numbers."),
    };

    private static string ColumnName(int index)
    {
        var name = string.Empty;
        for (var number = index + 1; number > 0; number = (number - 1) / 26)
            name = (char)('A' + (number - 1) % 26) + name;
        return name;
    }

    private static string SanitizeXmlText(string text) =>
        string.Concat(text.EnumerateRunes()
            .Where(rune => rune.Value is 0x9 or 0xA or 0xD
                || rune.Value is >= 0x20 and <= 0xD7FF
                || rune.Value is >= 0xE000 and <= 0xFFFD
                || rune.Value is >= 0x10000 and <= 0x10FFFF)
            .Select(rune => rune.ToString()));

    private static void Write(ZipArchive archive, string path, XElement element)
    {
        using var stream = archive.CreateEntry(path).Open();
        element.Save(stream);
    }

    /// <summary>A worksheet cell. A null value with no formula leaves the cell empty but keeps its position.</summary>
    private sealed record Cell(object? Value, int Style = DefaultStyle, string? Formula = null);

    private sealed record WorkbookSheet(string Name, IReadOnlyList<Cell[]> Rows);
}
