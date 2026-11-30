// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class StGeorgeCsvTests
{
    private static readonly DateTime Today = new(2026, 11, 30);

    private const string Header =
        "Account Number,Account Name,AsxCode,Confirmation Number,Order Type,As at Date,Trade Date,Settlement Date,Avg Price,Exch Rate,Price,Quantity," +
        "Brokerage,GST,Stampduty,Application Fee,OtherCharge,Fee,Discount,Consideration,Reverse Confirmation Number";

    // Made-up account and figures, laid out (and adding up) as St.George's export does, trailing comma included
    private const string File = Header + """

        111111,MR TEST CLIENT,ABC:US,9001,Buy,2025-06-25,2025-06-26,2025-06-26,"2.9900 USD",1.549011,4.63150000,1200.000000000,59.00,0.00,0.00,0.00,0.00,0.00,0.00,5616.8000,0,
        111111,MR TEST CLIENT,XYZ:US,9002,Sell,2025-06-25,2025-06-26,2025-06-26,"103.2000 USD",1.528980,157.79070000,200.000000000,186.19,0.00,0.00,0.00,0.88,0.00,0.00,31371.0700,0,
        111111,MR TEST CLIENT,QRS,9003,Sell,,2024-01-12,2024-01-16,"1.1100 ",1.000000,1.11000000,5000.000000000,18.14,1.81,0.00,0.00,0.00,0.00,0.00,5530.0500,0,
        111111,MR TEST CLIENT,TUV,9004,Buy,,2020-10-08,2020-10-12,"2.8050 ",1.000000,2.80500000,295.000000000,0.00,0.00,0.00,0.00,0.00,0.00,0.00,827.4800,0,

        """;

    [Fact]
    public void Detects_the_confirmations_export() =>
        Assert.Equal(BrokerCsv.StGeorge, BrokerCsv.Detect(File));

    [Fact]
    public void Reads_asx_and_us_trades()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Auto, File, Today);
        Assert.Null(p.FileError);
        Assert.Equal(4, p.ValidCount);
        var rows = p.ValidRows.ToList();

        var buy = rows[0];
        Assert.Equal(("NASDAQ", "ABC", "Buy", "USD"), (buy.StockExchangeCode, buy.StockCode, buy.Type, buy.Currency));
        Assert.Equal(new DateTime(2025, 6, 25), buy.Date); // the US trade date, not St.George's next-day Trade Date
        Assert.Equal(1200m, buy.Quantity);
        Assert.Equal(2.99m, buy.Price);
        Assert.Equal(38.09m, buy.Brokerage); // 59.00 AUD at 1.549011 AUD per USD
        Assert.Equal(Math.Round(1 / 1.549011m, 10), buy.ExchangeRate);
        Assert.Contains("confirmation 9001", buy.Comment);
        Assert.Contains(p.Lines[0].Warnings, w => w.Contains(BrokerCsv.UsExchangeGuess)); // so the US listings lookup picks it up

        var sale = rows[1];
        Assert.Equal(("XYZ", "Sell", 103.2m), (sale.StockCode, sale.Type, sale.Price));
        Assert.Equal(Math.Round(187.07m / 1.528980m, 2), sale.Brokerage); // brokerage plus the other charge

        var asx = rows[2];
        Assert.Equal(("ASX", "QRS", "Sell", "AUD", 1m), (asx.StockExchangeCode, asx.StockCode, asx.Type, asx.Currency, asx.ExchangeRate));
        Assert.Equal(new DateTime(2024, 1, 12), asx.Date);
        Assert.Equal((1.11m, 19.95m), (asx.Price, asx.Brokerage)); // brokerage plus GST
        Assert.Empty(p.Lines[2].Warnings);

        Assert.Equal(0m, rows[3].Brokerage);
        Assert.Empty(p.Lines[3].Warnings); // 295 x 2.805 rounds to the 827.48 total
    }

    [Fact]
    public void Flags_a_line_that_does_not_add_up()
    {
        var p = BrokerCsv.ParseStGeorge(File.Replace("5530.0500", "5430.0500"), Today);
        Assert.Contains(p.Lines[2].Warnings, w => w.Contains("Check this trade"));
    }

    [Fact]
    public void Leaves_out_reversed_confirmations()
    {
        var reversal = "111111,MR TEST CLIENT,QRS,9005,Buy,,2024-01-12,2024-01-16,\"1.1100 \",1.000000,1.11000000,5000.000000000,18.14,1.81,0.00,0.00,0.00,0.00,0.00,5569.9500,9003,";
        var p = BrokerCsv.ParseStGeorge(File + reversal, Today);
        Assert.Equal(3, p.ValidCount);
        Assert.Equal(2, p.ErrorCount);
        Assert.DoesNotContain(p.ValidRows, r => r.Comment.Contains("9003") || r.Comment.Contains("9005"));
    }

    // CMC's "Confirmation - Historic.csv": older lines have no Exch Rate / Price values, so units, brokerage and GST sit two columns left
    private const string Historic = Header + """

        222222,MR TEST CLIENT,GOLD,9101,Buy,,30/06/2026,2/07/2026,53.09,1,53.09,18,0,0,0,0,0,0,0,955.62,0
        222222,MR TEST CLIENT,ABC,9102,Buy,,5/01/2022,7/01/2022,3.5,100,18.14,1.81,0,0,0,0,0,0,0,369.95,0
        222222,MR TEST CLIENT,DEF,9103,Sell,,31/03/2021,6/04/2021,9.27,17,18.14,1.81,0,0,0,0,0,0,0,137.64,0
        222222,MR TEST CLIENT,GHI:US,9104,Buy,14/12/2021,15/12/2021,16/12/2021,23.1223,22,59,0,0,0,0,0,0,0,0,567.69,0

        """;

    [Fact]
    public void Reads_cmc_historic_lines_with_the_shifted_columns()
    {
        Assert.Equal(BrokerCsv.StGeorge, BrokerCsv.Detect(Historic));
        var p = BrokerCsv.ParseStGeorge(Historic, Today);
        Assert.Equal(4, p.ValidCount);
        Assert.All(p.Lines, l => Assert.DoesNotContain(l.Warnings, w => w.Contains("Check this trade")));
        var rows = p.ValidRows.ToList();

        Assert.Equal((18m, 53.09m, 0m), (rows[0].Quantity, rows[0].Price, rows[0].Brokerage)); // the current layout, unchanged

        Assert.Equal(("ABC", "Buy", 100m, 3.5m, 19.95m, "AUD"), (rows[1].StockCode, rows[1].Type, rows[1].Quantity, rows[1].Price, rows[1].Brokerage, rows[1].Currency));
        Assert.Equal(new DateTime(2022, 1, 5), rows[1].Date);
        Assert.Equal(("DEF", "Sell", 17m, 9.27m, 19.95m), (rows[2].StockCode, rows[2].Type, rows[2].Quantity, rows[2].Price, rows[2].Brokerage));

        var us = rows[3];
        Assert.Equal(("NASDAQ", "GHI", "USD", 22m, 23.1223m, 59m), (us.StockExchangeCode, us.StockCode, us.Currency, us.Quantity, us.Price, us.Brokerage));
        Assert.Equal(new DateTime(2021, 12, 14), us.Date); // As at Date, the US trade date
        Assert.Contains(p.Lines[3].Warnings, w => w.Contains(BrokerCsv.UsExchangeGuess));
        Assert.Contains(p.Lines[3].Warnings, w => w.Contains("no exchange rate"));
    }

    [Fact]
    public void Picking_cmc_invest_reads_the_confirmations_export()
    {
        var p = BrokerCsv.Parse("cmc", Historic, Today);
        Assert.Null(p.FileError);
        Assert.Equal(4, p.ValidCount);
    }

    [Fact]
    public void Says_when_the_file_is_something_else() =>
        Assert.NotNull(BrokerCsv.ParseStGeorge("Date,Code,Quantity\n2024-01-01,ABC,1", Today).FileError);
}
