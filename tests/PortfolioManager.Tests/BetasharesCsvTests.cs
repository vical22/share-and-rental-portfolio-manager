// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class BetasharesCsvTests
{
    private static readonly DateTime Today = new(2026, 11, 29);

    private const string Csv = """
        Effective Date,Activity Type,Gross,Symbol,Brokerage,Price,Quantity,Details
        25/06/2026,Withdrawal,-$115843.25,,,,,""
        23/06/2026,Sell,$44707.83762954601,VAS:AU,,$109.76,-407.3235935636480500,""
        23/06/2026,Buy,-$1000.00,RCKT:AU,,$11.17,89.5255147717099400,""
        17/06/2026,Distribution reinvestment,-$6.22,YMAX:AU,,$7.52,0.8272911537800539,""
        17/06/2026,Distribution,$6.221229476426,YMAX:AU,,,,""
        01/06/2026,Deposit,$10000.00,,,,,""
        28/10/2025,Securities transfer in,,VGS:AU,,$126.29,2.0000000000000000,""
        """;

    [Fact]
    public void Betashares_buys_sells_and_reinvestments_map_to_the_standard_columns()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Betashares, Csv, Today);
        Assert.Null(p.FileError);
        Assert.All(p.Lines, l => Assert.Empty(l.Errors));
        Assert.Equal(3, p.ValidCount);

        var rows = p.ValidRows.ToList();
        Assert.Equal(("ASX", "VAS", "Sell", 407.32359356m, 109.76m, 0m, "AUD"),
            (rows[0].StockExchangeCode, rows[0].StockCode, rows[0].Type, rows[0].Quantity, rows[0].Price, rows[0].Brokerage, rows[0].Currency));
        Assert.Equal(new DateTime(2026, 6, 23), rows[0].Date);
        Assert.Equal(("RCKT", "Buy", 89.52551477m), (rows[1].StockCode, rows[1].Type, rows[1].Quantity));
        Assert.Equal(("YMAX", "Buy"), (rows[2].StockCode, rows[2].Type));
        Assert.Contains("distribution reinvestment", rows[2].Comment);
    }

    [Fact]
    public void Betashares_file_is_recognised_automatically()
    {
        Assert.Equal(BrokerCsv.Betashares, BrokerCsv.Detect(Csv));
        Assert.Equal(3, BrokerCsv.Parse(BrokerCsv.Auto, Csv, Today).ValidCount);
        Assert.Contains(BrokerCsv.Formats, f => f.Id == BrokerCsv.Betashares);
    }

    [Fact]
    public void Units_round_on_the_running_holding_so_a_full_sale_ends_at_zero()
    {
        var csv = """
            Effective Date,Activity Type,Gross,Symbol,Brokerage,Price,Quantity,Details
            03/06/2026,Sell,$300.00,GEAR:AU,,$30.00,-10.0000000080000000,""
            02/06/2026,Buy,-$150.00,GEAR:AU,,$30.00,5.0000000040000000,""
            01/06/2026,Buy,-$150.00,GEAR:AU,,$30.00,5.0000000040000000,""
            """;
        var rows = BrokerCsv.Parse(BrokerCsv.Betashares, csv, Today).ValidRows.ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(0m, rows.Sum(r => r.Type == "Buy" ? r.Quantity : -r.Quantity));
    }

    [Fact]
    public void A_file_that_is_not_Betashares_says_so()
    {
        Assert.NotNull(BrokerCsv.Parse(BrokerCsv.Betashares, "Date,Code,Quantity\n2026-01-01,VAS,1\n", Today).FileError);
    }
}
