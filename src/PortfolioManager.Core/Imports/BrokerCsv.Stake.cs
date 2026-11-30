// COU addition (see cou/README.md): Stake trade reports, replacing the original "stake" entry (which fell through to the
// generic header reader and found nothing). Three layouts, all .xlsx:
//   * Investment Activity report (FY2025 on): sheets "Aus Equities" and "Wall St Equities", the same columns, the Wall St
//     sheet with an "AUD/USD rate" column ("$1.516" = AUD per USD).
//   * Older Account Summary, Wall St: sheet "Trades" with DATE (US), SIDE B/S, EFFECTIVE PRICE (USD), BROKERAGE/TAF/SEC FEE (USD),
//     VALUE (USD) (negative for a buy) and FX RATE (AUD per USD).
//   * Older Account Summary, AUS: sheet "Trades" with SYMBOL, DATE, SIDE, UNITS, EFFECTIVE PRICE, NET AMOUNT, BROKERAGE (INC. GST).
// WorkbookTrades joins every Stake sheet of a workbook, so the AUS and Wall St sheets of one report import together.
using System.Globalization;

namespace PortfolioManager.Core.Imports;

public static partial class BrokerCsv
{
    public const string Stake = "stake";

    // A property, not a field: Formats (in BrokerCsv.cs) reads it, and field order across partial files isn't fixed
    internal static BrokerFormat StakeFormat => new(Stake, "Stake",
        "Upload the .xlsx as Stake gives it: the Investment Activity report (Aus Equities and Wall St Equities sheets, FY2025 on), " +
        "or the older Account Summary for AUS or Wall St (its Trades sheet). Fees are what Stake charged (brokerage, GST, SEC and TAF fees). " +
        "Wall St trades are in USD at the report's own AUD/USD rate, on the US trade date. Dividends, deposits and corporate actions " +
        "(splits) are left out: enter splits on the holding yourself.");

    private enum StakeLayout { Activity, WallSt, Aus }

    private static StakeLayout? StakeLayoutOf(IReadOnlyList<string> c)
    {
        if (c.Contains("trade date") && c.Contains("symbol") && c.Contains("side") && c.Contains("trade identifier") && c.Contains("avg price"))
            return StakeLayout.Activity;
        if (c.Contains("date us") && c.Contains("symbol") && c.Contains("side") && c.Contains("effective price usd"))
            return StakeLayout.WallSt;
        if (c.Contains("symbol") && c.Contains("side") && c.Contains("effective price") && c.Contains("contract note"))
            return StakeLayout.Aus;
        return null;
    }

    /// <summary>True when the header row is one of Stake's trade sheets.</summary>
    internal static bool LooksLikeStake(IReadOnlyList<string> cleaned) => StakeLayoutOf(cleaned) is not null;

    /// <summary>Every Stake trade sheet of a workbook, joined; null when the workbook has none.</summary>
    internal static string? StakeSheets(IReadOnlyList<XlsxSheet> sheets)
    {
        var stake = sheets.Where(s => CsvImport.Lines(s.Csv).Take(30)
            .Any(l => LooksLikeStake(CsvImport.Split(l.Text).Select(Clean).ToList()))).ToList();
        return stake.Count == 0 ? null : string.Concat(stake.Select(s => s.Csv.TrimEnd('\n') + "\n"));
    }

