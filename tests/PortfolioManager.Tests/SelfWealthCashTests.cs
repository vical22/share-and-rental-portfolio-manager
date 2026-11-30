// COU addition (see cou/README.md)
using PortfolioManager.Core.Imports;

namespace PortfolioManager.Tests;

public class SelfWealthCashTests
{
    private static readonly DateTime Today = new(2026, 11, 30);

    private const string Header = "TransactionDate,Comment,Credit,Debit,Balance * Please note, this is not a bank statement.";

    private const string Aud = Header + """

        ,Opening Balance,,,0.000000
        2022-04-08 10:31:32,Deposit,5000.00,,5000.000000
        2022-04-08 12:11:11,Order 14: Buy 3 ABC @ $10.61,,31.83,4968.170000
        2022-04-08 12:11:11,Order 14: Buy 21 ABC @ $10.61,,222.81,4745.360000
        2022-04-08 12:11:11,Order 14: Brokerage BUY ABC,,9.50,4735.860000
        2022-04-11 10:18:18,Order 15: Brokerage BUY 88E,,9.50,4726.360000
        2022-04-11 10:18:20,Order 15: Buy 300380 88E @ $0.016,,4806.08,-79.720000
        2022-05-13 14:18:44,Order 21: Buy 3 XYZ @ $50.075,,150.23,1000.000000
        2022-05-13 14:18:44,Order 21: Buy 6 XYZ @ $50.08,,300.48,699.520000
        2023-01-17 12:49:57,Order 50: Sell 210 XYZ @ $49.05,10300.50,,11000.000000
        2023-01-26 06:49:20,"Transfer 10,000.00 AUD to USD. Estimate 1 AUD = 0.697054 USD",,10000.00,1000.000000
        2026-06-25 11:18:25,Order 193: Buy 210 360 @ $23.75,,4987.50,13.210000
        2026-06-25 11:18:30,Order 193: Brokerage BUY 360,,9.50,3.710000
        ,Closing Balance at end of day 30 June 2026,,,3.710000
        """;

    private const string Usd = Header + """

        ,Opening Balance,,,0.000000
        2021-08-16 14:09:25,"Transfer 5,000.00 AUD TO USD. 1 AUD = 0.727288 USD",3636.44,,3636.440000
        2021-08-26 23:30:05,Order 5: Brokerage BUY MSFT,,9.50,3626.940000
        2021-08-26 23:30:07,Order 5: Buy 12 MSFT @ $301.00,,3612.00,14.940000
        2021-11-15 00:00:00,13 AAPL CASHDIV @ USD 0.22,2.42,,14.450000
        2023-03-10 00:00:00,WHT 12 MSFT CASHDIV @ USD 0.68,,1.22,55.620000
        2023-03-22 03:52:39,Order 75: Sell 12 MSFT @ $310.00,3720.00,,3775.000000
        2023-03-22 03:52:39,Order 75: Brokerage SELL MSFT,,9.50,3765.500000
        2023-03-22 03:52:39,Order 75: Exchange Fees SELL MSFT,,0.07,3765.430000
        2025-09-02 23:35:23,Order 187: Sell 3 TSM @ $228.00,684.00,,710.040000
        2025-09-02 23:35:24,Order 187: Sell 30 TSM @ $228.00,6840.00,,7550.040000
        2025-09-02 23:35:29,Order 187: Brokerage SELL TSM,,9.50,7540.540000
        2025-09-04 14:43:59,"Transfer 7,540.53 USD to AUD. Estimate 1 USD = 1.512743 AUD",,7540.53,0.000000
        ,Closing Balance at end of day 30 June 2026,,,8.220000
        """;

