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

    [Fact]
    public void Says_when_the_file_is_something_else() =>
        Assert.NotNull(BrokerCsv.ParseStGeorge("Date,Code,Quantity\n2024-01-01,ABC,1", Today).FileError);
}