    /// <summary>
    /// One line per trade (Stake gives the whole-share and fractional parts of one order as two lines; both are kept).
    /// A header line can come again further down (the next sheet), and it switches the layout from there on.
    /// </summary>
    public static ImportPreview<ShareTradeRow> ParseStake(string text, DateTime today, string defaultCurrency = "AUD")
    {
        var all = CsvImport.Lines(text).ToList();
        List<string>? header = null;
        StakeLayout layout = default;
        var sawHeader = false;
        static string At(IReadOnlyList<string> f, int i) => i >= 0 && i < f.Count ? f[i].Trim() : "";

        var lines = new List<ParsedLine<ShareTradeRow>>();
        foreach (var (number, line) in all)
        {
            var f = CsvImport.Split(line);
            if (f.All(x => x.Trim().Length == 0))
                continue;
            var cleaned = f.Select(Clean).ToList();
            if (StakeLayoutOf(cleaned) is { } l)
            {
                (header, layout, sawHeader) = (cleaned, l, true);
                continue;
            }
            if (header is null)
                continue;
            if (lines.Count >= CsvImport.MaxLines)
                return ImportPreview<ShareTradeRow>.Failed($"The file has more than {CsvImport.MaxLines:N0} lines; split it into smaller files.");
            int Col(string name) => header.IndexOf(name);

            var type = TradeType(At(f, Col("side")));
            if (type is null)
                continue;
            var buy = type == "Buy";
            var code = At(f, Col("symbol")).ToUpperInvariant();
            var qtyText = At(f, Col("units"));
            var quantity = TryAmount(qtyText, out var q) ? Math.Abs(q) : (decimal?)null;
            var warnings = new List<string>();

            RawTrade t;
            decimal? fileNet = null; // the file's total, for the check below
            decimal? fileFees = null;
            switch (layout)
            {
                case StakeLayout.Activity:
                {
                    var currency = At(f, Col("currency")) is { Length: 3 } cur ? cur.ToUpperInvariant() : "AUD";
                    var foreign = currency != "AUD";
                    decimal? gross = TryAmount(At(f, Col("value")), out var g) ? Math.Abs(g) : null;
                    decimal? total = TryAmount(At(f, Col("total value")), out var tv) ? Math.Abs(tv) : null;
                    // What the client paid: the gap between Total Value and Value; else the Fees and GST columns
                    decimal? fees = gross is { } gg && total is { } tt ? Math.Abs(tt - gg)
                        : TryAmount(At(f, Col("fees")), out var fe) ? Math.Abs(fe) + (TryAmount(At(f, Col("gst")), out var gs) ? Math.Abs(gs) : 0) : null;
                    var rate = "";
                    if (foreign && TryAmount(At(f, header.FindIndex(h => h.EndsWith(" rate"))), out var audPer) && audPer > 0)
                        rate = Math.Round(1m / audPer, 8).ToString(CultureInfo.InvariantCulture); // the file gives AUD per USD
                    t = new RawTrade(At(f, Col("trade date")), type, code, foreign ? "NASDAQ" : "ASX", At(f, Col("name")),
                        quantity, qtyText, Price: null, Fees: fees, Gross: gross, Net: total, currency, rate, At(f, Col("trade identifier")));
                    if (foreign && currency != "USD")
                        warnings.Add($"Traded in {currency}; check the exchange on the trade after importing.");
                    break;
                }
                case StakeLayout.WallSt:
                {
                    decimal fees = 0;
                    var feesOk = true;
                    foreach (var name in new[] { "brokerage fee usd", "taf fee usd", "sec fee usd" })
                        if (At(f, Col(name)) is { Length: > 0 } s)
                        {
                            if (TryAmount(s, out var v)) fees += Math.Abs(v);
                            else feesOk = false;
                        }
                    fileFees = feesOk ? fees : -1;
                    fileNet = TryAmount(At(f, Col("value usd")), out var nv) ? Math.Abs(nv) : null;
                    var rate = TryAmount(At(f, Col("fx rate")), out var audPer) && audPer > 0
                        ? Math.Round(1m / audPer, 8).ToString(CultureInfo.InvariantCulture) : "";
                    t = new RawTrade(At(f, Col("date us")), type, code, "NASDAQ", "", quantity, qtyText,
                        Price: TryAmount(At(f, Col("effective price usd")), out var p) ? p : null, Fees: fileFees, Gross: null, Net: fileNet,
                        "USD", rate, At(f, Col("reference")));
                    break;
                }
                default: // StakeLayout.Aus
                {
                    var feeCol = header.FindIndex(h => h.StartsWith("brokerage"));
                    decimal? fees = At(f, feeCol) is { Length: > 0 } s ? (TryAmount(s, out var v) ? Math.Abs(v) : -1) : 0;
                    fileFees = fees;
                    fileNet = TryAmount(At(f, Col("net amount")), out var nv) ? Math.Abs(nv) : null;
                    t = new RawTrade(At(f, Col("date")), type, code, "ASX", "", quantity, qtyText,
                        Price: TryAmount(At(f, Col("effective price")), out var p) ? p : null, Fees: fees, Gross: null, Net: fileNet,
                        "AUD", "", At(f, Col("contract note")));
                    break;
                }
            }

            var built = Build(number, line, t, today, defaultCurrency, t.Market, "Stake");
            warnings.InsertRange(0, built.Warnings);
            if (built.Value is { } row)
            {
                if (row.StockExchangeCode == "NASDAQ" && layout != StakeLayout.Aus)
                    warnings.Add($"Stake's file doesn't say which US exchange, {UsExchangeGuess}. If it trades on NYSE (or NYSE Arca), change the exchange on the trade after importing.");
                if (row.Price == 0)
                    warnings.Add("The price is 0 (a free share from Stake?). Its cost base may need to be its market value; check before importing.");
                // Units x price +/- fees against the file's own total, where the price came from the file
                if (fileNet is { } net && fileFees is { } paid && paid >= 0)
                {
                    var expected = row.Quantity * row.Price + (buy ? paid : -paid);
                    if (Math.Abs(expected - net) > 1)
                        warnings.Add($"Units x price {(buy ? "+" : "-")} fees is {expected:N2}, but Stake's total is {net:N2}. Check the trade.");
                }
            }
            lines.Add(built with { Warnings = warnings });
        }
        if (!sawHeader)
            return ImportPreview<ShareTradeRow>.Failed(
                "This doesn't look like a Stake trade report (no sheet with Trade Date, Symbol, Side and Trade Identifier, or the older " +
                "Trades sheet with Symbol, Side and Effective Price). Upload the .xlsx as Stake gives it.");
        return lines.Count == 0 ? ImportPreview<ShareTradeRow>.Failed("The Stake report has no buys or sells in it.") : new(lines);
    }
}
