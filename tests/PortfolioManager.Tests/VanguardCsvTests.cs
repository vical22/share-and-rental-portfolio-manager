// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class VanguardCsvTests
{
    private static readonly DateTime Today = new(2026, 11, 29);

    private const string Csv = """
        Account number,Investment,Product ID,Product Type,Trade Date,Type,Unit Price,Quantity,Value
        12345678,Vanguard Australian Shares Index ETF,VAS,ETF,24-Sep-25,Buy Trade,109.74,46,5048.04
        12345678,Vanguard MSCI Index International Shares ETF,VGS,ETF,2-May-25,Buy Trade,101.786,47,4783.94
        12345678,Vanguard Australian Shares Index ETF,VAS,ETF,3-Oct-25,Sell Trade,110.5,10,1105
        12345678,Vanguard Australian Shares Index ETF,VAS,ETF,1-Oct-25,Distribution,0.9,46,41.4

        """;

    [Fact]
    public void Vanguard_trades_map_to_the_standard_columns()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Vanguard, Csv, Today);
        Assert.Null(p.FileError);
        Assert.All(p.Lines, l => Assert.Empty(l.Errors));
        Assert.Equal(3, p.ValidCount);

        var first = p.ValidRows.First();
        Assert.Equal(("ASX", "VAS", "Vanguard Australian Shares Index ETF", "Buy", 46m, 109.74m, 0m, "AUD"),
            (first.StockExchangeCode, first.StockCode, first.Name, first.Type, (decimal)first.Quantity, first.Price, first.Brokerage, first.Currency));
        Assert.Equal(new DateTime(2025, 9, 24), first.Date);
        var second = p.ValidRows.ElementAt(1);
        Assert.Equal((new DateTime(2025, 5, 2), 101.786m), (second.Date, second.Price));
        Assert.Equal("Sell", p.ValidRows.Last().Type);
        Assert.Contains("Vanguard", first.Comment);
    }

    [Fact]
    public void Vanguard_file_is_recognised_automatically()
    {
        Assert.Equal(BrokerCsv.Vanguard, BrokerCsv.Detect(Csv));
        Assert.Equal(3, BrokerCsv.Parse(BrokerCsv.Auto, Csv, Today).ValidCount);
        Assert.Contains(BrokerCsv.Formats, f => f.Id == BrokerCsv.Vanguard);
    }

    [Fact]
    public void A_file_that_is_not_Vanguard_says_so()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Vanguard, "Date,Code,Quantity\n2026-01-01,VAS,1\n", Today);
        Assert.NotNull(p.FileError);
    }
}
