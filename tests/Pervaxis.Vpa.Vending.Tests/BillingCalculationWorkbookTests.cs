using System.Globalization;
using System.IO.Compression;
using System.Xml.Linq;
using Ambeeka.Calculation;
using Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Models;
using Pervaxis.Vpa.Vending.Modules.AdminModules.Billing.Services;
using Xunit;

namespace Pervaxis.Vpa.Vending.Tests;

public sealed class BillingCalculationWorkbookTests
{
    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly Guid ImportId = Guid.Parse("11111111-1111-1111-1111-111111111111");

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WorkbookContainsOneSheetPerWeekWithClientLayoutAndUnmatchedSheet(bool includeRows)
    {
        var date = new DateOnly(2026, 11, 2);
        var totals = new BillingPeriodTotals(1, 3.25m, 2.25m, 1m, 1m, 0m);
        var weeks = Enumerable.Range(0, 2).Select(i => new WeeklyBillingResult(
            date.AddDays(i * 7), date.AddDays(i * 7 + 6),
            includeRows ? [new CalculatedBillingRow($"c{i}", date.ToDateTime(new TimeOnly(9, 30)),
                "Matched(47, 47  1.00)", "=SUM(1,2) & <product> 🍫", 3.25m, 2.25m, 1m, 0m, true, ImportId, 2)] : [],
            includeRows ? [new UnmatchedBillingRow($"u{i}", date.ToDateTime(TimeOnly.MinValue),
                "Unknown", 1.75m, UnmatchedProductReason.AliasNotFound)] : [],
            0, totals)).ToArray();
        var snapshot = new BillingCalculationResponse(Guid.NewGuid(), "Test calculation", "Employer", "NeedsReview",
            DateTimeOffset.UtcNow, new MonthlyBillingResult(2026, 11, weeks, 0, totals, false, []));
        var sources = includeRows ? SourceWorkbooks() : new Dictionary<Guid, IReadOnlyDictionary<int, IReadOnlyList<PosSourceCell?>>>();

        using var stream = new MemoryStream(BillingCalculationWorkbook.Create(snapshot, sources));
        using var archive = new ZipArchive(stream);
        // Every package XML part must be well formed.
        foreach (var entry in archive.Entries)
        {
            using var part = entry.Open();
            XDocument.Load(part);
        }
        XNamespace relationships = "http://schemas.openxmlformats.org/package/2006/relationships";
        Assert.All(Read("xl/_rels/workbook.xml.rels").Descendants(relationships + "Relationship"),
            relationship => Assert.StartsWith("http://schemas.openxmlformats.org/officeDocument/2006/relationships/",
                (string?)relationship.Attribute("Type")));
        Assert.Equal(new[] { "Wk 1", "Wk 2", "Unmatched Products" },
            Read("xl/workbook.xml").Descendants(Ns + "sheet").Select(sheet => (string?)sheet.Attribute("name")));

        var week = Read("xl/worksheets/sheet1.xml");
        var unmatched = Read("xl/worksheets/sheet3.xml");
        var weekRows = week.Descendants(Ns + "row").ToArray();
        Assert.Equal(new[] { "Machine Name", "Payments(Source)", "Card Number", "Brand", "Settlement Amount", "Settlement Time",
                "Product Name (Item # / Price)", "Product Name", "Price", "Free Item", "Net Price", "Review" },
            weekRows[0].Elements(Ns + "c").Select(cell => cell.Descendants(Ns + "t").Single().Value));
        Assert.Equal(includeRows ? 3 : 1, unmatched.Descendants(Ns + "row").Count());

        if (includeRows)
        {
            var data = weekRows[1].Elements(Ns + "c").ToArray();
            Assert.Equal("Warren Valve", data[0].Descendants(Ns + "t").Single().Value);
            Assert.Equal("1", data[4].Element(Ns + "v")!.Value);
            Assert.Equal("45933.4", data[5].Element(Ns + "v")!.Value);
            Assert.Equal("=SUM(1,2) & <product> 🍫", data[7].Descendants(Ns + "t").Single().Value);
            Assert.Equal("1", data[8].Attribute("s")!.Value);
            Assert.Equal(3.25m, decimal.Parse(data[8].Element(Ns + "v")!.Value, CultureInfo.InvariantCulture));
            Assert.Equal("Review", data[11].Descendants(Ns + "t").Single().Value);

            var totalRow = weekRows[2].Elements(Ns + "c").ToArray();
            Assert.Equal("SUM(E2:E2)", totalRow[4].Element(Ns + "f")!.Value);
            Assert.Equal("SUM(K2:K2)", totalRow[10].Element(Ns + "f")!.Value);

            Assert.Contains("Summary for Week 1 (11/02 - 11/08):", week.Descendants(Ns + "t").Select(t => t.Value));
            Assert.Contains("Total items cost Week 1", week.Descendants(Ns + "t").Select(t => t.Value));
            Assert.Contains("Amount to be paid by Employer", week.Descendants(Ns + "t").Select(t => t.Value));
            Assert.Contains("AliasNotFound", unmatched.Descendants(Ns + "t").Select(t => t.Value));
        }

        XDocument Read(string name)
        {
            using var part = archive.GetEntry(name)!.Open();
            return XDocument.Load(part);
        }
    }

    [Fact]
    public void ExportFailsClearlyWhenAnOriginalRowIsMissing()
    {
        var date = new DateOnly(2026, 11, 2);
        var totals = new BillingPeriodTotals(1, 3.25m, 2.25m, 1m, 1m, 0m);
        var week = new WeeklyBillingResult(date, date.AddDays(6),
            [new CalculatedBillingRow("c1", date.ToDateTime(new TimeOnly(9, 30)), "Matched", "Matched", 3.25m, 2.25m, 1m, 0m, false, ImportId, 99)],
            [], 0, totals);
        var snapshot = new BillingCalculationResponse(Guid.NewGuid(), "Test calculation", "Employer", "Validated",
            DateTimeOffset.UtcNow, new MonthlyBillingResult(2026, 11, [week], 0, totals, false, []));

        var exception = Assert.Throws<InvalidOperationException>(() =>
            BillingCalculationWorkbook.Create(snapshot, SourceWorkbooks()));
        Assert.Contains("Row 99", exception.Message);
    }

    private static Dictionary<Guid, IReadOnlyDictionary<int, IReadOnlyList<PosSourceCell?>>> SourceWorkbooks() => new()
    {
        [ImportId] = new Dictionary<int, IReadOnlyList<PosSourceCell?>>
        {
            [2] =
            [
                new PosSourceCell("Warren Valve", null),
                new PosSourceCell("Credit Card(NFC)", null),
                new PosSourceCell("4120 xxxx xxxx 4228", null),
                new PosSourceCell("VISA", null),
                new PosSourceCell(null, 1),
                new PosSourceCell(null, 45933.4),
                new PosSourceCell("Matched(47, 47  1.00)", null),
            ],
        },
    };
}
