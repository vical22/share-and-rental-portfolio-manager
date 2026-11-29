// COU addition (see cou/README.md)
using System.IO.Compression;
using System.Text;
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class MoomooXlsxTests
{
    private static readonly DateTime Today = new(2026, 11, 29);

    private const string Header =
        "Market,Transaction Date,Settlement Date,Security Type,Direction,Security Code,Security Name,Quantity,Currency,Avg Price,Transaction Amount,Transaction Fee(Inc.GST),GST,Net Amount,Comment";

    private const string Csv = Header + """

        ASX,11/07/2025,15/07/2025,Stock,Buy,VAS,Vanguard Australian Shares ETF,5,AUD,106.24,-531.2,0,0,-531.2,
        ASX,01/08/2025,05/08/2025,Stock,Sell,VGS,Vanguard MSCI Intl ETF,5,AUD,146.06,730.3,3.3,0.3,727,
        US,02/09/2025,03/09/2025,Stock,Buy,AAPL,Apple Inc,2,USD,230.123,-460.25,0.99,0,-461.24,
        US,03/09/2025,04/09/2025,Option,Buy,AAPL250919C230,AAPL call,1,USD,1.5,-150,0.65,0,-150.65,
        """;

    [Fact]
    public void Moomoo_trades_map_to_the_standard_columns()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Moomoo, Csv, Today);
        Assert.Null(p.FileError);
        Assert.All(p.Lines, l => Assert.Empty(l.Errors));
        var rows = p.ValidRows.ToList();
        Assert.Equal(3, rows.Count); // the option is left out

        Assert.Equal(("ASX", "VAS", "Buy", 5m, 106.24m, 0m, "AUD"),
            (rows[0].StockExchangeCode, rows[0].StockCode, rows[0].Type, rows[0].Quantity, rows[0].Price, rows[0].Brokerage, rows[0].Currency));
        Assert.Equal(new DateTime(2025, 7, 11), rows[0].Date);
        Assert.Equal("Vanguard Australian Shares ETF", rows[0].Name);
        // The fee includes GST, so GST isn't added again
        Assert.Equal(("Sell", 146.06m, 3.3m), (rows[1].Type, rows[1].Price, rows[1].Brokerage));
        // Price from the amount (Avg Price is rounded); a US trade is on NASDAQ with a note
        Assert.Equal(("NASDAQ", "USD", 230.125m, 0.99m), (rows[2].StockExchangeCode, rows[2].Currency, rows[2].Price, rows[2].Brokerage));
        Assert.Contains(p.Lines.Single(l => l.Value?.StockCode == "AAPL").Warnings, w => w.Contains("NASDAQ"));
        Assert.All(rows, r => Assert.Contains("Imported from Moomoo", r.Comment));
    }

    [Fact]
    public void Moomoo_file_is_recognised_automatically()
    {
        Assert.Equal(BrokerCsv.Moomoo, BrokerCsv.Detect(Csv));
        Assert.Equal(3, BrokerCsv.Parse(BrokerCsv.Auto, Csv, Today).ValidCount);
        Assert.Contains(BrokerCsv.Formats, f => f.Id == BrokerCsv.Moomoo);
    }

    [Fact]
    public void Workbook_sheets_read_as_csv_and_the_trades_sheet_is_picked()
    {
        using var xlsx = Workbook(
            ("Important Notice", [["The information contained in this document, is for reference only."]]),
            ("Summary", [["Dividends", "Currency", "Value"], ["Est. Franked Dividend", "AUD", 12.94]]),
            ("Transaction Overview",
            [
                Header.Split(','),
                ["ASX", "11/07/2025", "15/07/2025", "Stock", "Buy", "VAS", "Vanguard Australian Shares ETF", 5, "AUD", 106.24, -531.2, 0, 0, -531.2, ""],
                ["ASX", "31/07/2025", "04/08/2025", "Stock", "Buy", "VAS", "Vanguard Australian Shares ETF", 1, "AUD", 107.96, -107.96, 0, 0, -107.96, ""],
            ]));

        var sheets = XlsxCsv.Read(xlsx);
        Assert.Equal(["Important Notice", "Summary", "Transaction Overview"], sheets.Select(s => s.Name));
        Assert.StartsWith("\"The information contained in this document, is", sheets[0].Csv);
        Assert.Contains("Est. Franked Dividend,AUD,12.94", sheets[1].Csv);

        var text = BrokerCsv.WorkbookTrades(sheets);
        Assert.StartsWith("Market,Transaction Date", text);
        var p = BrokerCsv.Parse(BrokerCsv.Auto, text, Today);
        Assert.Equal(2, p.ValidCount);
        Assert.Equal([531.2m, 107.96m], p.ValidRows.Select(r => r.Quantity * r.Price));
        Assert.Equal(2, p.Lines[0].LineNumber); // Excel's row number
    }

    [Fact]
    public void Date_cells_and_float_noise_come_back_readable()
    {
        using var xlsx = Workbook(("Trades", [["Date", "Price"], [new DateTime(2025, 7, 11), 106.23999999999999]]));
        var csv = XlsxCsv.Read(xlsx)[0].Csv;
        Assert.Contains("2025-07-11,106.24", csv);
    }

    [Fact]
    public void A_file_that_isnt_a_workbook_is_refused()
    {
        using var notZip = new MemoryStream(Encoding.UTF8.GetBytes("Date,Code\n"));
        Assert.ThrowsAny<InvalidDataException>(() => XlsxCsv.Read(notZip));
        Assert.True(XlsxCsv.IsWorkbook("summary.XLSX"));
        Assert.False(XlsxCsv.IsWorkbook("trades.csv"));
    }

    /// <summary>A minimal .xlsx: strings shared (as Excel writes them), numbers as numbers, dates in a date style.</summary>
    private static MemoryStream Workbook(params (string Name, object[][] Rows)[] sheets)
    {
        var shared = new List<string>();
        int Share(string s)
        {
            var i = shared.IndexOf(s);
            if (i < 0) { shared.Add(s); i = shared.Count - 1; }
            return i;
        }
        static string Col(int i) => i < 26 ? ((char)('A' + i)).ToString() : Col(i / 26 - 1) + (char)('A' + i % 26);
        static string X(string s) => System.Security.SecurityElement.Escape(s)!;

        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string path, string xml)
            {
                using var w = new StreamWriter(zip.CreateEntry(path).Open(), new UTF8Encoding(false));
                w.Write(xml);
            }
            const string ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
            const string r = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
            var sheetList = new StringBuilder();
            var rels = new StringBuilder();
            for (var s = 0; s < sheets.Length; s++)
            {
                sheetList.Append($"<sheet name=\"{X(sheets[s].Name)}\" sheetId=\"{s + 1}\" r:id=\"rId{s + 1}\"/>");
                rels.Append($"<Relationship Id=\"rId{s + 1}\" Type=\"{r}/worksheet\" Target=\"worksheets/sheet{s + 1}.xml\"/>");
                var data = new StringBuilder();
                for (var row = 0; row < sheets[s].Rows.Length; row++)
                {
                    data.Append($"<row r=\"{row + 1}\">");
                    for (var c = 0; c < sheets[s].Rows[row].Length; c++)
                    {
                        var at = $"{Col(c)}{row + 1}";
                        data.Append(sheets[s].Rows[row][c] switch
                        {
                            string str when str.Length == 0 => "",
                            string str => $"<c r=\"{at}\" t=\"s\"><v>{Share(str)}</v></c>",
                            DateTime d => $"<c r=\"{at}\" s=\"1\"><v>{d.ToOADate()}</v></c>",
                            double d => $"<c r=\"{at}\"><v>{d.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}</v></c>",
                            var o => $"<c r=\"{at}\"><v>{Convert.ToString(o, System.Globalization.CultureInfo.InvariantCulture)}</v></c>",
                        });
                    }
                    data.Append("</row>");
                }
                Put($"xl/worksheets/sheet{s + 1}.xml", $"<worksheet xmlns=\"{ns}\"><sheetData>{data}</sheetData></worksheet>");
            }
            Put("xl/workbook.xml", $"<workbook xmlns=\"{ns}\" xmlns:r=\"{r}\"><sheets>{sheetList}</sheets></workbook>");
            Put("xl/_rels/workbook.xml.rels", $"<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">{rels}</Relationships>");
            Put("xl/styles.xml", $"<styleSheet xmlns=\"{ns}\"><cellXfs count=\"2\"><xf numFmtId=\"0\"/><xf numFmtId=\"14\"/></cellXfs></styleSheet>");
            Put("xl/sharedStrings.xml", $"<sst xmlns=\"{ns}\">{string.Concat(shared.Select(t => $"<si><t>{X(t)}</t></si>"))}</sst>");
        }
        ms.Position = 0;
        return ms;
    }
}
