// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class StakeCsvTests
{
    private static readonly DateTime Today = new(2026, 11, 30);

    // Investment Activity report (FY2025 on), as XlsxCsv writes its two sheets; made-up trades
    private const string AusSheet = """
        Trade Date,Settlement Date,Symbol,Name,Side,Trade Identifier,Units,Avg. Price,Value,Fees,GST,Total Value,Currency
        2025-08-04,2025-08-06,ABC , Abc Mining,Buy,C1000001,100,2.5,250,2.73,0.27,253,AUD
        2025-09-10,2025-09-12,ABC , Abc Mining,Sell,C1000002,100,3.1,310,2.73,0.27,307,AUD

        """;

    private const string WallStSheet = """
        Trade Date,Settlement Date,Symbol,Name,Side,Trade Identifier,Units,Avg. Price,Value,Fees,GST,Total Value,Currency,AUD/USD rate
        2025-10-02,2025-10-03,XYZ , Xyz Corp,Buy,3800000001,10,12.5,125,0,0,125,USD,$1.500
        2025-10-02,2025-10-03,XYZ , Xyz Corp,Buy,3800000002,0.4,12.5,5,3,0,8,USD,$1.500
        2025-11-20,2025-11-21,XYZ , Xyz Corp,Sell,3800000003,10.4,15,156,3,0,153,USD,$1.600

        """;

    // Older Account Summary, Wall St: Trades sheet (Excel dates come out as yyyy-MM-dd)
    private const string OldWallSt = """
        DATE (US),SETTLEMENT DATE (US),REFERENCE,SYMBOL,SIDE,UNITS,EFFECTIVE PRICE (USD),BROKERAGE FEE (USD),TAF FEE (USD),SEC FEE (USD),VALUE (USD),FX RATE,LOCAL CURRENCY VALUE
        2021-11-19,2021-11-23,AAAA000001,QRS,B,20,50,0,0,0,-1000,1.25,-1250
        2021-11-22,2021-11-22,AAAA000002,FREE,B,1,0,0,0,0,0,1.38,0
        2024-06-04,2024-06-05,AAAA000003,QRS,S,20,60,3,0.01,0.04,1196.95,1.5,1795.425

        """;

    // Older Account Summary, AUS: Trades sheet
    private const string OldAus = """
        SYMBOL,DATE,SETTLEMENT DATE,SIDE,UNITS,EFFECTIVE PRICE,NET AMOUNT,BROKERAGE  (INC. GST),GST,Contract Note
        DEF,05-03-2023 10:15:00,07-03-2023,BUY,200,4,-803,3,0.27,N900001

        """;

    [Fact]
    public void Detects_each_layout()
    {
        Assert.Equal(BrokerCsv.Stake, BrokerCsv.Detect(AusSheet));
        Assert.Equal(BrokerCsv.Stake, BrokerCsv.Detect(WallStSheet));
        Assert.Equal(BrokerCsv.Stake, BrokerCsv.Detect(OldWallSt));
        Assert.Equal(BrokerCsv.Stake, BrokerCsv.Detect(OldAus));
    }

    [Fact]
    public void Joins_the_Aus_and_Wall_St_sheets_of_a_workbook()
    {
        var sheets = new[]
        {
            new XlsxSheet("Disclaimers", "Notes\nSome text\n"),
            new XlsxSheet("Summary", "Total Buy Value,Total Sell value,Currency\n0,0,AUD\n"),
            new XlsxSheet("Aus Equities", AusSheet),
            new XlsxSheet("Wall St Equities", WallStSheet),
        };
        var text = BrokerCsv.WorkbookTrades(sheets);
        var p = BrokerCsv.Parse(BrokerCsv.Auto, text, Today);
        Assert.Null(p.FileError);
        Assert.Equal(5, p.ValidCount);
    }

    [Fact]
    public void Reads_the_activity_report()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Stake, AusSheet + WallStSheet, Today);
        Assert.Null(p.FileError);
        var rows = p.ValidRows.ToList();
        Assert.Equal(5, rows.Count);

        var buy = rows[0];
        Assert.Equal(("ASX", "ABC", "Abc Mining", "Buy", "AUD"), (buy.StockExchangeCode, buy.StockCode, buy.Name, buy.Type, buy.Currency));
        Assert.Equal(new DateTime(2025, 8, 4), buy.Date);
        Assert.Equal((100m, 2.5m, 3m, 1m), (buy.Quantity, buy.Price, buy.Brokerage, buy.ExchangeRate));
        Assert.Equal((3.1m, 3m), (rows[1].Price, rows[1].Brokerage)); // sale: Value 310 - Total 307

        var us = rows[3];
        Assert.Equal(("NASDAQ", "XYZ", "Buy", "USD"), (us.StockExchangeCode, us.StockCode, us.Type, us.Currency));
        Assert.Equal((0.4m, 12.5m, 3m), (us.Quantity, us.Price, us.Brokerage));
        Assert.Equal(Math.Round(1m / 1.5m, 8), us.ExchangeRate); // file's AUD per USD, turned round
        Assert.Contains(p.Lines[3].Warnings, w => w.Contains(BrokerCsv.UsExchangeGuess));
        Assert.Equal(("Sell", 15m, 3m), (rows[4].Type, rows[4].Price, rows[4].Brokerage));
        Assert.Equal(Math.Round(1m / 1.6m, 8), rows[4].ExchangeRate);
    }

    [Fact]
    public void Reads_the_older_Wall_St_summary()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Auto, OldWallSt, Today);
        Assert.Null(p.FileError);
        var rows = p.ValidRows.ToList();
        Assert.Equal(3, rows.Count);
        Assert.Equal(("NASDAQ", "QRS", "Buy", "USD"), (rows[0].StockExchangeCode, rows[0].StockCode, rows[0].Type, rows[0].Currency));
        Assert.Equal((20m, 50m, 0m, 0.8m), (rows[0].Quantity, rows[0].Price, rows[0].Brokerage, rows[0].ExchangeRate));
        Assert.Contains(p.Lines[1].Warnings, w => w.Contains("price is 0"));
        var sale = rows[2];
        Assert.Equal(("Sell", new DateTime(2024, 6, 4), 60m, 3.05m), (sale.Type, sale.Date, sale.Price, sale.Brokerage));
        Assert.DoesNotContain(p.Lines[2].Warnings, w => w.Contains("Stake's total"));
    }

    [Fact]
    public void Reads_the_older_AUS_summary()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Auto, OldAus, Today);
        Assert.Null(p.FileError);
        var row = Assert.Single(p.ValidRows);
        Assert.Equal(("ASX", "DEF", "Buy", "AUD"), (row.StockExchangeCode, row.StockCode, row.Type, row.Currency));
        Assert.Equal((new DateTime(2023, 3, 5), 200m, 4m, 3m), (row.Date, row.Quantity, row.Price, row.Brokerage));
        Assert.DoesNotContain(p.Lines[0].Warnings, w => w.Contains("Stake's total"));
    }

    [Fact]
    public void An_empty_report_says_so()
    {
        var header = AusSheet.Split('\n')[0] + "\n";
        Assert.Equal("The Stake report has no buys or sells in it.", BrokerCsv.ParseStake(header, Today).FileError);
    }

    [Fact]
    public void Says_when_the_file_is_something_else() =>
        Assert.NotNull(BrokerCsv.ParseStake("Date,Code,Quantity\n2024-01-01,ABC,1", Today).FileError);
}
