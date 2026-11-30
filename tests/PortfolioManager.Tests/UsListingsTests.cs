// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class UsListingsTests
{
    private static readonly DateTime Today = new(2026, 11, 30);

    private const string Usd = "TransactionDate,Comment,Credit,Debit,Balance * Please note, this is not a bank statement." + """

        2021-08-16 14:09:25,"Transfer 5,000.00 AUD TO USD. 1 AUD = 0.727288 USD",3636.44,,3636.440000
        2021-08-26 23:30:07,Order 5: Buy 12 MSFT @ $301.00,,3612.00,24.440000
        2021-10-14 00:50:12,Order 8: Buy 3 TSM @ $109.00,,327.00,0
        2021-11-05 00:30:06,Order 11: Buy 32 SKLZ @ $11.30,,361.60,0
        """;

    [Fact]
    public void Guessed_us_exchanges_take_the_one_found()
    {
        var p = BrokerCsv.Parse(BrokerCsv.SelfWealthUsd, Usd, Today);
        Assert.Equal(["MSFT", "TSM", "SKLZ"], UsListingLookup.GuessedCodes(p));

        var found = new Dictionary<string, UsListing>(StringComparer.OrdinalIgnoreCase)
        {
            ["MSFT"] = new("MSFT", "NASDAQ", "Microsoft Corporation", "the US listings"),
            ["TSM"] = new("TSM", "NYSE", "Taiwan Semiconductor Manufacturing Company Ltd.", "the US listings"),
        };
        var rows = UsListingLookup.Apply(p, found).Lines;

        Assert.Equal(("NASDAQ", "Microsoft Corporation"), (rows[0].Value!.StockExchangeCode, rows[0].Value!.Name));
        Assert.Equal("NYSE", rows[1].Value!.StockExchangeCode);
        Assert.Contains("NYSE|TSM|BUY", rows[1].Value!.Key);
        Assert.DoesNotContain(rows[1].Warnings, w => w.Contains(BrokerCsv.UsExchangeGuess));
        Assert.Contains(rows[1].Warnings, w => w.Contains("Exchange NYSE from the US listings"));
        // Not found: stays on NASDAQ with the note to check it
        Assert.Equal("NASDAQ", rows[2].Value!.StockExchangeCode);
        Assert.Contains(rows[2].Warnings, w => w.Contains(BrokerCsv.UsExchangeGuess));
    }

    [Fact]
    public void Moomoo_us_trades_are_looked_up_too_and_asx_trades_are_not()
    {
        const string moomoo = """
            Market,Transaction Date,Settlement Date,Security Type,Direction,Security Code,Security Name,Quantity,Currency,Avg Price,Transaction Amount,Transaction Fee(Inc.GST),GST,Net Amount,Comment
            ASX,11/07/2025,15/07/2025,Stock,Buy,VAS,Vanguard Australian Shares ETF,5,AUD,106.24,-531.2,0,0,-531.2,
            US,02/09/2025,03/09/2025,Stock,Buy,TSM,Taiwan Semi,2,USD,230.123,-460.25,0.99,0,-461.24,
            """;
        var p = BrokerCsv.Parse(BrokerCsv.Moomoo, moomoo, Today);
        Assert.Equal(["TSM"], UsListingLookup.GuessedCodes(p));
        var rows = UsListingLookup.Apply(p, new Dictionary<string, UsListing> { ["TSM"] = new("TSM", "NYSE", "x", "the US listings") }).Lines;
        Assert.Equal(("ASX", "NYSE"), (rows[0].Value!.StockExchangeCode, rows[1].Value!.StockExchangeCode));
        Assert.Equal("Taiwan Semi", rows[1].Value!.Name); // the file's own name is kept
    }
}
