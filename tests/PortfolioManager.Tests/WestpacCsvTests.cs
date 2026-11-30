// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class WestpacCsvTests
{
    private static readonly DateTime Today = new(2026, 11, 30);

    private const string Header = "Date,Reference,Type,Detail,Debit ($),Credit ($),Balance ($),";

    // Laid out exactly as Westpac's export (newest first, padded quoted amounts, trailing comma, blank lines), with made-up data
    private const string File = Header + """

        20/03/2024,CR2024032000001,Payment,Completion Client Pay : Paid by DIRECT_ENTRY,"  990.05   ",,0.00,
        15/03/2024,T20240315000002-1,Contract,S 50 XYZ @ 20.000000,,"  990.05   ","  990.05   ",
        12/03/2024,T20240312000009-1,Contract Cancellation,B 10 QQQ @ 3.000000,,"  39.95   ",0.00,
        05/02/2024,CR2024020500001,Receipt,Completion Client Pay Receive : Received by DIRECT_ENTRY,,"  1,159.95   ",0.00,
        01/02/2024,T20240201000001-1,Contract,B 100 ABC @ 11.500000,"  1,159.95   ",,"  1,159.95   ",
        01/02/2024,T20240201000003-1,Contract,Something odd,"  10.00   ",,"  10.00   ",


        """;

    [Fact]
    public void Detects_the_export() =>
        Assert.Equal(BrokerCsv.Westpac, BrokerCsv.Detect(File));

    [Fact]
    public void Reads_the_trades()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Auto, File, Today);
        Assert.Null(p.FileError);
        Assert.Equal(2, p.ValidCount);
        Assert.Equal(4, p.Lines.Count); // 2 trades + the cancellation and the odd Contract shown as errors; cash lines dropped
        var rows = p.ValidRows.ToList();

        var sale = rows[0];
        Assert.Equal(("ASX", "XYZ", "Sell", "AUD"), (sale.StockExchangeCode, sale.StockCode, sale.Type, sale.Currency));
        Assert.Equal(new DateTime(2024, 3, 15), sale.Date);
        Assert.Equal((50m, 20m, 9.95m), (sale.Quantity, sale.Price, sale.Brokerage));

        var buy = rows[1];
        Assert.Equal(("ASX", "ABC", "Buy"), (buy.StockExchangeCode, buy.StockCode, buy.Type));
        Assert.Equal(new DateTime(2024, 2, 1), buy.Date);
        Assert.Equal((100m, 11.5m, 9.95m), (buy.Quantity, buy.Price, buy.Brokerage));
        Assert.Contains("T20240201000001-1", buy.Comment);

        Assert.Contains(p.Lines, l => l.Value is null && l.Errors.Any(e => e.Contains("Contract Cancellation")));
        Assert.Contains(p.Lines, l => l.Value is null && l.Errors.Any(e => e.Contains("Detail")));
    }

    [Fact]
    public void Says_when_the_file_is_something_else() =>
        Assert.NotNull(BrokerCsv.ParseWestpac("Date,Code,Quantity\n2024-01-01,ABC,1", Today).FileError);
}