    [Fact]
    public void Aud_cash_report_adds_up_each_order_and_takes_its_brokerage()
    {
        var p = BrokerCsv.Parse(BrokerCsv.SelfWealthAud, Aud, Today);
        Assert.Null(p.FileError);
        Assert.All(p.Lines, l => Assert.Empty(l.Errors));
        var rows = p.ValidRows.ToList();
        Assert.Equal(5, rows.Count); // deposit, transfer, opening and closing lines are left out

        Assert.Equal(("ASX", "ABC", "Buy", 24m, 10.61m, 9.5m, "AUD"),
            (rows[0].StockExchangeCode, rows[0].StockCode, rows[0].Type, rows[0].Quantity, rows[0].Price, rows[0].Brokerage, rows[0].Currency));
        Assert.Equal(new DateTime(2022, 4, 8), rows[0].Date);
        // Brokerage before the fill still belongs to the order; codes can start with a digit
        Assert.Equal(("88E", 300380m, 0.016m, 9.5m), (rows[1].StockCode, rows[1].Quantity, rows[1].Price, rows[1].Brokerage));
        // Two prices in one order: the average from the amounts, no brokerage line means none
        Assert.Equal(("XYZ", 9m, 50.078889m, 0m), (rows[2].StockCode, rows[2].Quantity, rows[2].Price, rows[2].Brokerage));
        Assert.Equal(("Sell", 210m, 49.05m), (rows[3].Type, rows[3].Quantity, rows[3].Price));
        Assert.Equal(("360", 210m, 23.75m, 9.5m), (rows[4].StockCode, rows[4].Quantity, rows[4].Price, rows[4].Brokerage));
        Assert.All(rows, r => Assert.Equal(1m, r.ExchangeRate));
        Assert.Contains("(Order 14)", rows[0].Comment);
        Assert.Contains("2 fills", p.Lines[0].Text);
    }

    [Fact]
    public void Usd_cash_report_is_in_usd_with_exchange_fees_in_brokerage()
    {
        var p = BrokerCsv.Parse(BrokerCsv.SelfWealthUsd, Usd, Today);
        Assert.Null(p.FileError);
        Assert.All(p.Lines, l => Assert.Empty(l.Errors));
        var rows = p.ValidRows.ToList();
        Assert.Equal(3, rows.Count); // dividends and withholding tax are left out

        Assert.Equal(("NASDAQ", "MSFT", "Buy", 12m, 301m, 9.5m, "USD"),
            (rows[0].StockExchangeCode, rows[0].StockCode, rows[0].Type, rows[0].Quantity, rows[0].Price, rows[0].Brokerage, rows[0].Currency));
        Assert.Equal(new DateTime(2021, 8, 26), rows[0].Date);
        Assert.Equal(("Sell", 310m, 9.57m), (rows[1].Type, rows[1].Price, rows[1].Brokerage));
        Assert.Equal(("TSM", 33m, 228m, 9.5m), (rows[2].StockCode, rows[2].Quantity, rows[2].Price, rows[2].Brokerage));
        // No rate in the file: 1 here, the import page fills it from the FX close
        Assert.All(p.Lines, l => Assert.Contains(l.Warnings, w => w.Contains("NASDAQ")));
        Assert.All(p.Lines, l => Assert.Contains(l.Warnings, w => w.Contains("no exchange rate")));
    }

    [Fact]
    public void Cash_reports_are_recognised_and_told_apart()
    {
        Assert.Equal(BrokerCsv.SelfWealthAud, BrokerCsv.Detect(Aud));
        Assert.Equal(BrokerCsv.SelfWealthUsd, BrokerCsv.Detect(Usd));
        Assert.Equal(5, BrokerCsv.Parse(BrokerCsv.Auto, Aud, Today).ValidCount);
        Assert.Equal(3, BrokerCsv.Parse(BrokerCsv.Auto, Usd, Today).ValidCount);
        Assert.Contains(BrokerCsv.Formats, f => f.Id == BrokerCsv.SelfWealthAud);
        Assert.Contains(BrokerCsv.Formats, f => f.Id == BrokerCsv.SelfWealthUsd);

        // Without transfers: dividends mean the USD account
        var noTransfers = Header + "\n2021-11-15 00:00:00,13 AAPL CASHDIV @ USD 0.22,2.42,,2.42\n2021-11-16 00:30:00,Order 9: Buy 1 AAPL @ $150.00,,150.00,0\n";
        Assert.Equal(BrokerCsv.SelfWealthUsd, BrokerCsv.Detect(noTransfers));
    }

    [Fact]
    public void Picking_the_wrong_account_warns()
    {
        var p = BrokerCsv.Parse(BrokerCsv.SelfWealthAud, Usd, Today);
        Assert.All(p.Lines, l => Assert.Contains(l.Warnings, w => w.Contains("USD account")));
    }
}
