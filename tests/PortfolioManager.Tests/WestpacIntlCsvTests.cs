// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class WestpacIntlCsvTests
{
    private static readonly DateTime Today = new(2026, 11, 30);

    private const string Header = "Client ID,Trade Date,Value Date,Type,Instrument,Instrument ISIN,Instrument currency,Exchange Description,Instrument Symbol,Event,Booked Amount,Order ID,Conversion Rate,From Derivative,Underlying asset type";

    // Laid out as Westpac International's export (newest first), with made-up data
    private const string File = Header + """

        99990001,12-Mar-2026,12-Mar-2026,Corporate action,Sample Quantum ETF,US0000000001,USD,NASDAQ,QQQX:xnas,Cash dividend,4.20,,1.5,No,
        99990001,02-Mar-2026,02-Mar-2026,Cash Transfer,,,AUD,Unknown,,Withdrawal,-1000,,1,No,
        99990001,20-Feb-2026,20-Feb-2026,Corporate action,Sample Metals ETF,US0000000002,USD,New York Stock Exchange (ARCA),MTLX:arcx,Stock split 2:1,0,,1.6,No,
        99990001,10-Feb-2026,11-Feb-2026,Trade,Sample Metals ETF,US0000000002,USD,New York Stock Exchange (ARCA),MTLX:arcx,Sell -10 @ 60.00 USD,952.00,5000000002,1.6,No,
        99990001,14-Jan-2026,16-Jan-2026,Trade,Sample Holdings Ltd,AU0000000003,AUD,ASX,ABC:xasx,Buy 100 @ 2.50 AUD,-259.95,5000000003,1,No,
        99990001,13-Jan-2026,14-Jan-2026,Trade,Sample Mystery Inc,US0000000004,USD,Unknown,XYZQ:xoth,Buy 5 @ 10.00 USD,-82.50,5000000004,1.5,No,
        99990001,12-Jan-2026,13-Jan-2026,Trade,Sample Quantum ETF,US0000000001,USD,NASDAQ,QQQX:xnas,Buy 20 @ 50.00 USD,-1507.50,5000000001,1.5,No,
        99990001,12-Jan-2026,12-Jan-2026,Cash Transfer,,,AUD,Unknown,,Deposit,5000,,1,No,

        """;

    [Fact]
    public void Detects_the_export() =>
        Assert.Equal(BrokerCsv.WestpacIntl, BrokerCsv.Detect(File));

    [Fact]
    public void Reads_the_trades()
    {
        var p = BrokerCsv.Parse(BrokerCsv.Auto, File, Today);
        Assert.Null(p.FileError);
        Assert.Equal(4, p.ValidCount);
        Assert.Single(p.Lines, l => l.Value is null); // the split, shown as an error; dividend and cash lines dropped
        Assert.Contains(p.Lines, l => l.Value is null && l.Errors.Any(e => e.Contains("Stock split")));
        var rows = p.ValidRows.ToList();

        var sell = rows[0];
        Assert.Equal(("NYSEARCA", "MTLX", "Sell", "USD"), (sell.StockExchangeCode, sell.StockCode, sell.Type, sell.Currency));
        Assert.Equal(new DateTime(2026, 2, 10), sell.Date);
        Assert.Equal((10m, 60m, 5m), (sell.Quantity, sell.Price, sell.Brokerage));
        Assert.Equal(0.625m, sell.ExchangeRate);

        var asx = rows[1];
        Assert.Equal(("ASX", "ABC", "Buy", "AUD"), (asx.StockExchangeCode, asx.StockCode, asx.Type, asx.Currency));
        Assert.Equal((100m, 2.5m, 9.95m), (asx.Quantity, asx.Price, asx.Brokerage));

        var guess = p.Lines.Single(l => l.Value?.StockCode == "XYZQ");
        Assert.Equal("NASDAQ", guess.Value!.StockExchangeCode);
        Assert.Contains(guess.Warnings, w => w.Contains(BrokerCsv.UsExchangeGuess));
        Assert.Equal(5m, guess.Value.Brokerage); // 82.50 / 1.5 = 55.00 USD less 50.00

        var buy = rows[3];
        Assert.Equal(("NASDAQ", "QQQX", "Buy", "USD"), (buy.StockExchangeCode, buy.StockCode, buy.Type, buy.Currency));
        Assert.Equal(new DateTime(2026, 1, 12), buy.Date);
        Assert.Equal((20m, 50m, 5m), (buy.Quantity, buy.Price, buy.Brokerage));
        Assert.Equal(1507.50m, Math.Round((buy.Quantity * buy.Price + buy.Brokerage) / buy.ExchangeRate, 2));
        Assert.DoesNotContain(p.Lines.Single(l => l.Value?.StockCode == "QQQX").Warnings, w => w.Contains(BrokerCsv.UsExchangeGuess));
    }

    [Fact]
    public void Says_when_the_file_is_something_else() =>
        Assert.NotNull(BrokerCsv.ParseWestpacIntl("Date,Code,Quantity\n2024-01-01,ABC,1", Today).FileError);
}
